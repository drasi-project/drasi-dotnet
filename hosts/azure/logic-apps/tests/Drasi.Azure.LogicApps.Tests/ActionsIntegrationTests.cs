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
    public async Task WaitForQueryMatchResolvesOnLiveMutationExistingRowAndTimesOutWith408()
    {
        await using var scope = new TempTestScope();
        var provider = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);
        var conn = new InsensitiveDictionary<JToken>
        {
            ["engineId"] = "wait-e2e",
            ["enablePersistentStorage"] = false,
            ["enableLeaderElection"] = false,
        };

        await provider.InvokeOperation(
            DrasiBrandConstants.Operations.EnsureQuery,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["queryId"] = "stage-ready",
                ["language"] = "Cypher",
                ["query"] = "MATCH (t:Ticket) WHERE t.stage = 'approved' RETURN t.num AS ticketNum, t.owner AS owner",
                ["sources"] = new JArray("ticket-src"),
            }));

        // 1. Timeout returns retryable 408 RequestTimeout when no match arrives in window
        var timeoutResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.WaitForQueryMatch,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["queryId"] = "stage-ready",
                ["matchField"] = "ticketNum",
                ["matchValue"] = "42",
                ["timeoutSeconds"] = 1,
            }));
        Assert.Equal(HttpStatusCode.RequestTimeout, timeoutResp.HttpStatus);

        // 2. Start waiting for ticketNum == "42" while pushing non-matching & matching mutations
        var waitTask = provider.InvokeOperation(
            DrasiBrandConstants.Operations.WaitForQueryMatch,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["queryId"] = "stage-ready",
                ["matchField"] = "ticketNum",
                ["matchValue"] = "42", // string matches integer 42 in projected result
                ["timeoutSeconds"] = 10,
            }));

        await Task.Delay(100);

        // Push another ticket first (ticketNum = 99) -> should NOT resolve waitTask for 42
        await provider.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "ticket-src",
                ["operation"] = "Insert",
                ["elementType"] = "Node",
                ["id"] = "t-99",
                ["labels"] = new JArray("Ticket"),
                ["properties"] = new JObject { ["num"] = 99, ["stage"] = "approved", ["owner"] = "Bob" },
            }));

        await Task.Delay(100);
        Assert.False(waitTask.IsCompleted);

        // Now push ticket 42 in 'draft', then update to 'approved'
        await provider.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "ticket-src",
                ["operation"] = "Insert",
                ["elementType"] = "Node",
                ["id"] = "t-42",
                ["labels"] = new JArray("Ticket"),
                ["properties"] = new JObject { ["num"] = 42, ["stage"] = "draft", ["owner"] = "Ada" },
            }));

        await provider.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "ticket-src",
                ["operation"] = "Update",
                ["elementType"] = "Node",
                ["id"] = "t-42",
                ["labels"] = new JArray("Ticket"),
                ["properties"] = new JObject { ["num"] = 42, ["stage"] = "approved", ["owner"] = "Ada" },
            }));

        var matchedResp = await waitTask;
        Assert.Equal(HttpStatusCode.OK, matchedResp.HttpStatus);
        Assert.Equal(42, matchedResp.Body["ticketNum"]?.Value<int>());
        Assert.Equal("Ada", matchedResp.Body["owner"]?.ToString());

        // 3. Subsequent WaitForQueryMatch with checkExistingResults=true resolves immediately
        var immediateResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.WaitForQueryMatch,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["queryId"] = "stage-ready",
                ["matchField"] = "ticketNum",
                ["matchValue"] = 99,
                ["timeoutSeconds"] = 2,
            }));
        Assert.Equal(HttpStatusCode.OK, immediateResp.HttpStatus);
        Assert.Equal("Bob", immediateResp.Body["owner"]?.ToString());

        // 4. initialWaitSeconds primes on first call across separate provider instances, then waits full timeoutSeconds
        var firstProbeResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.WaitForQueryMatch,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["queryId"] = "stage-ready",
                ["matchField"] = "ticketNum",
                ["matchValue"] = "777",
                ["initialWaitSeconds"] = 1,
                ["timeoutSeconds"] = 15,
            }));
        Assert.Equal(HttpStatusCode.RequestTimeout, firstProbeResp.HttpStatus);

        var secondProviderInstance = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);
        var secondWaitTask = secondProviderInstance.InvokeOperation(
            DrasiBrandConstants.Operations.WaitForQueryMatch,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["queryId"] = "stage-ready",
                ["matchField"] = "ticketNum",
                ["matchValue"] = "777",
                ["initialWaitSeconds"] = 1,
                ["timeoutSeconds"] = 15,
            }));

        await Task.Delay(1500);
        Assert.False(secondWaitTask.IsCompleted); // Still waiting past 1s because first call already primed

        await secondProviderInstance.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "ticket-src",
                ["operation"] = "Insert",
                ["elementType"] = "Node",
                ["id"] = "t-777",
                ["labels"] = new JArray("Ticket"),
                ["properties"] = new JObject { ["num"] = 777, ["stage"] = "approved", ["owner"] = "Grace" },
            }));

        var secondResp = await secondWaitTask;
        Assert.Equal(HttpStatusCode.OK, secondResp.HttpStatus);
        Assert.Equal("Grace", secondResp.Body["owner"]?.ToString());
    }

    [Fact]
    public async Task ConcurrentFirstTimePushGraphChangesToNewSourceDoNotRace()
    {
        await using var scope = new TempTestScope();
        var provider = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);
        var conn = new InsensitiveDictionary<JToken>
        {
            ["engineId"] = "concurrent-src-e2e",
            ["enablePersistentStorage"] = false,
            ["enableLeaderElection"] = false,
        };

        var tasks = Enumerable.Range(1, 8).Select(i => provider.InvokeOperation(
            DrasiBrandConstants.Operations.PushGraphChange,
            conn,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>
            {
                ["sourceId"] = "brand-new-source",
                ["operation"] = "Insert",
                ["elementType"] = "Node",
                ["id"] = $"node-{i}",
                ["labels"] = new JArray("Item"),
                ["properties"] = new JObject { ["id"] = $"node-{i}" },
            }))).ToArray();

        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Accepted, r.HttpStatus));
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
