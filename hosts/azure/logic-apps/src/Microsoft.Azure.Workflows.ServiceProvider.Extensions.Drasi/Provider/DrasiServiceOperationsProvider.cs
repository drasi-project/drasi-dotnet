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
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drasi;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Serialization;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.Azure.Workflows.ServiceProviders.WebJobs.Abstractions.Entites;
using Microsoft.Azure.Workflows.ServiceProviders.WebJobs.Abstractions.Providers;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider.DrasiBrandConstants;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;

[ServiceOperationsProvider(Id = ServiceId, Name = ServiceName)]
public sealed class DrasiServiceOperationsProvider : IServiceOperationsProvider, IServiceOperationsTriggerProvider
{
    private static readonly ConcurrentDictionary<string, DateTimeOffset> PrimedWaitKeys = new(StringComparer.Ordinal);

    private readonly IDrasiBackendFactory _backendFactory;
    private readonly DrasiStoragePathResolver _pathResolver;
    private readonly IReadOnlyList<ServiceOperation> _expandedOperations;
    private readonly IReadOnlyList<ServiceOperation> _summaryOperations;

    public DrasiServiceOperationsProvider(
        IDrasiBackendFactory backendFactory,
        DrasiStoragePathResolver? pathResolver = null)
    {
        ArgumentNullException.ThrowIfNull(backendFactory);
        _backendFactory = backendFactory;
        _pathResolver = pathResolver ?? new DrasiStoragePathResolver();
        _expandedOperations = DrasiOperationsManifest.CreateOperations(expandManifest: true);
        _summaryOperations = DrasiOperationsManifest.CreateOperations(expandManifest: false);
    }

    public ServiceOperationApi GetService() => DrasiOperationsManifest.CreateServiceApi();

    public IEnumerable<ServiceOperation> GetOperations(bool expandManifest)
        => expandManifest ? _expandedOperations : _summaryOperations;

    public string GetFunctionTriggerType() => DrasiTriggerAttribute.TriggerTypeName;

    public string GetBindingConnectionInformation(
        string operationId,
        InsensitiveDictionary<JToken> connectionParameters)
    {
        if (connectionParameters is not null)
        {
            foreach (var key in new[] { "connectionString", "serverUrl", "apiKey" })
            {
                if (connectionParameters.TryGetValue(key, out var token)
                    && token?.Value<string>() is { Length: > 0 } expr
                    && expr.TrimStart().StartsWith('@'))
                {
                    return expr;
                }
            }
        }

        // ServiceProviderEngine.ValidateAndGetAppSettingFromConnection requires a valid
        // @appsetting('...') expression for built-in function triggers. Actual resolved
        // Drasi connection parameters are passed via ConnectionConfig in GetFunctionTriggerDefinition.
        return "@appsetting('FUNCTIONS_WORKER_RUNTIME')";
    }

    public string GetFunctionBindingParameterName(string serviceProviderConnectionParameterName)
        => "connection";

    public Task<FunctionTriggerDefinition> GetFunctionTriggerDefinition(
        ServiceProviderFunctionTriggerContext functionTriggerContext)
    {
        ArgumentNullException.ThrowIfNull(functionTriggerContext);

        var connectionOptions = DrasiConnectionOptions.FromParameters(
            functionTriggerContext.ResolvedConnectionParameters,
            functionTriggerContext.ConnectionParameterSetName);

        var allParams = new Dictionary<string, JToken>(StringComparer.OrdinalIgnoreCase)
        {
            ["connectionConfig"] = JToken.FromObject(connectionOptions.ToBindingConnectionString()),
            ["operationId"] = JToken.FromObject(functionTriggerContext.OperationId ?? Operations.OnQueryResultChanged),
        };

        if (!string.IsNullOrWhiteSpace(functionTriggerContext.WorkflowName))
        {
            allParams["workflowName"] = JToken.FromObject(functionTriggerContext.WorkflowName);
        }

        if (functionTriggerContext.InputParameters is { Count: > 0 } inputs)
        {
            CopyStringOrArrayParam(inputs, allParams, "queryId");
            CopyStringOrArrayParam(inputs, allParams, "language");
            CopyStringOrArrayParam(inputs, allParams, "query");
            CopyStringOrArrayParam(inputs, allParams, "sources");
            CopyStringOrArrayParam(inputs, allParams, "changeTypes");
            CopyBoolParam(inputs, allParams, "includeInitialSnapshot");
            CopyBoolParam(inputs, allParams, "enableBootstrap");
            CopyBoolParam(inputs, allParams, "removeQueryOnStop");
        }

        return Task.FromResult(new FunctionTriggerDefinition(GetFunctionTriggerType(), allParams));
    }

