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

using System.Runtime.Serialization;
using System.Text.Json.Nodes;
using Drasi;
using Microsoft.Azure.WebJobs.Host.Executors;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Drasi.Azure.LogicApps.Tests;

public sealed class DurableCheckpointTests
{
    [Fact]
    public async Task TransientExecutorFailureRetriesAndAdvancesCheckpointOnlyOnSuccess()
    {
        await using var scope = new TempTestScope();
        var connOpts = scope.CreateEmbeddedOptions(
            engineId: "durable-retry-test",
            enablePersistentStorage: true);

        var attempts = 0;
        var delivered = new TaskCompletionSource<DrasiTriggerBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new StubExecutor((data, _) =>
        {
            var current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                return Task.FromResult(CreateFunctionResult(succeeded: false, new InvalidOperationException("Simulated transient workflow error")));
            }

            delivered.TrySetResult((DrasiTriggerBatch)data.TriggerValue);
            return Task.FromResult(CreateFunctionResult(succeeded: true));
        });

        var config = new DrasiTriggerConfiguration
        {
            ConnectionOptions = connOpts,
            OperationId = "onInlineQueryChanged",
            WorkflowName = "DurableFlow",
            QueryId = "durable-q",
            Language = QueryLanguage.Cypher,
            Query = "MATCH (n:Item) RETURN n.id AS id",
            Sources = ["items"],
            IncludeInitialSnapshot = false,
            MaxDeliveryRetries = 2,
        };

        using var listener = new DrasiTriggerListener(
            executor,
            config,
            scope.BackendFactory,
            NullLogger.Instance);

