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
using Microsoft.WindowsAzure.ResourceStack.Common.Swagger.Entities;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Drasi.Azure.LogicApps.Tests;

public sealed class ManifestAndSchemaTests
{
    [Fact]
    public async Task ServiceApiAndOperationsManifestExposeTriggersActionsAndPushRecurrence()
    {
        await using var scope = new TempTestScope();
        var provider = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);

        var api = provider.GetService();
        Assert.Equal("/serviceProviders/drasi", api.Id);
        Assert.Equal("drasi", api.Name);
        Assert.Contains(ApiCapability.Triggers, api.Properties.Capabilities);
        Assert.Contains(ApiCapability.Actions, api.Properties.Capabilities);
        Assert.Equal(2, api.Properties.ConnectionParameterSets.Values.Length);

        var expanded = provider.GetOperations(expandManifest: true).ToList();
        var onChanged = Assert.Single(expanded, o => o.Id == DrasiBrandConstants.Operations.OnQueryResultChanged);
        Assert.Equal(TriggerType.Batch, onChanged.Properties.Trigger);
        Assert.Equal(RecurrenceType.None, onChanged.Properties.Manifest.Recurrence.Type);
        Assert.Contains("queryId", onChanged.Properties.Manifest.Inputs.Required);
        Assert.Contains(
            PayloadConfiguration.WorkflowAppLocation,
            onChanged.Properties.Manifest.DynamicContent.PayloadConfiguration);

