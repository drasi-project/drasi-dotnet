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

using Drasi;
using Microsoft.Azure.WebJobs.Host.Executors;
using Microsoft.Azure.WebJobs.Host.Listeners;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;

/// <summary>
/// Pure event-driven WebJobs <see cref="IListener"/> bridging Drasi continuous
/// query reactions to <see cref="ITriggeredFunctionExecutor.TryExecuteAsync"/>.
/// Holds durable checkpoints in <c>redb</c> until workflow dispatch succeeds.
/// </summary>
public sealed class DrasiTriggerListener : IListener
{
    private readonly ITriggeredFunctionExecutor _executor;
    private readonly DrasiTriggerConfiguration _config;
    private readonly IDrasiBackendFactory _backendFactory;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stoppingCts = new();

    private IDrasiBackendLease? _backendLease;
    private IAsyncDisposable? _subscription;
    private string? _activeQueryId;
    private bool _createdInlineQuery;
    private long _suppressBelowOrEqualSequence;
    private int _disposed;

    public DrasiTriggerListener(
        ITriggeredFunctionExecutor executor,
        DrasiTriggerConfiguration config,
        IDrasiBackendFactory backendFactory,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(backendFactory);
        ArgumentNullException.ThrowIfNull(logger);
        _executor = executor;
        _config = config;
        _backendFactory = backendFactory;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stoppingCts.Token);
        _backendLease = await _backendFactory
            .AcquireAsync(_config.ConnectionOptions, workflowAppLocation: null, linked.Token)
            .ConfigureAwait(false);

        var backend = _backendLease.Backend;
        var queryId = _config.ResolveQueryId();
        _activeQueryId = queryId;

