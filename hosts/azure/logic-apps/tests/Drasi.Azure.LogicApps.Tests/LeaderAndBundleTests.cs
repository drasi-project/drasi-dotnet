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

using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;
using Drasi;
using Drasi.Azure.LogicApps.Cli;
using Microsoft.Azure.WebJobs.Host;
using Microsoft.Azure.WebJobs.Host.Executors;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Drasi.Azure.LogicApps.Tests;

public sealed class LeaderAndBundleTests
{
#pragma warning disable CS0618
    [Fact]
    public async Task LeaderLeaseLossShutsDownEmbeddedEngineAndReleasesStoreLocksForNextWorker()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-leader-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var lockMgr = new InMemoryDistributedLockManager();
            var resolver = new DrasiStoragePathResolver(rootOverride: tempRoot);

            var worker1Coord = new DrasiLeaderCoordinator(
                lockMgr,
                leaseDuration: TimeSpan.FromSeconds(5),
                renewInterval: TimeSpan.FromMilliseconds(80),
                retryInterval: TimeSpan.FromMilliseconds(50));

            var worker2Coord = new DrasiLeaderCoordinator(
                lockMgr,
                leaseDuration: TimeSpan.FromSeconds(5),
                renewInterval: TimeSpan.FromMilliseconds(80),
                retryInterval: TimeSpan.FromMilliseconds(50));

            var opts = new DrasiConnectionOptions
            {
                Mode = DrasiBackendMode.Embedded,
                EngineId = "shared-engine",
                EnablePersistentStorage = true,
                LocalStorageDirectory = tempRoot,
                EnableLeaderElection = true,
            };

            await using var backend1 = new EmbeddedDrasiBackend(opts, resolver, worker1Coord);
            await backend1.EnsureStartedAsync();

            // Worker 2 starts waiting passively because worker 1 holds the lease
            await using var backend2 = new EmbeddedDrasiBackend(opts, resolver, worker2Coord);
            var worker2StartTask = backend2.EnsureStartedAsync();
            await Task.Delay(150);
            Assert.False(worker2StartTask.IsCompleted);

            // Simulate lease loss on worker 1 -> triggers ShutdownAsync (releasing RocksDB + redb state/WAL locks)
            // Keep lease unavailable until worker 1 finishes ShutdownAsync, then hand lease to worker 2.
            lockMgr.BlockAcquisitions = true;
            lockMgr.RevokeCurrentLease();

