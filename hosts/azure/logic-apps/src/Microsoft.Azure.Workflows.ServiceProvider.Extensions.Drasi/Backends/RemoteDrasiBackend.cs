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

using System.Text.Json.Nodes;
using Drasi;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;

/// <summary>
/// Placeholder backend for external <c>drasi-server</c> connectivity (planned for Phase 5).
/// </summary>
public sealed class RemoteDrasiBackend : IDrasiBackend
{
    private readonly DrasiConnectionOptions _options;

    public RemoteDrasiBackend(DrasiConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public string EngineId => _options.EngineId;

    public bool IsDurableCapable => false;

    public RecoveryPolicy DefaultRecoveryPolicy => _options.RecoveryPolicy;

    public CancellationToken FaultedToken => CancellationToken.None;

    public Task EnsureStartedAsync(
        string? workflowAppLocation = null,
        CancellationToken cancellationToken = default,
        bool waitForLeadership = true)
        => throw NotSupported();

    public Task<IReadOnlyList<ComponentInfo>> ListSourcesAsync(CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task<IReadOnlyList<ComponentInfo>> ListQueriesAsync(CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task EnsureSourceAsync(string sourceId, CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task EnsureQueryAsync(
        string queryId,
        string query,
        IReadOnlyList<string> sources,
        QueryOptions? options = null,
        bool waitForRunning = true,
        CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task RemoveQueryAsync(string queryId, CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task<IReadOnlyList<JsonObject>> GetQueryResultsAsync(
        string queryId,
        CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task PushGraphChangeAsync(
        string sourceId,
        SourceChange change,
        CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task<GraphSchema> GetGraphSchemaAsync(CancellationToken cancellationToken = default)
        => throw NotSupported();

    public Task<IAsyncDisposable> SubscribeQueryAsync(
        string subscriptionId,
        string queryId,
        Func<QueryResultEvent, Task> callback,
        bool durable,
        RecoveryPolicy recoveryPolicy,
        CancellationToken cancellationToken = default)
        => throw NotSupported();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private NotSupportedException NotSupported() => new(
        $"Remote drasi-server mode ('{_options.ServerUrl ?? "unspecified"}') is reserved for a follow-up phase. " +
        "Configure the Drasi connection in Embedded mode for in-process execution.");
}
