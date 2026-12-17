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
/// Backend abstraction decoupling Logic Apps Standard triggers and actions
/// from in-process <see cref="Engine"/> (Phase 1) vs remote <c>drasi-server</c> (Phase 5).
/// </summary>
public interface IDrasiBackend : IAsyncDisposable
{
    string EngineId { get; }

    bool IsDurableCapable { get; }

    RecoveryPolicy DefaultRecoveryPolicy { get; }

    CancellationToken FaultedToken { get; }

    Task EnsureStartedAsync(
        string? workflowAppLocation = null,
        CancellationToken cancellationToken = default,
        bool waitForLeadership = true);

    Task<IReadOnlyList<ComponentInfo>> ListSourcesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ComponentInfo>> ListQueriesAsync(CancellationToken cancellationToken = default);

    Task EnsureSourceAsync(string sourceId, CancellationToken cancellationToken = default);

    Task EnsureQueryAsync(
        string queryId,
        string query,
        IReadOnlyList<string> sources,
        QueryOptions? options = null,
        bool waitForRunning = true,
        CancellationToken cancellationToken = default);

    Task RemoveQueryAsync(string queryId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JsonObject>> GetQueryResultsAsync(
        string queryId,
        CancellationToken cancellationToken = default);

    Task PushGraphChangeAsync(
        string sourceId,
        SourceChange change,
        CancellationToken cancellationToken = default);

    Task<GraphSchema> GetGraphSchemaAsync(CancellationToken cancellationToken = default);

    Task<IAsyncDisposable> SubscribeQueryAsync(
        string subscriptionId,
        string queryId,
        Func<QueryResultEvent, Task> callback,
        bool durable,
        RecoveryPolicy recoveryPolicy,
        CancellationToken cancellationToken = default);
}

public interface IDrasiBackendLease : IAsyncDisposable
{
    IDrasiBackend Backend { get; }
}

public interface IDrasiBackendFactory : IAsyncDisposable
{
    Task<IDrasiBackendLease> AcquireAsync(
        DrasiConnectionOptions options,
        string? workflowAppLocation = null,
        CancellationToken cancellationToken = default,
        bool waitForLeadership = true);

    Task<IDrasiBackendLease?> TryAcquireExistingAsync(
        DrasiConnectionOptions options,
        CancellationToken cancellationToken = default);
}
