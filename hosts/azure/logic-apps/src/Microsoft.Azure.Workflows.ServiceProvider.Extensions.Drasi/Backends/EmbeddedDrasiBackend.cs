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

            _leaseLostRegistration = _leaderLease.LeaseLostToken.Register(() =>
            {
                _ = Task.Run(HandleLeaseLostAsync);
            });

            var storePaths = _pathResolver.ResolveStorePaths(effectiveId, _options.LocalStorageDirectory);
            var engineOptions = BuildEngineOptions(configObj, effectiveId, storePaths);

            Engine engine;
            if (configObj is not null)
            {
                RewriteSmbStorePaths(configObj, storePaths);
                engine = await Engine.FromConfigAsync(configObj, engineOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                engine = await Engine.CreateAsync(effectiveId, engineOptions, cancellationToken)
                    .ConfigureAwait(false);
            }

            try
            {
                if (_options.InstallPluginsFromLockfile)
                {
                    var lockfilePath = Path.Combine(storePaths.StagedPluginsDirectoryPath, "drasi-plugins.lock");
                    if (File.Exists(lockfilePath))
                    {
                        await engine.InstallFromLockfileAsync(
                            storePaths.StagedPluginsDirectoryPath,
                            load: true,
                            cancellationToken).ConfigureAwait(false);
                    }
                }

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

                _engine = engine;
                _logger.LogInformation(
                    "Started embedded Drasi engine '{EngineId}' (durable={Durable}, storage='{StorageDir}').",
                    engine.Id,
                    _durableCapable,
                    storePaths.EngineDirectory);
            }
            catch
            {
                await SafeShutdownAndDisposeEngineAsync(engine).ConfigureAwait(false);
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

        if (durable && _durableCapable)
        {
            await engine.AddDurableReactionAsync(
                subscriptionId,
                [queryId],
                callback,
                recoveryPolicy,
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

        return new ReactionSubscription(engine, subscriptionId, _logger);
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
    {
        if (!string.IsNullOrWhiteSpace(_options.ConfigJson))
        {
            return JsonNode.Parse(_options.ConfigJson!, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject
                ?? throw new ConfigException(DrasiErrorCodes.ConfigInvalid, "configJson must be a JSON object.");
        }

        var candidatePath = _options.ConfigPath;
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            var defaultDrasiJson = _pathResolver.ResolveApplicationFilePath("drasi.json", workflowAppLocation);
            if (!File.Exists(defaultDrasiJson))
            {
                return null;
            }

            candidatePath = defaultDrasiJson;
        }
        else
        {
            candidatePath = _pathResolver.ResolveApplicationFilePath(candidatePath!, workflowAppLocation);
            if (!File.Exists(candidatePath))
            {
                throw new FileNotFoundException(
                    $"Drasi configuration file '{_options.ConfigPath}' was not found at '{candidatePath}'.",
                    candidatePath);
            }
        }

        var raw = File.ReadAllText(candidatePath);
        return JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) as JsonObject
            ?? throw new ConfigException(DrasiErrorCodes.ConfigInvalid, $"'{candidatePath}' must contain a JSON object.");
    }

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

    private sealed class ReactionSubscription(Engine engine, string reactionId, ILogger logger) : IAsyncDisposable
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
                await engine.RemoveReactionAsync(reactionId, cleanup: false, CancellationToken.None)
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
