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

using Drasi.Azure.LogicApps.Cli;
using Microsoft.Azure.WebJobs.Host;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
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

    private sealed class InMemoryDistributedLockManager : IDistributedLockManager
    {
        private readonly object _sync = new();
        private LeaseHandle? _active;

        public volatile bool BlockAcquisitions;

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

        public Task<bool> RenewAsync(IDistributedLock lockHandle, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                var ok = ReferenceEquals(_active, lockHandle);
                return Task.FromResult(ok);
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