    public LanguageWorkers GetRequiredLanguageWorkers(string operationId) => LanguageWorkers.None;

    public Task ExecuteLanguageWorkerCallbackFunction(JToken languageWorkerCallbackPayload)
        => Task.CompletedTask;

    public async Task<ServiceOperationResponse> InvokeOperation(
        string operationId,
        InsensitiveDictionary<JToken> connectionParameters,
        ServiceOperationRequest serviceOperationRequest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(serviceOperationRequest);

        var ct = serviceOperationRequest.CancellationToken;
        var parameters = serviceOperationRequest.Parameters ?? new InsensitiveDictionary<JToken>();
        var connectionOptions = DrasiConnectionOptions.FromParameters(
            connectionParameters,
            serviceOperationRequest.ConnectionParameterSetName);

        try
        {
            return operationId switch
            {
                Operations.GetQueryResults => await HandleGetQueryResultsAsync(
                    connectionOptions,
                    parameters,
                    serviceOperationRequest.WorkflowAppLocation,
                    ct).ConfigureAwait(false),

                Operations.WaitForQueryMatch => await HandleWaitForQueryMatchAsync(
                    connectionOptions,
                    parameters,
                    serviceOperationRequest.WorkflowAppLocation,
                    ct).ConfigureAwait(false),

                Operations.PushGraphChange => await HandlePushGraphChangeAsync(
                    connectionOptions,
                    parameters,
                    serviceOperationRequest.WorkflowAppLocation,
                    ct).ConfigureAwait(false),

                Operations.EnsureQuery => await HandleEnsureQueryAsync(
                    connectionOptions,
                    parameters,
                    serviceOperationRequest.WorkflowAppLocation,
                    ct).ConfigureAwait(false),

                Operations.RemoveQuery => await HandleRemoveQueryAsync(
                    connectionOptions,
                    parameters,
                    serviceOperationRequest.WorkflowAppLocation,
                    ct).ConfigureAwait(false),

                Operations.ListQueriesDynamic => await HandleListQueriesDynamicAsync(
                    connectionOptions,
                    serviceOperationRequest.WorkflowAppLocation,
                    ct).ConfigureAwait(false),

                Operations.ListSourcesDynamic => await HandleListSourcesDynamicAsync(
                    connectionOptions,
                    serviceOperationRequest.WorkflowAppLocation,
                    ct).ConfigureAwait(false),

                Operations.GetTriggerDynamicSchema => await HandleDynamicSchemaAsync(
                    connectionOptions,
                    parameters,
                    serviceOperationRequest.WorkflowAppLocation,
                    isTriggerDiffSchema: true,
                    ct).ConfigureAwait(false),

                Operations.GetResultsDynamicSchema => await HandleDynamicSchemaAsync(
                    connectionOptions,
                    parameters,
                    serviceOperationRequest.WorkflowAppLocation,
                    isTriggerDiffSchema: false,
                    ct).ConfigureAwait(false),

                _ => throw new ServiceOperationsProviderException(
                    HttpStatusCode.BadRequest,
                    ServiceOperationsErrorResponseCode.ServiceOperationIdNotSupported,
                    $"Drasi connector operation '{operationId}' is not supported."),
            };
        }
        catch (ServiceOperationsProviderException)
        {
            throw;
        }
        catch (DrasiNotLeaderException ex)
        {
            throw new ServiceOperationsProviderException(
                HttpStatusCode.ServiceUnavailable,
                ServiceOperationsErrorResponseCode.ServiceOperationFailed,
                ex.Message,
                ex);
        }
        catch (DrasiException ex)
        {
            var status = ex is ConfigException or SourceException
                ? HttpStatusCode.BadRequest
                : HttpStatusCode.InternalServerError;
            var code = ex is ConfigException or SourceException
                ? ServiceOperationsErrorResponseCode.ServiceOperationInvalidParameter
                : ServiceOperationsErrorResponseCode.ServiceOperationFailed;
            throw new ServiceOperationsProviderException(status, code, $"[{ex.Code}] {ex.Message}", ex);
        }
    }

