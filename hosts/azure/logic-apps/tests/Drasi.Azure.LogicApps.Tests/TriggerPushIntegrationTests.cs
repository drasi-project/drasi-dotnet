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
using System.Text.Json.Nodes;
using Drasi;
using Microsoft.Azure.WebJobs;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Drasi.Azure.LogicApps.Tests;

public sealed class TriggerPushIntegrationTests
{
    public static readonly ConcurrentQueue<JObject> ReceivedItems = new();
    public static readonly ConcurrentQueue<JObject> SecondFunctionItems = new();

    [Fact]
    public async Task WebJobsHostReceivesNormalizedAddUpdateAndDeletePayloadsViaPushTrigger()
    {
        while (ReceivedItems.TryDequeue(out _))
        {
        }

        while (SecondFunctionItems.TryDequeue(out _))
        {
        }

        await using var scope = new TempTestScope();
        var connOpts = scope.CreateEmbeddedOptions(
            engineId: "webjobs-push-test",
            enablePersistentStorage: false);

        using var host = new HostBuilder()
            .ConfigureAppConfiguration(cfg =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DrasiTestConn"] = connOpts.ToBindingConnectionString(),
                });
            })
            .ConfigureWebJobs(wj =>
            {
                DrasiStartup.RegisterDrasiServices(wj.Services);
                wj.Services.Replace(ServiceDescriptor.Singleton<IDrasiBackendFactory>(scope.BackendFactory));
                wj.AddExtension<Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Startup.DrasiExtensionConfigProvider>();
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton<ITypeLocator>(new ExplicitTypeLocator(typeof(TestTriggerFunctions)));
            })
            .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning))
            .Build();

        await host.StartAsync();
        try
        {
            await using var lease = await scope.BackendFactory.AcquireAsync(connOpts);

            // 1. Insert -> ADD (normalized after == data, before == null)
            await lease.Backend.PushGraphChangeAsync("records", new SourceChange
            {
                Op = ChangeOp.Insert,
                Id = "rec-1",
                Labels = ["Record"],
                Properties = new JsonObject { ["id"] = "rec-1", ["state"] = "open", ["score"] = 10 },
            });

            var addItem = await DequeueWithinAsync(ReceivedItems, TimeSpan.FromSeconds(10));
            Assert.Equal("ADD", addItem["type"]?.ToString());
            Assert.Equal(JTokenType.Null, addItem["before"]!.Type);
            Assert.Equal("rec-1", addItem["after"]?["id"]?.ToString());
            Assert.Equal(10, addItem["after"]?["score"]?.Value<int>());
            Assert.Equal("rec-1", addItem["data"]?["id"]?.ToString());

            // Both functions in the same declaring class receive the diff without colliding on reaction ID
            var siblingAddItem = await DequeueWithinAsync(SecondFunctionItems, TimeSpan.FromSeconds(10));
            Assert.Equal("rec-1", siblingAddItem["after"]?["id"]?.ToString());

            // 2. Update -> UPDATE (before and after populated)
            await lease.Backend.PushGraphChangeAsync("records", new SourceChange
            {
                Op = ChangeOp.Update,
                Id = "rec-1",
                Labels = ["Record"],
                Properties = new JsonObject { ["id"] = "rec-1", ["state"] = "open", ["score"] = 25 },
            });

            var updateItem = await DequeueWithinAsync(ReceivedItems, TimeSpan.FromSeconds(10));
            Assert.Equal("UPDATE", updateItem["type"]?.ToString());
            Assert.Equal(10, updateItem["before"]?["score"]?.Value<int>());
            Assert.Equal(25, updateItem["after"]?["score"]?.Value<int>());

            // 3. Delete -> DELETE (normalized before == data, after == null)
            await lease.Backend.PushGraphChangeAsync("records", new SourceChange
            {
                Op = ChangeOp.Delete,
                Id = "rec-1",
                Labels = ["Record"],
            });

            var deleteItem = await DequeueWithinAsync(ReceivedItems, TimeSpan.FromSeconds(10));
            Assert.Equal("DELETE", deleteItem["type"]?.ToString());
            Assert.Equal("rec-1", deleteItem["before"]?["id"]?.ToString());
            Assert.Equal(JTokenType.Null, deleteItem["after"]!.Type);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static async Task<JObject> DequeueWithinAsync(ConcurrentQueue<JObject> queue, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (queue.TryDequeue(out var item))
            {
                return item;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("Timed out waiting for Drasi WebJobs trigger invocation.");
    }

    public static class TestTriggerFunctions
    {
        [FunctionName("OnOpenRecordChanged")]
        public static void Run(
            [DrasiTrigger(
                Connection = "DrasiTestConn",
                OperationId = "onInlineQueryChanged",
                QueryId = "open-records",
                Language = "Cypher",
                Query = "MATCH (r:Record) WHERE r.state = 'open' RETURN r.id AS id, r.score AS score",
                Sources = "records",
                IncludeInitialSnapshot = false)]
            JObject[] items)
        {
            foreach (var item in items)
            {
                ReceivedItems.Enqueue(item);
            }
        }

        [FunctionName("OnOpenRecordChangedSecond")]
        public static void RunSecond(
            [DrasiTrigger(
                Connection = "DrasiTestConn",
                OperationId = "onInlineQueryChanged",
                QueryId = "open-records",
                Language = "Cypher",
                Query = "MATCH (r:Record) WHERE r.state = 'open' RETURN r.id AS id, r.score AS score",
                Sources = "records",
                IncludeInitialSnapshot = false)]
            JObject[] items)
        {
            foreach (var item in items)
            {
                SecondFunctionItems.Enqueue(item);
            }
        }
    }

    private sealed class ExplicitTypeLocator(params Type[] types) : ITypeLocator
    {
        public IReadOnlyList<Type> GetTypes() => types;
    }
}
