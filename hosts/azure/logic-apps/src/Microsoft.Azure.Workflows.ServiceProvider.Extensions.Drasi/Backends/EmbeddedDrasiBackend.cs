// Copyright 2026 The Drasi Authors.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drasi;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;

/// <summary>
/// In-process <see cref="Engine"/> backend with Azure Files SMB path redirection,
/// plugin staging, and <c>IDistributedLockManager</c> leader coordination.
/// </summary>
public sealed class EmbeddedDrasiBackend : IDrasiBackend
{
    private readonly DrasiConnectionOptions _options;
    private readonly DrasiStoragePathResolver _pathResolver;
    private readonly DrasiLeaderCoordinator _leaderCoordinator;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<EmbeddedDrasiBackend> _logger;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly CancellationTokenSource _faultedCts = new();

    private DrasiLeaderLease? _leaderLease;
    private CancellationTokenRegistration _leaseLostRegistration;
    private Engine? _engine;
    private bool _durableCapable;
    private int _disposed;

    public EmbeddedDrasiBackend(
        DrasiConnectionOptions options,
        DrasiStoragePathResolver pathResolver,
        DrasiLeaderCoordinator leaderCoordinator,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(leaderCoordinator);
        _options = options;
        _pathResolver = pathResolver;
        _leaderCoordinator = leaderCoordinator;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<EmbeddedDrasiBackend>();
    }

    public string EngineId => _options.EngineId;

    public bool IsDurableCapable => _durableCapable;

    public RecoveryPolicy DefaultRecoveryPolicy => _options.RecoveryPolicy;

    public CancellationToken FaultedToken => _faultedCts.Token;

    public async Task EnsureStartedAsync(
        string? workflowAppLocation = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_engine is not null && !_faultedCts.IsCancellationRequested)
        {
            return;
        }

