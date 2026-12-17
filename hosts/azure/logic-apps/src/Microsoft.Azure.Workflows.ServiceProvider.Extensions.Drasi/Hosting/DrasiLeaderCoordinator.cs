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
        CancellationToken cancellationToken,
        bool waitForLeadership = true)
    {
        if (!enableLeaderElection || _lockManager is null)
        {
            return new DrasiLeaderLease(null, null, _logger, _leaseDuration, _renewInterval);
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
                var attemptStart = DateTimeOffset.UtcNow;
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
                    return new DrasiLeaderLease(
                        _lockManager,
                        handle,
                        _logger,
                        _leaseDuration,
                        _renewInterval,
                        attemptStart);
                }

                if (!waitForLeadership)
                {
                    string? currentOwner = null;
                    try
                    {
                        currentOwner = await _lockManager
                            .GetLockOwnerAsync(null, lockId, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    throw new DrasiNotLeaderException(engineId, currentOwner);
                }
            }
            catch (DrasiNotLeaderException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!waitForLeadership)
                {
                    throw new DrasiNotLeaderException(engineId, currentLeaderId: null, ex);
                }

                _logger.LogWarning(ex, "Transient error acquiring Drasi leader lease '{LockId}'; retrying.", lockId);
            }

            await Task.Delay(_retryInterval, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new OperationCanceledException(cancellationToken);
    }
}

public sealed class DrasiNotLeaderException : InvalidOperationException
{
    public DrasiNotLeaderException(string engineId, string? currentLeaderId = null, Exception? innerException = null)
        : base(
            $"Embedded Drasi engine '{engineId}' is currently owned by another leader worker" +
            (string.IsNullOrWhiteSpace(currentLeaderId) ? string.Empty : $" ('{currentLeaderId}')") +
            ". Retry so the request routes to the leader, or use remote drasi-server mode for multi-worker action scale-out.",
            innerException)
    {
        EngineId = engineId;
        CurrentLeaderId = currentLeaderId;
    }

    public string EngineId { get; }

    public string? CurrentLeaderId { get; }
}

public sealed class DrasiLeaderLease : IAsyncDisposable
{
    private readonly IDistributedLockManager? _lockManager;
    private readonly IDistributedLock? _handle;
    private readonly ILogger _logger;
    private readonly TimeSpan _leaseDuration;
    private readonly CancellationTokenSource _leaseLostCts = new();
    private readonly Task? _renewalLoop;
    private int _disposed;

    internal DrasiLeaderLease(
        IDistributedLockManager? lockManager,
        IDistributedLock? handle,
        ILogger logger,
        TimeSpan leaseDuration,
        TimeSpan renewInterval,
        DateTimeOffset? acquiredAtUtc = null)
    {
        _lockManager = lockManager;
        _handle = handle;
        _logger = logger;
        _leaseDuration = leaseDuration;

        if (_lockManager is not null && _handle is not null)
        {
            var initialExpiry = (acquiredAtUtc ?? DateTimeOffset.UtcNow) + leaseDuration;
            _renewalLoop = Task.Run(() => RenewLoopAsync(renewInterval, initialExpiry));
        }
    }

    /// <summary>Signaled immediately if background blob-lease renewal fails or approaches expiry.</summary>
    public CancellationToken LeaseLostToken => _leaseLostCts.Token;

    public bool IsDistributedLease => _handle is not null;

    private async Task RenewLoopAsync(TimeSpan renewInterval, DateTimeOffset leaseExpiresAtUtc)
    {
        var safetyMargin = TimeSpan.FromMilliseconds(
            Math.Clamp(_leaseDuration.TotalMilliseconds / 4.0, 25.0, 2000.0));

        try
        {
            while (!_leaseLostCts.IsCancellationRequested)
            {
                var deadline = leaseExpiresAtUtc - safetyMargin;
                var untilDeadline = deadline - DateTimeOffset.UtcNow;
                if (untilDeadline <= TimeSpan.Zero)
                {
                    _logger.LogWarning(
                        "Drasi leader lease '{LockId}' reached expiry deadline before renewal; signaling engine shutdown.",
                        _handle!.LockId);
                    await _leaseLostCts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                var delay = renewInterval < untilDeadline ? renewInterval : untilDeadline;
                await Task.Delay(delay, _leaseLostCts.Token).ConfigureAwait(false);

                var attemptStart = DateTimeOffset.UtcNow;
                var remaining = (leaseExpiresAtUtc - safetyMargin) - attemptStart;
                if (remaining <= TimeSpan.Zero)
                {
                    _logger.LogWarning(
                        "Drasi leader lease '{LockId}' expired before renewal could start; signaling engine shutdown.",
                        _handle!.LockId);
                    await _leaseLostCts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                using var attemptTimeoutCts = new CancellationTokenSource(remaining);
                using var linkedRenewCts = CancellationTokenSource.CreateLinkedTokenSource(
                    _leaseLostCts.Token,
                    attemptTimeoutCts.Token);

                var renewTask = _lockManager!.RenewAsync(_handle!, linkedRenewCts.Token);
                var timeoutTask = Task.Delay(remaining, _leaseLostCts.Token);
                var completed = await Task.WhenAny(renewTask, timeoutTask).ConfigureAwait(false);

                if (completed != renewTask)
                {
                    _logger.LogWarning(
                        "Drasi leader lease '{LockId}' renewal stalled past safety deadline ({RemainingMs}ms); signaling engine shutdown before expiry.",
                        _handle!.LockId,
                        (int)remaining.TotalMilliseconds);
                    await _leaseLostCts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                var renewed = await renewTask.ConfigureAwait(false);
                if (!renewed)
                {
                    _logger.LogWarning("Lost Drasi leader lease '{LockId}'; signaling engine shutdown.", _handle!.LockId);
                    await _leaseLostCts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                leaseExpiresAtUtc = attemptStart + _leaseDuration;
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