    private Task<IDrasiBackendLease> AcquireForActionAsync(
        DrasiConnectionOptions connectionOptions,
        string? workflowAppLocation,
        CancellationToken ct)
        => _backendFactory.AcquireAsync(connectionOptions, workflowAppLocation, ct, waitForLeadership: false);

    private async Task<ServiceOperationResponse> HandleGetQueryResultsAsync(
        DrasiConnectionOptions connectionOptions,
        InsensitiveDictionary<JToken> parameters,
        string? workflowAppLocation,
        CancellationToken ct)
    {
        var queryId = RequireNonEmptyString(Operations.GetQueryResults, parameters, "queryId");
        await using var lease = await AcquireForActionAsync(connectionOptions, workflowAppLocation, ct)
            .ConfigureAwait(false);
        var rows = await lease.Backend.GetQueryResultsAsync(queryId, ct).ConfigureAwait(false);
        var body = new JObject
        {
            ["queryId"] = queryId,
            ["count"] = rows.Count,
            ["results"] = JsonNodeJTokenBridge.ToJArray(rows),
        };
        return new ServiceOperationResponse(body, HttpStatusCode.OK);
    }

    private async Task<ServiceOperationResponse> HandleWaitForQueryMatchAsync(
        DrasiConnectionOptions connectionOptions,
        InsensitiveDictionary<JToken> parameters,
        string? workflowAppLocation,
        CancellationToken ct)
    {
        var queryId = RequireNonEmptyString(Operations.WaitForQueryMatch, parameters, "queryId");
        var matchField = ReadOptionalString(parameters, "matchField");
        parameters.TryGetValue("matchValue", out var matchValueToken);
        var checkExisting = ReadOptionalBool(parameters, "checkExistingResults", defaultValue: true);
        var timeoutSeconds = Math.Clamp(ReadOptionalInt(parameters, "timeoutSeconds", defaultValue: 240), 1, 3600);
        var initialWaitRaw = ReadOptionalNullableInt(parameters, "initialWaitSeconds");
        var allowedChangeTypes = ParseWaitChangeTypes(ReadStringArray(parameters, "changeTypes"));
        var waitKey = $"{connectionOptions.EngineId}|{queryId}|{matchField}|{matchValueToken}";

        var effectiveWaitSeconds = timeoutSeconds;
        if (initialWaitRaw is > 0)
        {
            var now = DateTimeOffset.UtcNow;
            if (!PrimedWaitKeys.TryGetValue(waitKey, out var primedAt)
                || now - primedAt > TimeSpan.FromMinutes(30))
            {
                PrimedWaitKeys[waitKey] = now;
                effectiveWaitSeconds = Math.Clamp(initialWaitRaw.Value, 1, timeoutSeconds);
            }
        }

        await using var lease = await AcquireForActionAsync(connectionOptions, workflowAppLocation, ct)
            .ConfigureAwait(false);

        if (checkExisting)
        {
            var existing = await TryFindMatchingRowAsync(lease.Backend, queryId, matchField, matchValueToken, ct)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                PrimedWaitKeys.TryRemove(waitKey, out _);
                return new ServiceOperationResponse(existing, HttpStatusCode.OK);
            }
        }