        await listener.StartAsync(CancellationToken.None);
        try
        {
            await using var lease = await scope.BackendFactory.AcquireAsync(connOpts);
            Assert.True(lease.Backend.IsDurableCapable);

            await lease.Backend.PushGraphChangeAsync("items", new SourceChange
            {
                Op = ChangeOp.Insert,
                Id = "item-1",
                Labels = ["Item"],
                Properties = new JsonObject { ["id"] = "item-1" },
            });

            var batch = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, Volatile.Read(ref attempts));
            Assert.Single(batch.Items);
            Assert.Equal("item-1", batch.Items[0]["after"]?["id"]?.ToString());
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task InitialSnapshotIsSuppressedByDefaultWhenQueryAlreadyHasRows()
    {
        await using var scope = new TempTestScope();
        var connOpts = scope.CreateEmbeddedOptions(
            engineId: "snapshot-suppress-test",
            enablePersistentStorage: false);

        await using var lease = await scope.BackendFactory.AcquireAsync(connOpts);
        await lease.Backend.EnsureQueryAsync(
            "preseeded-q",
            "MATCH (n:Item) RETURN n.id AS id",
            ["items"]);
        await lease.Backend.PushGraphChangeAsync("items", new SourceChange
        {
            Op = ChangeOp.Insert,
            Id = "seed-1",
            Labels = ["Item"],
            Properties = new JsonObject { ["id"] = "seed-1" },
        });

        // Wait until seed-1 is in GetQueryResults
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while ((await lease.Backend.GetQueryResultsAsync("preseeded-q")).Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        var receivedIds = new List<string>();
        var secondSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new StubExecutor((data, _) =>
        {
            var batch = (DrasiTriggerBatch)data.TriggerValue;
            foreach (var item in batch.Items)
            {
                var id = item["after"]?["id"]?.ToString() ?? "";
                lock (receivedIds)
                {
                    receivedIds.Add(id);
                }

                if (id == "live-2")
                {
                    secondSeen.TrySetResult();
                }
            }

            return Task.FromResult(CreateFunctionResult(succeeded: true));
        });

        using var listener = new DrasiTriggerListener(
            executor,
            new DrasiTriggerConfiguration
            {
                ConnectionOptions = connOpts,
                OperationId = "onQueryResultChanged",
                WorkflowName = "LiveOnlyFlow",
                QueryId = "preseeded-q",
                IncludeInitialSnapshot = false,
            },
            scope.BackendFactory,
            NullLogger.Instance);

        await listener.StartAsync(CancellationToken.None);
        try
        {
            await lease.Backend.PushGraphChangeAsync("items", new SourceChange
            {
                Op = ChangeOp.Insert,
                Id = "live-2",
                Labels = ["Item"],
                Properties = new JsonObject { ["id"] = "live-2" },
            });

            await secondSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            lock (receivedIds)
            {
                Assert.DoesNotContain("seed-1", receivedIds);
                Assert.Contains("live-2", receivedIds);
            }
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableListenerWithSkipGapRecoversAcrossQueryEpochChange()
    {
        await using var scope = new TempTestScope();
        var connOpts = scope.CreateEmbeddedOptions(
            engineId: "durable-epoch-reset",
            enablePersistentStorage: true) with
        {
            RecoveryPolicy = RecoveryPolicy.AutoReset,
        };

        var executor = new StubExecutor((_, _) => Task.FromResult(CreateFunctionResult(succeeded: true)));

        // Epoch 1: start durable listener and persist initial checkpoint in state.redb
        using (var listener1 = new DrasiTriggerListener(
            executor,
            new DrasiTriggerConfiguration
            {
                ConnectionOptions = connOpts,
                OperationId = "onInlineQueryChanged",
                WorkflowName = "EpochFlow",
                QueryId = "epoch-q",
                Query = "MATCH (n:Item) WHERE n.v > 0 RETURN n.id AS id",
                Sources = ["items"],
                RemoveQueryOnStop = true,
            },
            scope.BackendFactory,
            NullLogger.Instance))
        {
            await listener1.StartAsync(CancellationToken.None);
            await listener1.StopAsync(CancellationToken.None);
        }

        // Epoch 2: query definition changes (new config_hash) while state.redb retains Epoch 1 checkpoint
        var delivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor2 = new StubExecutor((data, _) =>
        {
            var batch = (DrasiTriggerBatch)data.TriggerValue;
            var id = batch.Items.FirstOrDefault()?["after"]?["id"]?.ToString();
            if (id is not null)
            {
                delivered.TrySetResult(id);
            }

            return Task.FromResult(CreateFunctionResult(succeeded: true));
        });

        using var listener2 = new DrasiTriggerListener(
            executor2,
            new DrasiTriggerConfiguration
            {
                ConnectionOptions = connOpts,
                OperationId = "onInlineQueryChanged",
                WorkflowName = "EpochFlow",
                QueryId = "epoch-q",
                Query = "MATCH (n:Item) WHERE n.v > 10 RETURN n.id AS id, n.v AS val",
                Sources = ["items"],
            },
            scope.BackendFactory,
            NullLogger.Instance);

        await listener2.StartAsync(CancellationToken.None);
        try
        {
            await using var lease = await scope.BackendFactory.AcquireAsync(connOpts);
            await lease.Backend.PushGraphChangeAsync("items", new SourceChange
            {
                Op = ChangeOp.Insert,
                Id = "epoch2-item",
                Labels = ["Item"],
                Properties = new JsonObject { ["id"] = "epoch2-item", ["v"] = 42 },
            });

            Assert.Equal("epoch2-item", await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await listener2.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task EmbeddedBackendResetsUnrecoverableStateOnlyWhenRecoveryPolicyIsNonStrict()
    {
        await using var scope = new TempTestScope();
        var appDir = Path.Combine(scope.RootDirectory, "self-heal-app");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(
            Path.Combine(appDir, "drasi.yaml"),
            """
            id: self-heal-test
            sources:
              - id: events
            queries:
              - id: q1
                sources: [events]
                query: MATCH (e:Event) RETURN e.id AS id
            """);

        // Under Strict policy, startup must fail closed without deleting corrupted state.redb
        var strictOpts = scope.CreateEmbeddedOptions("self-heal-test", enablePersistentStorage: true) with
        {
            ConfigPath = Path.Combine(appDir, "drasi.yaml"),
            RecoveryPolicy = RecoveryPolicy.Strict,
        };
        var paths = scope.PathResolver.ResolveStorePaths("self-heal-test", strictOpts.LocalStorageDirectory);
        // Simulate corrupted/incompatible state.redb alongside a cached plugin artifact
        File.WriteAllBytes(paths.StateStoreFilePath, [0xDE, 0xAD, 0xBE, 0xEF]);
        var cachedPluginMarker = Path.Combine(paths.StagedPluginsDirectoryPath, "plugins.lock");
        File.WriteAllText(cachedPluginMarker, "{}");

        await Assert.ThrowsAnyAsync<DrasiException>(() => scope.BackendFactory.AcquireAsync(strictOpts, appDir));
        Assert.Equal(4, new FileInfo(paths.StateStoreFilePath).Length);

        // Under SkipGap policy, startup resets state.redb/index/wal, preserves plugins/, and boots cleanly
        var skipGapOpts = strictOpts with { RecoveryPolicy = RecoveryPolicy.SkipGap };
        await using var lease = await scope.BackendFactory.AcquireAsync(skipGapOpts, appDir);
        var queries = await lease.Backend.ListQueriesAsync();
        Assert.Contains(queries, q => q.Id == "q1");
        Assert.True(File.Exists(cachedPluginMarker));
    }

    private static FunctionResult CreateFunctionResult(bool succeeded, Exception? exception = null)
    {
        var ctor = typeof(FunctionResult).GetConstructor([typeof(bool)])
            ?? typeof(FunctionResult).GetConstructor([typeof(Exception)]);
        if (succeeded && typeof(FunctionResult).GetConstructor([typeof(bool)]) is { } boolCtor)
        {
            return (FunctionResult)boolCtor.Invoke([true]);
        }

        if (!succeeded && exception is not null && typeof(FunctionResult).GetConstructor([typeof(Exception)]) is { } exCtor)
        {
            return (FunctionResult)exCtor.Invoke([exception]);
        }

#pragma warning disable SYSLIB0050
        var obj = (FunctionResult)FormatterServices.GetUninitializedObject(typeof(FunctionResult));
#pragma warning restore SYSLIB0050
        typeof(FunctionResult).GetProperty(nameof(FunctionResult.Succeeded))?.SetValue(obj, succeeded);
        typeof(FunctionResult).GetProperty(nameof(FunctionResult.Exception))?.SetValue(obj, exception);
        return obj;
    }

    private sealed class StubExecutor(Func<TriggeredFunctionData, CancellationToken, Task<FunctionResult>> handler)
        : ITriggeredFunctionExecutor
    {
        public Task<FunctionResult> TryExecuteAsync(TriggeredFunctionData input, CancellationToken cancellationToken)
            => handler(input, cancellationToken);
    }
}