        if (_config.IsInlineQuery)
        {
            if (string.IsNullOrWhiteSpace(_config.Query))
            {
                throw new InvalidOperationException(
                    $"Inline Drasi trigger on workflow '{_config.WorkflowName}' requires a non-empty 'query'.");
            }

            if (_config.Sources.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Inline Drasi trigger on workflow '{_config.WorkflowName}' requires at least one entry in 'sources'.");
            }

            await backend.EnsureQueryAsync(
                queryId,
                _config.Query!,
                _config.Sources,
                new QueryOptions
                {
                    Language = _config.Language,
                    AutoStart = true,
                    EnableBootstrap = _config.EnableBootstrap,
                },
                waitForRunning: true,
                linked.Token).ConfigureAwait(false);
            _createdInlineQuery = true;
        }
        else
        {
            var queries = await backend.ListQueriesAsync(linked.Token).ConfigureAwait(false);
            if (!queries.Any(q => string.Equals(q.Id, queryId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Drasi query '{queryId}' is not registered on engine '{backend.EngineId}'. " +
                    "Define it in drasi.json, register it via EnsureQuery, or use OnInlineQueryChanged.");
            }
        }

        if (!_config.IncludeInitialSnapshot)
        {
            var currentRows = await backend.GetQueryResultsAsync(queryId, linked.Token).ConfigureAwait(false);
            if (currentRows.Count > 0)
            {
                // When subscribing to a query that already materialized bootstrap rows at sequence 1,
                // record a 1-event initial snapshot suppression window if timestamp/metadata indicates snapshot,
                // or suppress sequence == 1 when pre-existing rows match the initial replay.
                _suppressBelowOrEqualSequence = 1;
            }
        }

        var safeWorkflow = DrasiStoragePathResolver.SanitizeSegment(_config.WorkflowName ?? "workflow");
        var safeQuery = DrasiStoragePathResolver.SanitizeSegment(queryId);
        var reactionId = $"__logicapps_{safeWorkflow}_{safeQuery}";

        _subscription = await backend.SubscribeQueryAsync(
            subscriptionId: reactionId,
            queryId: queryId,
            callback: OnQueryResultAsync,
            durable: backend.IsDurableCapable,
            recoveryPolicy: backend.DefaultRecoveryPolicy,
            cancellationToken: linked.Token).ConfigureAwait(false);

        _logger.LogInformation(
            "Started Drasi push trigger listener '{ReactionId}' on query '{QueryId}' (durable={Durable}, snapshot={Snapshot}).",
            reactionId,
            queryId,
            backend.IsDurableCapable,
            _config.IncludeInitialSnapshot);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _stoppingCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        var sub = Interlocked.Exchange(ref _subscription, null);
        if (sub is not null)
        {
            await sub.DisposeAsync().ConfigureAwait(false);
        }

        var lease = Interlocked.Exchange(ref _backendLease, null);
        if (lease is not null)
        {
            try
            {
                if (_createdInlineQuery && _config.RemoveQueryOnStop && !string.IsNullOrWhiteSpace(_activeQueryId))
                {
                    await lease.Backend.RemoveQueryAsync(_activeQueryId!, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Ignored error removing inline query '{QueryId}' during listener stop.", _activeQueryId);
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public void Cancel()
    {
        try
        {
            _stoppingCts.Cancel();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _stoppingCts.Dispose();
    }

    private Task OnQueryResultAsync(QueryResultEvent evt)
    {
        // Engine.OnNativeCallback blocks a Tokio worker thread via .GetAwaiter().GetResult().
        // Always hop onto the .NET ThreadPool via Task.Run to prevent SynchronizationContext deadlocks.
        return Task.Run(() => DispatchToExecutorAsync(evt));
    }

    private async Task DispatchToExecutorAsync(QueryResultEvent evt)
    {
        if (_stoppingCts.IsCancellationRequested)
        {
            throw new OperationCanceledException("Drasi trigger listener is stopping.", _stoppingCts.Token);
        }

        if (!_config.IncludeInitialSnapshot)
        {
            var isBootstrapMetadata = evt.Metadata?["bootstrap"]?.GetValue<bool>() == true
                || string.Equals(evt.Metadata?["kind"]?.GetValue<string>(), "bootstrap", StringComparison.OrdinalIgnoreCase)
                || string.Equals(evt.Metadata?["source"]?.GetValue<string>(), "snapshot", StringComparison.OrdinalIgnoreCase);

            var suppressedSeq = Interlocked.Exchange(ref _suppressBelowOrEqualSequence, 0);
            if (isBootstrapMetadata || (suppressedSeq > 0 && evt.Sequence <= (ulong)suppressedSeq && evt.Results.All(r => r.Type == DiffType.Add)))
            {
                _logger.LogDebug(
                    "Suppressed initial snapshot event seq={Sequence} for query '{QueryId}'.",
                    evt.Sequence,
                    evt.QueryId);
                return;
            }
        }

        var batch = DrasiTriggerBatch.FromQueryResultEvent(evt, _config.AllowedDiffTypes);
        if (batch is null)
        {
            return;
        }

        var triggerData = new TriggeredFunctionData
        {
            TriggerValue = batch,
        };

        var maxAttempts = Math.Max(1, _config.MaxDeliveryRetries + 1);
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            _stoppingCts.Token.ThrowIfCancellationRequested();
            var result = await _executor.TryExecuteAsync(triggerData, _stoppingCts.Token).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return;
            }

            lastError = result.Exception
                ?? new InvalidOperationException(
                    $"Workflow trigger execution failed for Drasi query '{evt.QueryId}' at sequence {evt.Sequence}.");

            if (attempt < maxAttempts && !_stoppingCts.IsCancellationRequested)
            {
                var delay = TimeSpan.FromMilliseconds(100 * (1 << (attempt - 1)));
                _logger.LogWarning(
                    lastError,
                    "Drasi trigger execution attempt {Attempt}/{MaxAttempts} failed for query '{QueryId}' seq={Sequence}; retrying in {DelayMs}ms.",
                    attempt,
                    maxAttempts,
                    evt.QueryId,
                    evt.Sequence,
                    delay.TotalMilliseconds);
                await Task.Delay(delay, _stoppingCts.Token).ConfigureAwait(false);
            }
        }

        // Throwing out of the durable reaction callback causes Engine.OnNativeCallback to return -1,
        // withholding checkpoint advancement in redb so recovery redelivers according to RecoveryPolicy.
        throw lastError!;
    }
}

public sealed record DrasiTriggerConfiguration
{
    public required DrasiConnectionOptions ConnectionOptions { get; init; }

    public string? OperationId { get; init; }

    public string? WorkflowName { get; init; }

    public string? QueryId { get; init; }

    public QueryLanguage Language { get; init; } = QueryLanguage.Cypher;

    public string? Query { get; init; }

    public IReadOnlyList<string> Sources { get; init; } = [];

    public ISet<DiffType>? AllowedDiffTypes { get; init; }

    public bool IncludeInitialSnapshot { get; init; }

    public bool EnableBootstrap { get; init; } = true;

    public bool RemoveQueryOnStop { get; init; }

    public int MaxDeliveryRetries { get; init; } = 2;

    public bool IsInlineQuery =>
        string.Equals(OperationId, "onInlineQueryChanged", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(Query);

    public string ResolveQueryId()
    {
        if (!string.IsNullOrWhiteSpace(QueryId))
        {
            return QueryId!;
        }

        if (IsInlineQuery)
        {
            var safeFlow = DrasiStoragePathResolver.SanitizeSegment(WorkflowName ?? "inline");
            return $"inline-{safeFlow}";
        }

        throw new InvalidOperationException("Trigger parameter 'queryId' is required.");
    }

    public static IReadOnlyList<string> ParseStringList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            var array = JArray.Parse(trimmed);
            return array.Values<string>()
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim())
                .ToArray();
        }

        return trimmed
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
    }

    public static ISet<DiffType>? ParseDiffTypes(string? raw)
    {
        var items = ParseStringList(raw);
        if (items.Count == 0)
        {
            return null;
        }

        var set = new HashSet<DiffType>();
        foreach (var item in items)
        {
            switch (item.Trim().ToUpperInvariant())
            {
                case "ADD" or "INSERT":
                    set.Add(DiffType.Add);
                    break;
                case "UPDATE" or "MODIFY":
                    set.Add(DiffType.Update);
                    break;
                case "DELETE" or "REMOVE":
                    set.Add(DiffType.Delete);
                    break;
                case "AGGREGATION":
                    set.Add(DiffType.Aggregation);
                    break;
            }
        }

        return set;
    }
}
