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

using Microsoft.Azure.WebJobs.Host;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;

/// <summary>
/// Coordinates single-leader ownership across Logic Apps Standard scale-out
/// workers (WS1-WS3) using WebJobs <see cref="IDistributedLockManager"/> blob
/// leases. When no <see cref="IDistributedLockManager"/> is registered or leader
/// election is disabled, runs directly as single-worker leader.
/// </summary>
#pragma warning disable CS0618 // IDistributedLockManager / IDistributedLock are marked [Obsolete("Ready for future")] in WebJobs.Host
public sealed class DrasiLeaderCoordinator
{
    private readonly IDistributedLockManager? _lockManager;
    private readonly ILogger<DrasiLeaderCoordinator> _logger;
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _renewInterval;
    private readonly TimeSpan _retryInterval;

    public DrasiLeaderCoordinator(
        IDistributedLockManager? lockManager = null,
        ILogger<DrasiLeaderCoordinator>? logger = null,
        TimeSpan? leaseDuration = null,
        TimeSpan? renewInterval = null,
        TimeSpan? retryInterval = null)
    {
        _lockManager = lockManager;
        _logger = logger ?? NullLogger<DrasiLeaderCoordinator>.Instance;
        _leaseDuration = leaseDuration ?? TimeSpan.FromSeconds(30);
        _renewInterval = renewInterval ?? TimeSpan.FromSeconds(10);
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(3);
    }

    public async Task<DrasiLeaderLease> AcquireAsync(
        string engineId,
        bool enableLeaderElection,
        CancellationToken cancellationToken)
    {
        if (!enableLeaderElection || _lockManager is null)
        {
            return new DrasiLeaderLease(null, null, _logger, _renewInterval);
        }

        var siteName = DrasiStoragePathResolver.SanitizeSegment(
            Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME")
            ?? Environment.GetEnvironmentVariable("CONTAINER_APP_NAME")
            ?? "local");
        var lockId = $"drasi-leader-{siteName}-{DrasiStoragePathResolver.SanitizeSegment(engineId)}";
        var ownerId = Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID")
            ?? $"{Environment.MachineName}-{Environment.ProcessId}";

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var handle = await _lockManager.TryLockAsync(
                    account: null,
                    lockId: lockId,
                    lockOwnerId: ownerId,
                    proposedLeaseId: null,
                    lockPeriod: _leaseDuration,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (handle is not null)
                {
                    _logger.LogInformation(
                        "Acquired Drasi leader lease '{LockId}' for owner '{OwnerId}'.",
                        lockId,
                        ownerId);
                    return new DrasiLeaderLease(_lockManager, handle, _logger, _renewInterval);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Transient error acquiring Drasi leader lease '{LockId}'; retrying.", lockId);
            }

            await Task.Delay(_retryInterval, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new OperationCanceledException(cancellationToken);
    }
}

public sealed class DrasiLeaderLease : IAsyncDisposable
{
    private readonly IDistributedLockManager? _lockManager;
    private readonly IDistributedLock? _handle;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _leaseLostCts = new();
    private readonly Task? _renewalLoop;
    private int _disposed;

    internal DrasiLeaderLease(
        IDistributedLockManager? lockManager,
        IDistributedLock? handle,
        ILogger logger,
        TimeSpan renewInterval)
    {
        _lockManager = lockManager;
        _handle = handle;
        _logger = logger;

        if (_lockManager is not null && _handle is not null)
        {
            _renewalLoop = Task.Run(() => RenewLoopAsync(renewInterval));
        }
    }

    /// <summary>Signaled immediately if background blob-lease renewal fails.</summary>
    public CancellationToken LeaseLostToken => _leaseLostCts.Token;

    public bool IsDistributedLease => _handle is not null;

    private async Task RenewLoopAsync(TimeSpan renewInterval)
    {
        try
        {
            while (!_leaseLostCts.IsCancellationRequested)
            {
                await Task.Delay(renewInterval, _leaseLostCts.Token).ConfigureAwait(false);
                var renewed = await _lockManager!
                    .RenewAsync(_handle!, _leaseLostCts.Token)
                    .ConfigureAwait(false);
                if (!renewed)
                {
                    _logger.LogWarning("Lost Drasi leader lease '{LockId}'; signaling engine shutdown.", _handle!.LockId);
                    await _leaseLostCts.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_leaseLostCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error renewing Drasi leader lease '{LockId}'; signaling engine shutdown.", _handle?.LockId);
            try
            {
                await _leaseLostCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore secondary cancellation exceptions.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _leaseLostCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation race.
        }

        if (_renewalLoop is not null)
        {
            try
            {
                await _renewalLoop.ConfigureAwait(false);
            }
            catch
            {
                // Renewal loop exceptions already logged.
            }
        }

        if (_lockManager is not null && _handle is not null)
        {
            try
            {
                await _lockManager.ReleaseLockAsync(_handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to release Drasi leader lease '{LockId}' during dispose.", _handle.LockId);
            }
        }

        _leaseLostCts.Dispose();
    }
}
#pragma warning restore CS0618