        var wireManifest = JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(
            onChanged.Properties.Manifest,
            new Newtonsoft.Json.JsonSerializerSettings
            {
                NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore,
                ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
            }));
        Assert.Equal(
            DrasiBrandConstants.Operations.ListQueriesDynamic,
            wireManifest["inputs"]?["properties"]?["queryId"]?["x-ms-dynamic-list"]?["dynamicState"]?["operationId"]?.ToString());
        Assert.Equal(
            DrasiBrandConstants.Operations.GetTriggerDynamicSchema,
            wireManifest["outputs"]?["properties"]?["body"]?["items"]?["x-ms-dynamic-properties"]?["dynamicState"]?["extension"]?["operationId"]?.ToString());

        var onInline = Assert.Single(expanded, o => o.Id == DrasiBrandConstants.Operations.OnInlineQueryChanged);
        Assert.Equal(RecurrenceType.None, onInline.Properties.Manifest.Recurrence.Type);
        Assert.Contains("query", onInline.Properties.Manifest.Inputs.Required);
        Assert.Contains("sources", onInline.Properties.Manifest.Inputs.Required);

        Assert.Contains(expanded, o => o.Id == DrasiBrandConstants.Operations.GetQueryResults);
        Assert.Contains(expanded, o => o.Id == DrasiBrandConstants.Operations.WaitForQueryMatch);
        Assert.Contains(expanded, o => o.Id == DrasiBrandConstants.Operations.PushGraphChange);
        Assert.Contains(expanded, o => o.Id == DrasiBrandConstants.Operations.EnsureQuery);
        Assert.Contains(expanded, o => o.Id == DrasiBrandConstants.Operations.RemoveQuery);
    }

    [Fact]
    public async Task DynamicSchemaInfersBeforeAfterAndDataTokensFromCypherAndDrasiJson()
    {
        await using var scope = new TempTestScope();
        var appDir = Path.Combine(scope.RootDirectory, "app");
        File.WriteAllText(
            Path.Combine(appDir, "drasi.json"),
            """
            {
              "id": "schema-demo",
              "sources": [{ "id": "events" }],
              "queries": [
                {
                  "id": "active-items",
                  "query": "MATCH (e:Entry) WHERE e.active = true RETURN e.id AS entryId, count(e) AS totalCount",
                  "sources": ["events"]
                }
              ]
            }
            """);

        var provider = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);
        var connParams = new InsensitiveDictionary<JToken>
        {
            ["engineId"] = "schema-demo",
            ["enablePersistentStorage"] = false,
            ["enableLeaderElection"] = false,
        };

        var listResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.ListQueriesDynamic,
            connParams,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>(), appDir));
        Assert.Equal(HttpStatusCode.OK, listResp.HttpStatus);
        var listItems = Assert.IsType<JArray>(listResp.Body);
        Assert.Contains(
            listItems,
            item => item["value"]?.ToString() == "active-items"
                 && item["displayName"]?.ToString() == "active-items");
        Assert.Null(await scope.BackendFactory.TryAcquireExistingAsync(
            new Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends.DrasiConnectionOptions
            {
                EngineId = "schema-demo",
                EnablePersistentStorage = false,
                EnableLeaderElection = false,
            }));

        var schemaResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.GetTriggerDynamicSchema,
            connParams,
            TempTestScope.CreateRequest(
                new InsensitiveDictionary<JToken> { ["queryId"] = "active-items" },
                appDir));
        Assert.Equal(HttpStatusCode.OK, schemaResp.HttpStatus);
        Assert.Null(schemaResp.Body["$ref"]);

        var afterProps = schemaResp.Body["properties"]?["after"]?["properties"] as JObject;
        var beforeProps = schemaResp.Body["properties"]?["before"]?["properties"] as JObject;
        var dataProps = schemaResp.Body["properties"]?["data"]?["properties"] as JObject;

        Assert.NotNull(afterProps);
        Assert.NotNull(beforeProps);
        Assert.NotNull(dataProps);
        Assert.True(afterProps!.ContainsKey("entryId"));
        Assert.Equal("integer", afterProps["totalCount"]?["type"]?.ToString());
        Assert.True(beforeProps!.ContainsKey("entryId"));
        Assert.True(dataProps!.ContainsKey("entryId"));
    }

    [Fact]
    public void QueryDynamicSchemaBuilderFallsBackGracefullyOnIncompleteQuery()
    {
        var schema = QueryDynamicSchemaBuilder.BuildDiffItemSchema("MATCH (n");
        Assert.Equal(SwaggerSchemaType.Object, schema.Type);
        Assert.True(schema.Properties.ContainsKey("after"));
        Assert.True(schema.Properties.ContainsKey("before"));
    }

    [Fact]
    public async Task YamlConfigAutoDiscoversDrasiYamlAndBootsEmbeddedEngineAndSchemas()
    {
        await using var scope = new TempTestScope();
        var appDir = Path.Combine(scope.RootDirectory, "yaml-app");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(
            Path.Combine(appDir, "drasi.yaml"),
            """
            id: yaml-demo
            sources:
              - id: item-events
                autoStart: true
            queries:
              - id: matching-items
                language: cypher
                sources: [item-events]
                query: |
                  MATCH (n:Item)
                  WHERE n.score > 10
                  RETURN n.id AS itemId, n.score AS itemScore
            """);

        var provider = new DrasiServiceOperationsProvider(scope.BackendFactory, scope.PathResolver);
        var connParams = new InsensitiveDictionary<JToken>
        {
            ["engineId"] = "yaml-demo",
            ["enablePersistentStorage"] = false,
            ["enableLeaderElection"] = false,
        };

        var listResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.ListQueriesDynamic,
            connParams,
            TempTestScope.CreateRequest(new InsensitiveDictionary<JToken>(), appDir));
        var listItems = Assert.IsType<JArray>(listResp.Body);
        Assert.Contains(listItems, x => x["value"]?.ToString() == "matching-items");

        var schemaResp = await provider.InvokeOperation(
            DrasiBrandConstants.Operations.GetTriggerDynamicSchema,
            connParams,
            TempTestScope.CreateRequest(
                new InsensitiveDictionary<JToken> { ["queryId"] = "matching-items" },
                appDir));
        var afterProps = schemaResp.Body["properties"]?["after"]?["properties"] as JObject;
        Assert.NotNull(afterProps);
        Assert.True(afterProps!.ContainsKey("itemId"));
        Assert.True(afterProps.ContainsKey("itemScore"));

        // Verify EmbeddedDrasiBackend also boots and executes queries from drasi.yaml
        await using var lease = await scope.BackendFactory.AcquireAsync(
            new Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends.DrasiConnectionOptions
            {
                EngineId = "yaml-demo",
                EnablePersistentStorage = false,
                EnableLeaderElection = false,
            },
            appDir);
        var queries = await lease.Backend.ListQueriesAsync();
        Assert.Contains(queries, q => q.Id == "matching-items");
    }
}