        await _initGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_engine is not null && !_faultedCts.IsCancellationRequested)
            {
                return;
            }

            var configObj = LoadOptionalConfigJson(workflowAppLocation);
            var effectiveId = configObj?["id"]?.GetValue<string>() is { Length: > 0 } cfgId
                ? cfgId
                : _options.EngineId;

            _leaderLease = await _leaderCoordinator.AcquireAsync(
                effectiveId,
                _options.EnableLeaderElection,
                cancellationToken).ConfigureAwait(false);

            try
            {
                _leaseLostRegistration = _leaderLease.LeaseLostToken.Register(() =>
                {
                    _ = Task.Run(HandleLeaseLostAsync);
                });

                var storePaths = _pathResolver.ResolveStorePaths(effectiveId, _options.LocalStorageDirectory);
                var engineOptions = BuildEngineOptions(configObj, effectiveId, storePaths);
                var hadPersistedState = _durableCapable && HasPersistedState(storePaths);
                await EnsureRequiredPluginsPulledAsync(configObj, engineOptions, storePaths, cancellationToken)
                    .ConfigureAwait(false);

                if (configObj is not null)
                {
                    configObj.Remove("plugins");
                    RewriteSmbStorePaths(configObj, storePaths);
                }

                Engine engine;
                try
                {
                    engine = await CreateAndStartEngineAsync(
                        configObj,
                        effectiveId,
                        engineOptions,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (DrasiException ex) when (
                    hadPersistedState &&
                    _options.RecoveryPolicy != RecoveryPolicy.Strict &&
                    !IsStoreLockContention(ex))
                {
                    _logger.LogWarning(
                        ex,
                        "Persisted Drasi state in '{StorageDir}' could not resume against current sources under recoveryPolicy={Policy}; resetting local state/index/WAL and re-bootstrapping.",
                        storePaths.EngineDirectory,
                        _options.RecoveryPolicy);

                    ResetPersistedStatePreservingPlugins(storePaths);
                    engine = await CreateAndStartEngineAsync(
                        configObj,
                        effectiveId,
                        engineOptions,
                        cancellationToken).ConfigureAwait(false);
                }

                _engine = engine;
                _logger.LogInformation(
                    "Started embedded Drasi engine '{EngineId}' (durable={Durable}, storage='{StorageDir}').",
                    engine.Id,
                    _durableCapable,
                    storePaths.EngineDirectory);
            }
            catch
            {
                await _leaseLostRegistration.DisposeAsync().ConfigureAwait(false);
                _leaseLostRegistration = default;
                if (_leaderLease is not null)
                {
                    await _leaderLease.DisposeAsync().ConfigureAwait(false);
                    _leaderLease = null;
                }

                throw;
            }
        }
        finally
        {
            _initGate.Release();
        }
    }

    private static async Task<Engine> CreateAndStartEngineAsync(
        JsonObject? configObj,
        string effectiveId,
        EngineOptions engineOptions,
        CancellationToken cancellationToken)
    {
        var engine = configObj is not null
            ? await Engine.FromConfigAsync(configObj, engineOptions, cancellationToken).ConfigureAwait(false)
            : await Engine.CreateAsync(effectiveId, engineOptions, cancellationToken).ConfigureAwait(false);

        try
        {
            if (!await engine.IsRunningAsync(cancellationToken).ConfigureAwait(false))
            {
                await engine.StartAsync(cancellationToken).ConfigureAwait(false);
            }

            if (configObj?["queries"] is JsonArray queries)
            {
                foreach (var q in queries)
                {
                    var qid = q?["id"]?.GetValue<string>();
                    var autoStart = q?["autoStart"]?.GetValue<bool>()
                        ?? q?["auto_start"]?.GetValue<bool>()
                        ?? true;
                    if (!string.IsNullOrWhiteSpace(qid) && autoStart)
                    {
                        await engine.WaitForQueryAsync(qid!, TimeSpan.FromSeconds(30), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }

            return engine;
        }
        catch
        {
            await SafeShutdownAndDisposeEngineAsync(engine).ConfigureAwait(false);
            throw;
        }
    }

    private static bool HasPersistedState(DrasiLocalStorePaths storePaths) =>
        File.Exists(storePaths.StateStoreFilePath)
        || (Directory.Exists(storePaths.IndexStoreDirectoryPath)
            && Directory.EnumerateFileSystemEntries(storePaths.IndexStoreDirectoryPath).Any());

    private static bool IsStoreLockContention(DrasiException ex) =>
        ex.Message.Contains("Cannot acquire lock", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Database already open", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Resource temporarily unavailable", StringComparison.OrdinalIgnoreCase);

    private static void ResetPersistedStatePreservingPlugins(DrasiLocalStorePaths storePaths)
    {
        if (File.Exists(storePaths.StateStoreFilePath))
        {
            File.Delete(storePaths.StateStoreFilePath);
        }

        if (Directory.Exists(storePaths.IndexStoreDirectoryPath))
        {
            Directory.Delete(storePaths.IndexStoreDirectoryPath, recursive: true);
        }

        if (Directory.Exists(storePaths.WalDirectoryPath))
        {
            Directory.Delete(storePaths.WalDirectoryPath, recursive: true);
        }

        Directory.CreateDirectory(storePaths.IndexStoreDirectoryPath);
        Directory.CreateDirectory(storePaths.WalDirectoryPath);
    }

    public async Task<IReadOnlyList<ComponentInfo>> ListSourcesAsync(CancellationToken cancellationToken = default)
    {
        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        return await engine.ListSourcesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ComponentInfo>> ListQueriesAsync(CancellationToken cancellationToken = default)
    {
        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        return await engine.ListQueriesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task EnsureSourceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        var existing = await engine.ListSourcesAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Any(s => string.Equals(s.Id, sourceId, StringComparison.Ordinal)))
        {
            return;
        }

        await engine.AddSourceAsync(sourceId, autoStart: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task EnsureQueryAsync(
        string queryId,
        string query,
        IReadOnlyList<string> sources,
        QueryOptions? options = null,
        bool waitForRunning = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(sources);

        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        foreach (var sourceId in sources)
        {
            if (!string.IsNullOrWhiteSpace(sourceId))
            {
                await EnsureSourceAsync(sourceId, cancellationToken).ConfigureAwait(false);
            }
        }

        var existing = await engine.ListQueriesAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Any(q => string.Equals(q.Id, queryId, StringComparison.Ordinal)))
        {
            await engine.UpdateQueryAsync(queryId, query, sources, options, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await engine.AddQueryAsync(queryId, query, sources, options, cancellationToken)
                .ConfigureAwait(false);
        }

        if (waitForRunning && options?.AutoStart != false)
        {
            await engine.WaitForQueryAsync(queryId, TimeSpan.FromSeconds(30), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task RemoveQueryAsync(string queryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        var existing = await engine.ListQueriesAsync(cancellationToken).ConfigureAwait(false);
        if (!existing.Any(q => string.Equals(q.Id, queryId, StringComparison.Ordinal)))
        {
            return;
        }

        await engine.RemoveQueryAsync(queryId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<JsonObject>> GetQueryResultsAsync(
        string queryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        return await engine.GetQueryResultsAsync(queryId, cancellationToken).ConfigureAwait(false);
    }

    public async Task PushGraphChangeAsync(
        string sourceId,
        SourceChange change,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(change);
        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        await EnsureSourceAsync(sourceId, cancellationToken).ConfigureAwait(false);
        await engine.PushChangeAsync(sourceId, change, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GraphSchema> GetGraphSchemaAsync(CancellationToken cancellationToken = default)
    {
        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        return await engine.GetGraphSchemaAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IAsyncDisposable> SubscribeQueryAsync(
        string subscriptionId,
        string queryId,
        Func<QueryResultEvent, Task> callback,
        bool durable,
        RecoveryPolicy recoveryPolicy,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        ArgumentNullException.ThrowIfNull(callback);

        var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);

        var existingReactions = await engine.ListReactionsAsync(cancellationToken).ConfigureAwait(false);
        if (existingReactions.Any(r => string.Equals(r.Id, subscriptionId, StringComparison.Ordinal)))
        {
            await engine.RemoveReactionAsync(subscriptionId, cleanup: false, cancellationToken)
                .ConfigureAwait(false);
        }

        var isDurableReaction = durable && _durableCapable;
        if (isDurableReaction)
        {
            // CsharpReaction streams live diffs (needs_snapshot_on_fresh_start=false), which
            // drasi-lib pairs with Strict or AutoSkipGap (SkipGap) on epoch/gap recovery.
            var effectivePolicy = recoveryPolicy == RecoveryPolicy.AutoReset
                ? RecoveryPolicy.SkipGap
                : recoveryPolicy;
            await engine.AddDurableReactionAsync(
                subscriptionId,
                [queryId],
                callback,
                effectivePolicy,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await engine.AddReactionAsync(
                subscriptionId,
                [queryId],
                evt => callback(evt).GetAwaiter().GetResult(),
                autoStart: true,
                cancellationToken).ConfigureAwait(false);
        }

        return new ReactionSubscription(engine, subscriptionId, cleanup: !isDurableReaction, _logger);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _faultedCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation race.
        }

        await _leaseLostRegistration.DisposeAsync().ConfigureAwait(false);

        var engine = Interlocked.Exchange(ref _engine, null);
        if (engine is not null)
        {
            await SafeShutdownAndDisposeEngineAsync(engine).ConfigureAwait(false);
        }

        var lease = Interlocked.Exchange(ref _leaderLease, null);
        if (lease is not null)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }

        _initGate.Dispose();
        _faultedCts.Dispose();
    }

    private async Task HandleLeaseLostAsync()
    {
        _logger.LogWarning(
            "Leader lease lost for Drasi engine '{EngineId}'; shutting down stores to release RocksDB/redb/WAL locks.",
            _options.EngineId);

        var engine = Interlocked.Exchange(ref _engine, null);
        if (engine is not null)
        {
            await SafeShutdownAndDisposeEngineAsync(engine).ConfigureAwait(false);
        }

        try
        {
            await _faultedCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task SafeShutdownAndDisposeEngineAsync(Engine engine)
    {
        try
        {
            await engine.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Shutdown is best-effort before DisposeAsync.
        }

        await engine.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<Engine> RequireEngineAsync(CancellationToken cancellationToken)
    {
        if (_engine is null)
        {
            await EnsureStartedAsync(workflowAppLocation: null, cancellationToken).ConfigureAwait(false);
        }

        if (_faultedCts.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Embedded Drasi engine '{_options.EngineId}' lost its leader lease and is shutting down.");
        }

        return _engine ?? throw new InvalidOperationException("Embedded Drasi engine is not initialized.");
    }

    private JsonObject? LoadOptionalConfigJson(string? workflowAppLocation)
        => DrasiConfigReader.LoadOptional(_options, _pathResolver, workflowAppLocation, throwOnError: true);

    private EngineOptions BuildEngineOptions(
        JsonObject? configObj,
        string effectiveEngineId,
        DrasiLocalStorePaths storePaths)
    {
        var opts = new EngineOptions
        {
            LoggerFactory = _loggerFactory,
        };

        var configuredPluginsDir = _options.PluginsDirectory
            ?? configObj?["pluginsDir"]?.GetValue<string>()
            ?? configObj?["plugins_dir"]?.GetValue<string>();

        if (!string.IsNullOrWhiteSpace(configuredPluginsDir))
        {
            var staged = _pathResolver.StagePluginsToLocalTemp(
                configuredPluginsDir!,
                effectiveEngineId,
                _options.LocalStorageDirectory);
            opts.PluginsDir = staged;
            if (configObj is not null)
            {
                configObj["pluginsDir"] = staged;
                configObj.Remove("plugins_dir");
            }
        }

        var hasConfigStateStore = configObj?["stateStore"] is not null || configObj?["state_store"] is not null;
        if (_options.EnablePersistentStorage || hasConfigStateStore)
        {
            opts.StateStore = new StateStoreOptions
            {
                Kind = "redb",
                Path = storePaths.StateStoreFilePath,
            };
            opts.IndexStore = new IndexStoreOptions
            {
                Kind = "rocksdb",
                Path = storePaths.IndexStoreDirectoryPath,
            };
            opts.WalProvider = new WalProviderOptions
            {
                Kind = "redb",
                Path = storePaths.WalDirectoryPath,
            };
            _durableCapable = true;
        }
        else
        {
            _durableCapable = false;
        }

        return opts;
    }

    private async Task EnsureRequiredPluginsPulledAsync(
        JsonObject? configObj,
        EngineOptions engineOptions,
        DrasiLocalStorePaths storePaths,
        CancellationToken cancellationToken)
    {
        var pluginRefs = CollectRequiredPluginReferences(configObj, storePaths);
        if (pluginRefs.Count == 0)
        {
            return;
        }

        var targetDir = engineOptions.PluginsDir ?? storePaths.StagedPluginsDirectoryPath;
        Directory.CreateDirectory(targetDir);

        foreach (var reference in pluginRefs)
        {
            if (TryInferExpectedPluginFilename(reference, out var expectedFile)
                && File.Exists(Path.Combine(targetDir, expectedFile)))
            {
                continue;
            }

            _logger.LogInformation("Resolving Drasi plugin '{Reference}' into '{TargetDir}'...", reference, targetDir);
            var resolved = await Engine.ResolvePluginAsync(reference, cancellationToken).ConfigureAwait(false);
            var fileName = BuildPluginFileName(resolved.PluginType, resolved.Kind);
            if (!File.Exists(Path.Combine(targetDir, fileName)))
            {
                await Engine.PullPluginAsync(
                    resolved.Reference,
                    targetDir,
                    fileName,
                    verify: false,
                    requireSigned: false,
                    trustedIdentities: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        engineOptions.PluginsDir = targetDir;
        if (configObj is not null)
        {
            configObj["pluginsDir"] = targetDir;
            configObj.Remove("plugins_dir");
        }
    }

    internal HashSet<string> CollectRequiredPluginReferences(
        JsonObject? configObj,
        DrasiLocalStorePaths storePaths)
    {
        var pluginRefs = new HashSet<string>(StringComparer.Ordinal);

        if (_options.InstallPluginsFromLockfile)
        {
            var lockfilePath = Path.Combine(storePaths.StagedPluginsDirectoryPath, "plugins.lock");
            if (File.Exists(lockfilePath))
            {
                foreach (var locked in Engine.ReadLockfile(storePaths.StagedPluginsDirectoryPath))
                {
                    if (!string.IsNullOrWhiteSpace(locked.Reference))
                    {
                        pluginRefs.Add(locked.Reference);
                    }
                }
            }
        }

        if (configObj is not null)
        {
            if (configObj["plugins"] is JsonArray explicitPlugins)
            {
                foreach (var item in explicitPlugins)
                {
                    var text = item?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        pluginRefs.Add(text!.Trim());
                    }
                }
            }

            if (configObj["sources"] is JsonArray sources)
            {
                foreach (var src in sources.OfType<JsonObject>())
                {
                    var kind = src["kind"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(kind) && !string.Equals(kind, "csharp", StringComparison.OrdinalIgnoreCase))
                    {
                        pluginRefs.Add($"source/{kind}");
                    }

                    var bootstrapKind = (src["bootstrap"] as JsonObject)?["kind"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(bootstrapKind))
                    {
                        pluginRefs.Add($"bootstrap/{bootstrapKind}");
                    }
                }
            }

            if (configObj["reactions"] is JsonArray reactions)
            {
                foreach (var rx in reactions.OfType<JsonObject>())
                {
                    var kind = rx["kind"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(kind) && !string.Equals(kind, "csharp", StringComparison.OrdinalIgnoreCase))
                    {
                        pluginRefs.Add($"reaction/{kind}");
                    }
                }
            }
        }

        return pluginRefs;
    }

    internal static bool TryInferExpectedPluginFilename(string reference, out string fileName)
    {
        fileName = string.Empty;
        var clean = reference.Split('@')[0].Split(':')[0];
        var parts = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        var pluginType = parts[^2];
        var kind = parts[^1];
        fileName = BuildPluginFileName(pluginType, kind);
        return true;
    }

    private static string BuildPluginFileName(string pluginType, string kind)
    {
        var stem = $"drasi_{pluginType.Replace('-', '_')}_{kind.Replace('-', '_')}";
        if (OperatingSystem.IsWindows())
        {
            return $"{stem}.dll";
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"lib{stem}.dylib";
        }

        return $"lib{stem}.so";
    }

    private static void RewriteSmbStorePaths(JsonObject configObj, DrasiLocalStorePaths storePaths)
    {
        RewriteStoreSection(configObj, "stateStore", "state_store", storePaths.StateStoreFilePath);
        RewriteStoreSection(configObj, "indexStore", "index_store", storePaths.IndexStoreDirectoryPath);
        RewriteStoreSection(configObj, "walProvider", "wal_provider", storePaths.WalDirectoryPath);
    }

    private static void RewriteStoreSection(
        JsonObject root,
        string camelName,
        string snakeName,
        string safeLocalPath)
    {
        var node = (root[camelName] ?? root[snakeName]) as JsonObject;
        if (node is null)
        {
            return;
        }

        var rawPath = node["path"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(rawPath)
            || !Path.IsPathRooted(rawPath)
            || DrasiStoragePathResolver.LooksLikeAzureFilesMount(rawPath))
        {
            node["path"] = safeLocalPath;
        }
    }

    private sealed class ReactionSubscription(
        Engine engine,
        string reactionId,
        bool cleanup,
        ILogger logger) : IAsyncDisposable
    {
        private int _closed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            try
            {
                await engine.RemoveReactionAsync(reactionId, cleanup: cleanup, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (DrasiException ex) when (ex.Code == DrasiErrorCodes.EngineClosed)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Ignoring error removing Drasi reaction '{ReactionId}' on listener stop.", reactionId);
            }
        }
    }
}
