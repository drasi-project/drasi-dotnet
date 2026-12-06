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

using System.Net;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Drasi.Azure.LogicApps.Tests;

public sealed class ActionsIntegrationTests
{
    [Fact]
    public async Task EnsureQueryPushNodeAndRelationChangesGetResultsAndRemoveQueryWorkEndToEnd()
    {
        await using var scope = new TempTestScope();
        var provider = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);
        var conn = new InsensitiveDictionary<JToken>
        {
            ["engineId"] = "actions-e2e",
            ["enablePersistentStorage"] = false,
            ["enableLeaderElection"] = false,
        };

        // 1. EnsureQuery over nodes + relations
        var ensureResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.EnsureQuery,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["queryId"] = "linked-nodes",
                ["language"] = "Cypher",
                ["query"] = "MATCH (a:Asset)-[:ASSIGNED_TO]->(g:Group) RETURN a.id AS assetId, g.name AS groupName",
                ["sources"] = new JArray("graph-src"),
            }));
        Assert.Equal(HttpStatusCode.OK, ensureResp.HttpStatus);
        Assert.Equal("Running", ensureResp.Body["status"]?.ToString());

        // 2. Push Node a1
        var nodeA = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "graph-src",
                ["operation"] = "Insert",
                ["elementType"] = "Node",
                ["id"] = "a1",
                ["labels"] = new JArray("Asset"),
                ["properties"] = new JObject { ["id"] = "a1" },
            }));
        Assert.Equal(HttpStatusCode.Accepted, nodeA.HttpStatus);

        // 3. Push Node g1
        await provider.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "graph-src",
                ["operation"] = "Insert",
                ["elementType"] = "Node",
                ["id"] = "g1",
                ["labels"] = new JArray("Group"),
                ["properties"] = new JObject { ["id"] = "g1", ["name"] = "Alpha" },
            }));

        // 4. Push Relation r1 connecting a1 -> g1
        await provider.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "graph-src",
                ["operation"] = "Insert",
                ["elementType"] = "Relation",
                ["id"] = "r1",
                ["labels"] = new JArray("ASSIGNED_TO"),
                ["startId"] = "a1",
                ["endId"] = "g1",
                ["properties"] = new JObject(),
            }));

        // 5. Poll GetQueryResults until row materializes
        JObject? resultsBody = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var getResp = await provider.InvokeOperation(
                DrasiBrandConstants.Operations.GetQueryResults,
                conn,
                TempTestScope.CreateRequest(new InsensitiveDictionary<JToken> { ["queryId"] = "linked-nodes" }));
            if (getResp.Body["count"]?.Value<int>() == 1)
            {
                resultsBody = (JObject)getResp.Body;
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(resultsBody);
        Assert.Equal("a1", resultsBody!["results"]?[0]?["assetId"]?.ToString());
        Assert.Equal("Alpha", resultsBody["results"]?[0]?["groupName"]?.ToString());

        // 6. RemoveQuery
        var removeResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.RemoveQuery,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken> { ["queryId"] = "linked-nodes" }));
        Assert.Equal(HttpStatusCode.OK, removeResp.HttpStatus);
        Assert.True(removeResp.Body["removed"]?.Value<bool>());
    }

    [Fact]
    public async Task RemoteModeStubThrowsClearNotSupportedException()
    {
        await using var scope = new TempTestScope();
        var provider = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);
        var remoteConn = new InsensitiveDictionary<JToken>
        {
            ["serverUrl"] = "https://drasi.example.internal",
        };

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            provider.InvokeOperation(
                DrasiBrandConstants.Operations.GetQueryResults,
                remoteConn,
                TempTestScope.CreateRequest(new InsensitiveDictionary<JToken> { ["queryId"] = "q1" })));
    }
}
