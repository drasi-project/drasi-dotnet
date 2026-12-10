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

using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;

/// <summary>
/// Host-lifetime singleton pool sharing one <see cref="IDrasiBackend"/> instance
/// per distinct connection configuration across triggers and stateless/stateful
/// action invocations. Backends stay alive until the host disposes the factory
/// (or if an embedded backend loses its leader lease).
/// </summary>
public sealed class DrasiBackendFactory : IDrasiBackendFactory
{
    private readonly DrasiStoragePathResolver _pathResolver;
    private readonly DrasiLeaderCoordinator _leaderCoordinator;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, SharedEntry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public DrasiBackendFactory(
        DrasiStoragePathResolver? pathResolver = null,
        DrasiLeaderCoordinator? leaderCoordinator = null,
        ILoggerFactory? loggerFactory = null)
    {
        _pathResolver = pathResolver ?? new DrasiStoragePathResolver();
        _leaderCoordinator = leaderCoordinator ?? new DrasiLeaderCoordinator();
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    public async Task<IDrasiBackendLease> AcquireAsync(
        DrasiConnectionOptions options,
        string? workflowAppLocation = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var key = options.ComputeCacheKey();
        SharedEntry entry;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out var existing) && !existing.Backend.FaultedToken.IsCancellationRequested)
            {
                entry = existing;
            }
            else
            {
                if (existing is not null)
                {
                    _entries.Remove(key);
                    await existing.Backend.DisposeAsync().ConfigureAwait(false);
                }

                IDrasiBackend backend = options.Mode == DrasiBackendMode.Remote
                    ? new RemoteDrasiBackend(options)
                    : new EmbeddedDrasiBackend(options, _pathResolver, _leaderCoordinator, _loggerFactory);

                entry = new SharedEntry(key, backend);
                _entries[key] = entry;
            }
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await entry.Backend.EnsureStartedAsync(workflowAppLocation, cancellationToken).ConfigureAwait(false);
            return new Lease(entry);
        }
        catch
        {
            await EvictFaultedEntryAsync(entry).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IDrasiBackendLease?> TryAcquireExistingAsync(
        DrasiConnectionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var key = options.ComputeCacheKey();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out var existing) && !existing.Backend.FaultedToken.IsCancellationRequested)
            {
                return new Lease(existing);
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EvictFaultedEntryAsync(SharedEntry entry)
    {
        var disposeBackend = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(entry.Key);
                disposeBackend = true;
            }
        }
        finally
        {
            _gate.Release();
        }

        if (disposeBackend)
        {
            await entry.Backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<SharedEntry> toDispose;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            toDispose = [.. _entries.Values];
            _entries.Clear();
        }
        finally
        {
            _gate.Release();
        }

        foreach (var entry in toDispose)
        {
            await entry.Backend.DisposeAsync().ConfigureAwait(false);
        }

        _gate.Dispose();
    }

    private sealed class SharedEntry(string key, IDrasiBackend backend)
    {
        public string Key { get; } = key;

        public IDrasiBackend Backend { get; } = backend;
    }

    private sealed class Lease(SharedEntry entry) : IDrasiBackendLease
    {
        public IDrasiBackend Backend => entry.Backend;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