            var faultDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!backend1.FaultedToken.IsCancellationRequested && DateTime.UtcNow < faultDeadline)
            {
                await Task.Delay(25);
            }

            Assert.True(backend1.FaultedToken.IsCancellationRequested);
            lockMgr.BlockAcquisitions = false;

            // Worker 2 now acquires the lease and opens the exact same local RocksDB/redb store directory cleanly
            await worker2StartTask.WaitAsync(TimeSpan.FromSeconds(10));
            var queries = await backend2.ListQueriesAsync();
            Assert.Empty(queries);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void StoragePathResolverStagesPluginsAndDetectsAzureFilesMount()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-smb-test-" + Guid.NewGuid().ToString("N"));
        var smbPlugins = Path.Combine(tempRoot, "wwwroot", "plugins");
        Directory.CreateDirectory(smbPlugins);
        try
        {
            File.WriteAllText(Path.Combine(smbPlugins, "drasi-plugins.lock"), "{}");
            File.WriteAllText(Path.Combine(smbPlugins, "plugins.lock"), "{}");
            File.WriteAllBytes(Path.Combine(smbPlugins, "libdrasi_source_mock.so"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(smbPlugins, "README.txt"), "ignored");

            var resolver = new DrasiStoragePathResolver(rootOverride: Path.Combine(tempRoot, "local-temp"));
            var stagedDir = resolver.StagePluginsToLocalTemp(smbPlugins, "eng1");

            Assert.True(File.Exists(Path.Combine(stagedDir, "drasi-plugins.lock")));
            Assert.True(File.Exists(Path.Combine(stagedDir, "plugins.lock")));
            Assert.True(File.Exists(Path.Combine(stagedDir, "libdrasi_source_mock.so")));
            Assert.False(File.Exists(Path.Combine(stagedDir, "README.txt")));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EmbeddedBackendInfersPluginReferencesAndPlatformFilenamesFromConfig()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-plugin-ref-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var resolver = new DrasiStoragePathResolver(rootOverride: tempRoot);
            var opts = new DrasiConnectionOptions
            {
                Mode = DrasiBackendMode.Embedded,
                EngineId = "plugin-ref-test",
                EnableLeaderElection = false,
            };
            await using var backend = new EmbeddedDrasiBackend(
                opts,
                resolver,
                new DrasiLeaderCoordinator(lockManager: null));

            var config = System.Text.Json.Nodes.JsonNode.Parse("""
                {
                  "id": "plugin-ref-test",
                  "plugins": ["secret-store/env"],
                  "sources": [
                    { "kind": "csharp", "id": "inproc" },
                    { "kind": "postgres", "id": "src-a", "bootstrap": { "kind": "postgres" } },
                    { "kind": "mysql", "id": "src-b", "bootstrap": { "kind": "mysql" } }
                  ],
                  "reactions": [
                    { "kind": "log", "id": "rx-a", "queryIds": ["q1"] }
                  ]
                }
                """)!.AsObject();

            var paths = resolver.ResolveStorePaths("plugin-ref-test");
            var refs = backend.CollectRequiredPluginReferences(config, paths);

            Assert.Contains("secret-store/env", refs);
            Assert.Contains("source/postgres", refs);
            Assert.Contains("bootstrap/postgres", refs);
            Assert.Contains("source/mysql", refs);
            Assert.Contains("bootstrap/mysql", refs);
            Assert.Contains("reaction/log", refs);
            Assert.DoesNotContain("source/csharp", refs);

            Assert.True(EmbeddedDrasiBackend.TryInferExpectedPluginFilename(
                "ghcr.io/drasi-project/source/postgres:0.2.9-linux-amd64@sha256:abcd",
                out var inferredName));
            Assert.Contains("drasi_source_postgres", inferredName, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ExtensionBundlePatcherRegistersVerifiesAndUnregistersCleanly()
    {
        var tempBundleRoot = Path.Combine(Path.GetTempPath(), "drasi-bundle-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempBundleRoot);
        try
        {
            var bundleVerDir = ExtensionBundlePatcher.CreateSyntheticBundleSkeleton(tempBundleRoot, "1.194.31");
            var connectorBuildDir = AppContext.BaseDirectory;

            var code = CliRunner.Run([
                "register-bundle",
                "--bundle-root", tempBundleRoot,
                "--connector-dir", connectorBuildDir,
                "--verify"
            ]);
            Assert.Equal(0, code);

            var verify = ExtensionBundlePatcher.Verify(bundleVerDir);
            Assert.True(verify.IsValid, string.Join("; ", verify.Issues));
            Assert.True(File.Exists(Path.Combine(bundleVerDir, "bin", "extensions.json.drasi.bak")));

            var unregCode = CliRunner.Run([
                "unregister-bundle",
                "--bundle-dir", bundleVerDir
            ]);
            Assert.Equal(0, unregCode);

            var afterUnreg = ExtensionBundlePatcher.Verify(bundleVerDir);
            Assert.False(afterUnreg.IsValid);
        }
        finally
        {
            Directory.Delete(tempBundleRoot, recursive: true);
        }
    }

    [Fact]
    public void ExtensionBundlePatcherRejectsZipSlipPackageEntries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-zipslip-test-" + Guid.NewGuid().ToString("N"));
        var nupkgDir = Path.Combine(tempRoot, "pkgs");
        Directory.CreateDirectory(nupkgDir);
        try
        {
            var bundleVerDir = ExtensionBundlePatcher.CreateSyntheticBundleSkeleton(tempRoot, "1.194.31");
            var evilPkg = Path.Combine(nupkgDir, "evil.1.0.0.nupkg");
            using (var zip = ZipFile.Open(evilPkg, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("runtimes/../../victim.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("pwned");
            }

            var ex = Assert.Throws<InvalidOperationException>(() =>
                ExtensionBundlePatcher.Register(bundleVerDir, nupkgDirectory: nupkgDir));
            Assert.Contains("outside the staging directory", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "victim.txt")));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task StalledLeaseRenewalSignalsLeaseLostBeforeLeaseExpires()
    {
        var lockMgr = new InMemoryDistributedLockManager { StallRenewals = true };
        var leaseDuration = TimeSpan.FromMilliseconds(400);
        var coordinator = new DrasiLeaderCoordinator(
            lockMgr,
            leaseDuration: leaseDuration,
            renewInterval: TimeSpan.FromMilliseconds(80),
            retryInterval: TimeSpan.FromMilliseconds(50));

        await using var lease = await coordinator.AcquireAsync("stalled-eng", enableLeaderElection: true, CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lostTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = lease.LeaseLostToken.Register(() => lostTcs.TrySetResult());

        await lostTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();

        Assert.True(lease.LeaseLostToken.IsCancellationRequested);
        Assert.True(sw.Elapsed < leaseDuration + TimeSpan.FromMilliseconds(150),
            $"Expected lease-lost signal around safety deadline before expiry ({leaseDuration.TotalMilliseconds}ms), elapsed={sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task FollowerActionFailsFastWith503InsteadOfBlockingOnLeadership()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-follower-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var lockMgr = new InMemoryDistributedLockManager();
            var resolver = new DrasiStoragePathResolver(rootOverride: tempRoot);

            var leaderFactory = new DrasiBackendFactory(
                resolver,
                new DrasiLeaderCoordinator(lockMgr, leaseDuration: TimeSpan.FromSeconds(10), renewInterval: TimeSpan.FromSeconds(3)));
            var followerFactory = new DrasiBackendFactory(
                resolver,
                new DrasiLeaderCoordinator(lockMgr, leaseDuration: TimeSpan.FromSeconds(10), renewInterval: TimeSpan.FromSeconds(3)));

            await using (leaderFactory)
            await using (followerFactory)
            {
                var leaderOpts = new DrasiConnectionOptions
                {
                    EngineId = "follower-failfast",
                    EnablePersistentStorage = false,
                    EnableLeaderElection = true,
                };
                await using var leaderLease = await leaderFactory.AcquireAsync(leaderOpts);

                var followerProvider = new DrasiServiceOperationsProvider(followerFactory, resolver);
                var connParams = new InsensitiveDictionary<JToken>
                {
                    ["engineId"] = "follower-failfast",
                    ["enablePersistentStorage"] = false,
                    ["enableLeaderElection"] = true,
                };

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var ex = await Assert.ThrowsAsync<ServiceOperationsProviderException>(() =>
                    followerProvider.InvokeOperation(
                        DrasiBrandConstants.Operations.GetQueryResults,
                        connParams,
                        TempTestScope.CreateRequest(new InsensitiveDictionary<JToken> { ["queryId"] = "q1" })));
                sw.Stop();

                Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.HttpStatus);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Follower should fail fast, elapsed={sw.ElapsedMilliseconds}ms");
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EmbeddedBackendNormalizesSnakeCaseStoreSectionsWithoutDuplicateKeyFailure()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-snakecase-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var resolver = new DrasiStoragePathResolver(rootOverride: tempRoot);
            var opts = new DrasiConnectionOptions
            {
                EngineId = "snake-stores",
                EnablePersistentStorage = true,
                EnableLeaderElection = false,
                LocalStorageDirectory = tempRoot,
                ConfigJson = """
                {
                  "id": "snake-stores",
                  "state_store": { "kind": "redb", "path": "relative/state.redb" },
                  "index_store": { "kind": "rocksdb", "path": "relative/index" },
                  "wal_provider": { "kind": "redb", "path": "relative/wal" },
                  "sources": [{ "id": "s1" }],
                  "queries": [{ "id": "q1", "query": "MATCH (n:Item) RETURN n.id AS id", "sources": ["s1"] }]
                }
                """,
            };

            await using var backend = new EmbeddedDrasiBackend(
                opts,
                resolver,
                new DrasiLeaderCoordinator(lockManager: null));
            await backend.EnsureStartedAsync();

            var queries = await backend.ListQueriesAsync();
            Assert.Contains(queries, q => q.Id == "q1");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task TriggerListenerResubscribesAutomaticallyAfterBackendFaultAndLeaseRecovery()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-resub-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var lockMgr = new InMemoryDistributedLockManager();
            var resolver = new DrasiStoragePathResolver(rootOverride: tempRoot);
            var coord = new DrasiLeaderCoordinator(
                lockMgr,
                leaseDuration: TimeSpan.FromSeconds(5),
                renewInterval: TimeSpan.FromMilliseconds(80),
                retryInterval: TimeSpan.FromMilliseconds(50));

            await using var factory = new DrasiBackendFactory(resolver, coord);
            var opts = new DrasiConnectionOptions
            {
                EngineId = "resub-engine",
                EnablePersistentStorage = false,
                EnableLeaderElection = true,
            };

            var received = new System.Collections.Concurrent.ConcurrentQueue<DrasiTriggerBatch>();
            var executor = new RecordingExecutor(received);
            var listener = new DrasiTriggerListener(
                executor,
                new DrasiTriggerConfiguration
                {
                    ConnectionOptions = opts,
                    OperationId = "onInlineQueryChanged",
                    WorkflowName = "resub-wf",
                    QueryId = "resub-q",
                    Query = "MATCH (n:Event) RETURN n.id AS id",
                    Sources = ["events"],
                    IncludeInitialSnapshot = false,
                },
                factory,
                NullLogger.Instance);

            await listener.StartAsync(CancellationToken.None);
            try
            {
                // Revoke lease -> backend faults and shuts down, then allow reacquisition
                lockMgr.BlockAcquisitions = true;
                lockMgr.RevokeCurrentLease();
                await Task.Delay(250);
                lockMgr.BlockAcquisitions = false;

                // Wait for listener recovery loop to acquire a new backend, recreate the inline query, and resubscribe
                var recoveredDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                var eventNum = 0;
                DrasiTriggerBatch? delivered = null;
                while (DateTime.UtcNow < recoveredDeadline && !received.TryDequeue(out delivered))
                {
                    var existing = await factory.TryAcquireExistingAsync(opts);
                    if (existing is not null)
                    {
                        await using (existing)
                        {
                            var qs = await existing.Backend.ListQueriesAsync();
                            if (qs.Any(q => q.Id == "resub-q"))
                            {
                                var id = $"e-after-failover-{++eventNum}";
                                await existing.Backend.PushGraphChangeAsync("events", new SourceChange
                                {
                                    Op = ChangeOp.Insert,
                                    Id = id,
                                    Labels = ["Event"],
                                    Properties = new JsonObject { ["id"] = id },
                                });
                            }
                        }
                    }

                    await Task.Delay(150);
                }

                Assert.NotNull(delivered);
                Assert.Contains(delivered!.Items, item => item["after"]?["id"]?.ToString()?.StartsWith("e-after-failover-") == true);
            }
            finally
            {
                await listener.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class RecordingExecutor(System.Collections.Concurrent.ConcurrentQueue<DrasiTriggerBatch> queue)
        : ITriggeredFunctionExecutor
    {
        public Task<FunctionResult> TryExecuteAsync(TriggeredFunctionData input, CancellationToken cancellationToken)
        {
            if (input.TriggerValue is DrasiTriggerBatch batch)
            {
                queue.Enqueue(batch);
            }

            return Task.FromResult(new FunctionResult(succeeded: true));
        }
    }

    private sealed class InMemoryDistributedLockManager : IDistributedLockManager
    {
        private readonly object _sync = new();
        private LeaseHandle? _active;

        public volatile bool BlockAcquisitions;
        public volatile bool StallRenewals;

        public void RevokeCurrentLease()
        {
            lock (_sync)
            {
                _active = null;
            }
        }

        public Task<IDistributedLock?> TryLockAsync(
            string? account,
            string lockId,
            string lockOwnerId,
            string? proposedLeaseId,
            TimeSpan lockPeriod,
            CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (_active is not null || BlockAcquisitions)
                {
                    return Task.FromResult<IDistributedLock?>(null);
                }

                _active = new LeaseHandle(lockId, Guid.NewGuid().ToString("N"));
                return Task.FromResult<IDistributedLock?>(_active);
            }
        }

        public async Task<bool> RenewAsync(IDistributedLock lockHandle, CancellationToken cancellationToken)
        {
            if (StallRenewals)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            lock (_sync)
            {
                var ok = ReferenceEquals(_active, lockHandle);
                return ok;
            }
        }

        public Task<string?> GetLockOwnerAsync(string? account, string lockId, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                return Task.FromResult(_active?.LockId);
            }
        }

        public Task ReleaseLockAsync(IDistributedLock lockHandle, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_active, lockHandle))
                {
                    _active = null;
                }

                return Task.CompletedTask;
            }
        }

        private sealed record LeaseHandle(string LockId, string LeaseId) : IDistributedLock;
    }
#pragma warning restore CS0618
}