        var matchTcs = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ephemeralReactionId = $"__wait_{Guid.NewGuid():N}";
        await using var subscription = await lease.Backend.SubscribeQueryAsync(
            subscriptionId: ephemeralReactionId,
            queryId: queryId,
            callback: evt =>
            {
                foreach (var diff in evt.Results)
                {
                    if (!allowedChangeTypes.Contains(diff.Type))
                    {
                        continue;
                    }

                    var rowNode = diff.Type switch
                    {
                        DiffType.Update => diff.After ?? diff.Data,
                        DiffType.Delete => diff.Before ?? diff.Data,
                        _ => diff.Data ?? diff.After,
                    };
                    if (rowNode is JsonObject rowObj && RowMatches(rowObj, matchField, matchValueToken))
                    {
                        var matched = (JObject)JsonNodeJTokenBridge.ToJToken(rowObj)!;
                        matchTcs.TrySetResult(matched);
                        break;
                    }
                }

                return Task.CompletedTask;
            },
            durable: false,
            recoveryPolicy: RecoveryPolicy.SkipGap,
            cancellationToken: ct).ConfigureAwait(false);

        // Re-check materialized results after subscribing so no transition between the
        // initial snapshot check and reaction registration can be missed.
        if (checkExisting)
        {
            var existingAfterSubscribe = await TryFindMatchingRowAsync(
                    lease.Backend,
                    queryId,
                    matchField,
                    matchValueToken,
                    ct)
                .ConfigureAwait(false);
            if (existingAfterSubscribe is not null)
            {
                PrimedWaitKeys.TryRemove(waitKey, out _);
                return new ServiceOperationResponse(existingAfterSubscribe, HttpStatusCode.OK);
            }
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(effectiveWaitSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var cancelReg = linkedCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested)
            {
                matchTcs.TrySetCanceled(ct);
            }
            else
            {
                matchTcs.TrySetException(new TimeoutException());
            }
        });

        try
        {
            var matchedRow = await matchTcs.Task.ConfigureAwait(false);
            PrimedWaitKeys.TryRemove(waitKey, out _);
            return new ServiceOperationResponse(matchedRow, HttpStatusCode.OK);
        }
        catch (TimeoutException)
        {
            return new ServiceOperationResponse(
                new JObject
                {
                    ["queryId"] = queryId,
                    ["status"] = "WaitingForMatch",
                },
                HttpStatusCode.RequestTimeout,
                TimeSpan.FromSeconds(1),
                diagnosticId: null);
        }
    }

    private static async Task<JObject?> TryFindMatchingRowAsync(
        IDrasiBackend backend,
        string queryId,
        string? matchField,
        JToken? matchValueToken,
        CancellationToken ct)
    {
        var rows = await backend.GetQueryResultsAsync(queryId, ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            if (RowMatches(row, matchField, matchValueToken))
            {
                return (JObject)JsonNodeJTokenBridge.ToJToken(row)!;
            }
        }

        return null;
    }

    private static bool RowMatches(JsonObject row, string? matchField, JToken? expectedToken)
    {
        if (string.IsNullOrWhiteSpace(matchField))
        {
            return true;
        }

        JsonNode? candidate = null;
        if (!row.TryGetPropertyValue(matchField, out candidate))
        {
            foreach (var kv in row)
            {
                if (string.Equals(kv.Key, matchField, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = kv.Value;
                    break;
                }
            }
        }

        var candidateToken = JsonNodeJTokenBridge.ToJToken(candidate);
        if (expectedToken is null || expectedToken.Type == JTokenType.Undefined || expectedToken.Type == JTokenType.Null)
        {
            return candidateToken is null || candidateToken.Type == JTokenType.Null;
        }

        if (candidateToken is null || candidateToken.Type == JTokenType.Null)
        {
            return false;
        }

        if (JToken.DeepEquals(candidateToken, expectedToken))
        {
            return true;
        }

        var left = Convert.ToString(candidateToken, System.Globalization.CultureInfo.InvariantCulture);
        var right = Convert.ToString(expectedToken, System.Globalization.CultureInfo.InvariantCulture);
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        if (decimal.TryParse(left, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var dLeft)
            && decimal.TryParse(right, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var dRight))
        {
            return dLeft == dRight;
        }

        return false;
    }

    private static HashSet<DiffType> ParseWaitChangeTypes(IReadOnlyList<string> raw)
    {
        if (raw.Count == 0)
        {
            return [DiffType.Add, DiffType.Update];
        }

        var set = new HashSet<DiffType>();
        foreach (var item in raw)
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

        return set.Count > 0 ? set : [DiffType.Add, DiffType.Update];
    }

    private async Task<ServiceOperationResponse> HandlePushGraphChangeAsync(
        DrasiConnectionOptions connectionOptions,
        InsensitiveDictionary<JToken> parameters,
        string? workflowAppLocation,
        CancellationToken ct)
    {
        var sourceId = RequireNonEmptyString(Operations.PushGraphChange, parameters, "sourceId");
        var opRaw = RequireNonEmptyString(Operations.PushGraphChange, parameters, "operation");
        var id = RequireNonEmptyString(Operations.PushGraphChange, parameters, "id");

        var changeOp = opRaw.Trim().ToLowerInvariant() switch
        {
            "insert" or "add" => ChangeOp.Insert,
            "update" or "modify" => ChangeOp.Update,
            "delete" or "remove" => ChangeOp.Delete,
            _ => throw new ServiceOperationsProviderException(
                HttpStatusCode.BadRequest,
                ServiceOperationsErrorResponseCode.ServiceOperationInvalidParameter,
                $"Unknown graph operation '{opRaw}'. Expected Insert, Update, or Delete."),
        };

        var elementType = ReadOptionalString(parameters, "elementType") ?? "Node";
        var isRelation = string.Equals(elementType, "Relation", StringComparison.OrdinalIgnoreCase);
        var startId = ReadOptionalString(parameters, "startId");
        var endId = ReadOptionalString(parameters, "endId");

        if (isRelation && changeOp != ChangeOp.Delete && (string.IsNullOrWhiteSpace(startId) || string.IsNullOrWhiteSpace(endId)))
        {
            throw new ServiceOperationsProviderException(
                HttpStatusCode.BadRequest,
                ServiceOperationsErrorResponseCode.ServiceOperationInvalidParameter,
                "Relation Insert/Update requires both 'startId' and 'endId'.");
        }

        var labels = ReadStringArray(parameters, "labels");
        JsonObject? properties = null;
        if (parameters.TryGetValue("properties", out var propsToken))
        {
            properties = JsonNodeJTokenBridge.ToJsonObject(propsToken);
        }

        long? effectiveFrom = null;
        if (parameters.TryGetValue("effectiveFrom", out var efToken)
            && efToken is not null
            && efToken.Type != JTokenType.Null)
        {
            effectiveFrom = efToken.Value<long>();
        }

        var change = new SourceChange
        {
            Op = changeOp,
            Id = id,
            Labels = labels.Count > 0 ? labels : null,
            Properties = properties,
            StartId = isRelation ? startId : null,
            EndId = isRelation ? endId : null,
            EffectiveFrom = effectiveFrom,
        };

        await using var lease = await AcquireForActionAsync(connectionOptions, workflowAppLocation, ct)
            .ConfigureAwait(false);
        await lease.Backend.PushGraphChangeAsync(sourceId, change, ct).ConfigureAwait(false);

        var body = new JObject
        {
            ["sourceId"] = sourceId,
            ["id"] = id,
            ["operation"] = changeOp.ToString(),
            ["elementType"] = isRelation ? "Relation" : "Node",
            ["accepted"] = true,
        };
        return new ServiceOperationResponse(body, HttpStatusCode.Accepted);
    }

    private async Task<ServiceOperationResponse> HandleEnsureQueryAsync(
        DrasiConnectionOptions connectionOptions,
        InsensitiveDictionary<JToken> parameters,
        string? workflowAppLocation,
        CancellationToken ct)
    {
        var queryId = RequireNonEmptyString(Operations.EnsureQuery, parameters, "queryId");
        var queryText = RequireNonEmptyString(Operations.EnsureQuery, parameters, "query");
        var sources = ReadStringArray(parameters, "sources");
        if (sources.Count == 0)
        {
            throw new ServiceOperationsProviderException(
                HttpStatusCode.BadRequest,
                ServiceOperationsErrorResponseCode.ServiceOperationRequiredParameterMissing,
                "Parameter 'sources' must contain at least one source ID.");
        }

        var langRaw = ReadOptionalString(parameters, "language");
        var language = string.Equals(langRaw, "gql", StringComparison.OrdinalIgnoreCase)
            ? QueryLanguage.Gql
            : QueryLanguage.Cypher;
        var waitForRunning = ReadOptionalBool(parameters, "waitForRunning", defaultValue: true);

        await using var lease = await AcquireForActionAsync(connectionOptions, workflowAppLocation, ct)
            .ConfigureAwait(false);
        await lease.Backend.EnsureQueryAsync(
            queryId,
            queryText,
            sources,
            new QueryOptions
            {
                Language = language,
                AutoStart = true,
                EnableBootstrap = true,
            },
            waitForRunning,
            ct).ConfigureAwait(false);

        var body = new JObject
        {
            ["queryId"] = queryId,
            ["status"] = ComponentStatus.Running.ToString(),
        };
        return new ServiceOperationResponse(body, HttpStatusCode.OK);
    }

    private async Task<ServiceOperationResponse> HandleRemoveQueryAsync(
        DrasiConnectionOptions connectionOptions,
        InsensitiveDictionary<JToken> parameters,
        string? workflowAppLocation,
        CancellationToken ct)
    {
        var queryId = RequireNonEmptyString(Operations.RemoveQuery, parameters, "queryId");
        await using var lease = await AcquireForActionAsync(connectionOptions, workflowAppLocation, ct)
            .ConfigureAwait(false);
        await lease.Backend.RemoveQueryAsync(queryId, ct).ConfigureAwait(false);

        var body = new JObject
        {
            ["queryId"] = queryId,
            ["removed"] = true,
        };
        return new ServiceOperationResponse(body, HttpStatusCode.OK);
    }

    private static readonly JsonSerializerSettings SchemaJsonSettings = new()
    {
        NullValueHandling = NullValueHandling.Ignore,
    };

    private async Task<ServiceOperationResponse> HandleListQueriesDynamicAsync(
        DrasiConnectionOptions connectionOptions,
        string? workflowAppLocation,
        CancellationToken ct)
    {
        var items = new JArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (id, _, _) in InspectConfiguredQueries(connectionOptions, workflowAppLocation))
        {
            if (seen.Add(id))
            {
                items.Add(new JObject { ["value"] = id, ["displayName"] = id });
            }
        }

        try
        {
            var lease = await _backendFactory.TryAcquireExistingAsync(connectionOptions, ct)
                .ConfigureAwait(false);
            if (lease is not null)
            {
                await using (lease.ConfigureAwait(false))
                {
                    var running = await lease.Backend.ListQueriesAsync(ct).ConfigureAwait(false);
                    foreach (var q in running)
                    {
                        if (seen.Add(q.Id))
                        {
                            items.Add(new JObject { ["value"] = q.Id, ["displayName"] = $"{q.Id} ({q.Status})" });
                        }
                    }
                }
            }
        }
        catch
        {
            // Design-time list already populated from drasi.json without cold-starting the engine.
        }

        return new ServiceOperationResponse(items, HttpStatusCode.OK);
    }

    private async Task<ServiceOperationResponse> HandleListSourcesDynamicAsync(
        DrasiConnectionOptions connectionOptions,
        string? workflowAppLocation,
        CancellationToken ct)
    {
        var items = new JArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var id in InspectConfiguredSources(connectionOptions, workflowAppLocation))
        {
            if (seen.Add(id))
            {
                items.Add(new JObject { ["value"] = id, ["displayName"] = id });
            }
        }

        try
        {
            var lease = await _backendFactory.TryAcquireExistingAsync(connectionOptions, ct)
                .ConfigureAwait(false);
            if (lease is not null)
            {
                await using (lease.ConfigureAwait(false))
                {
                    var running = await lease.Backend.ListSourcesAsync(ct).ConfigureAwait(false);
                    foreach (var s in running)
                    {
                        if (seen.Add(s.Id))
                        {
                            items.Add(new JObject { ["value"] = s.Id, ["displayName"] = $"{s.Id} ({s.Status})" });
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return new ServiceOperationResponse(items, HttpStatusCode.OK);
    }

    private async Task<ServiceOperationResponse> HandleDynamicSchemaAsync(
        DrasiConnectionOptions connectionOptions,
        InsensitiveDictionary<JToken> parameters,
        string? workflowAppLocation,
        bool isTriggerDiffSchema,
        CancellationToken ct)
    {
        var queryId = ReadOptionalString(parameters, "queryId");
        var queryText = ReadOptionalString(parameters, "query");
        var langRaw = ReadOptionalString(parameters, "language");
        var language = string.Equals(langRaw, "gql", StringComparison.OrdinalIgnoreCase)
            ? QueryLanguage.Gql
            : QueryLanguage.Cypher;

        if (string.IsNullOrWhiteSpace(queryText) && !string.IsNullOrWhiteSpace(queryId))
        {
            var match = InspectConfiguredQueries(connectionOptions, workflowAppLocation)
                .FirstOrDefault(q => string.Equals(q.Id, queryId, StringComparison.Ordinal));
            if (match.QueryText is not null)
            {
                queryText = match.QueryText;
                language = match.Language;
            }
        }

        GraphSchema? graphSchema = null;
        try
        {
            var lease = await _backendFactory.TryAcquireExistingAsync(connectionOptions, ct)
                .ConfigureAwait(false);
            if (lease is not null)
            {
                await using (lease.ConfigureAwait(false))
                {
                    graphSchema = await lease.Backend.GetGraphSchemaAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Optional enrichment only; Engine.DescribeQuery extracts RETURN columns offline without starting sources.
        }

        var schema = isTriggerDiffSchema
            ? QueryDynamicSchemaBuilder.BuildDiffItemSchema(queryText, language, graphSchema)
            : QueryDynamicSchemaBuilder.BuildRowSchema(queryText, language, graphSchema, "Result Row");

        var serialized = JObject.Parse(JsonConvert.SerializeObject(schema, SchemaJsonSettings));
        return new ServiceOperationResponse(serialized, HttpStatusCode.OK);
    }

    private IEnumerable<(string Id, string QueryText, QueryLanguage Language)> InspectConfiguredQueries(
        DrasiConnectionOptions options,
        string? workflowAppLocation)
    {
        var configObj = TryReadStaticConfig(options, workflowAppLocation);
        if (configObj?["queries"] is not JsonArray queries)
        {
            yield break;
        }

        foreach (var item in queries)
        {
            if (item is not JsonObject q)
            {
                continue;
            }

            var id = q["id"]?.GetValue<string>();
            var text = q["query"]?.GetValue<string>();
            var lang = q["language"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(text))
            {
                yield return (
                    id!,
                    text!,
                    string.Equals(lang, "gql", StringComparison.OrdinalIgnoreCase)
                        ? QueryLanguage.Gql
                        : QueryLanguage.Cypher);
            }
        }
    }

    private IEnumerable<string> InspectConfiguredSources(
        DrasiConnectionOptions options,
        string? workflowAppLocation)
    {
        var configObj = TryReadStaticConfig(options, workflowAppLocation);
        if (configObj?["sources"] is not JsonArray sources)
        {
            yield break;
        }

        foreach (var item in sources)
        {
            var id = item?["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id))
            {
                yield return id!;
            }
        }
    }

    private JsonObject? TryReadStaticConfig(DrasiConnectionOptions options, string? workflowAppLocation)
        => DrasiConfigReader.LoadOptional(options, _pathResolver, workflowAppLocation, throwOnError: false);

    private static string RequireNonEmptyString(
        string operationId,
        InsensitiveDictionary<JToken> parameters,
        string parameterName)
    {
        var val = ReadOptionalString(parameters, parameterName);
        if (string.IsNullOrWhiteSpace(val))
        {
            throw new ServiceOperationsProviderException(
                HttpStatusCode.BadRequest,
                ServiceOperationsErrorResponseCode.ServiceOperationRequiredParameterMissing,
                $"Operation '{operationId}' requires non-empty parameter '{parameterName}'.");
        }

        return val!;
    }

    private static string? ReadOptionalString(InsensitiveDictionary<JToken> parameters, string parameterName)
    {
        if (!parameters.TryGetValue(parameterName, out var token)
            || token is null
            || token.Type == JTokenType.Null
            || token.Type == JTokenType.Undefined)
        {
            return null;
        }

        return token.Value<string>();
    }

    private static bool ReadOptionalBool(
        InsensitiveDictionary<JToken> parameters,
        string parameterName,
        bool defaultValue)
    {
        if (!parameters.TryGetValue(parameterName, out var token)
            || token is null
            || token.Type == JTokenType.Null)
        {
            return defaultValue;
        }

        if (token.Type == JTokenType.Boolean)
        {
            return token.Value<bool>();
        }

        return bool.TryParse(token.ToString(), out var parsed) ? parsed : defaultValue;
    }

    private static int ReadOptionalInt(
        InsensitiveDictionary<JToken> parameters,
        string parameterName,
        int defaultValue)
        => ReadOptionalNullableInt(parameters, parameterName) ?? defaultValue;

    private static int? ReadOptionalNullableInt(
        InsensitiveDictionary<JToken> parameters,
        string parameterName)
    {
        if (!parameters.TryGetValue(parameterName, out var token)
            || token is null
            || token.Type == JTokenType.Null
            || token.Type == JTokenType.Undefined)
        {
            return null;
        }

        if (token.Type == JTokenType.Integer)
        {
            return token.Value<int>();
        }

        return int.TryParse(token.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static IReadOnlyList<string> ReadStringArray(InsensitiveDictionary<JToken> parameters, string parameterName)
    {
        if (!parameters.TryGetValue(parameterName, out var token)
            || token is null
            || token.Type == JTokenType.Null)
        {
            return [];
        }

        if (token is JArray arr)
        {
            return arr.Values<string>()
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim())
                .ToArray();
        }

        return DrasiTriggerConfiguration.ParseStringList(token.ToString());
    }

    private static void CopyStringOrArrayParam(
        InsensitiveDictionary<JToken> source,
        Dictionary<string, JToken> destination,
        string name)
    {
        if (!source.TryGetValue(name, out var token) || token is null || token.Type == JTokenType.Null)
        {
            return;
        }

        destination[name] = token.Type == JTokenType.Array
            ? JToken.FromObject(token.ToString(Formatting.None))
            : JToken.FromObject(token.ToString());
    }

    private static void CopyBoolParam(
        InsensitiveDictionary<JToken> source,
        Dictionary<string, JToken> destination,
        string name)
    {
        if (!source.TryGetValue(name, out var token) || token is null || token.Type == JTokenType.Null)
        {
            return;
        }

        if (token.Type == JTokenType.Boolean)
        {
            destination[name] = JToken.FromObject(token.Value<bool>());
        }
        else if (bool.TryParse(token.ToString(), out var parsed))
        {
            destination[name] = JToken.FromObject(parsed);
        }
    }
}
