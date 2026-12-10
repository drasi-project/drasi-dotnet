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
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;

namespace Drasi.Azure.LogicApps.Tests;

internal sealed class TempTestScope : IAsyncDisposable
{
    public string RootDirectory { get; } =
        Path.Combine(Path.GetTempPath(), "drasi-logicapps-test-" + Guid.NewGuid().ToString("N"));

    public DrasiStoragePathResolver PathResolver { get; }

    public DrasiBackendFactory BackendFactory { get; }

    public TempTestScope()
    {
        Directory.CreateDirectory(RootDirectory);
        PathResolver = new DrasiStoragePathResolver(
            rootOverride: Path.Combine(RootDirectory, "local-ssd"),
            appRootOverride: Path.Combine(RootDirectory, "app"));
        Directory.CreateDirectory(Path.Combine(RootDirectory, "app"));
        BackendFactory = new DrasiBackendFactory(PathResolver, new DrasiLeaderCoordinator());
    }

    public DrasiConnectionOptions CreateEmbeddedOptions(
        string? engineId = null,
        string? configJson = null,
        bool enablePersistentStorage = true) => new()
    {
        Mode = DrasiBackendMode.Embedded,
        EngineId = engineId ?? "la-test-" + Guid.NewGuid().ToString("N")[..8],
        ConfigJson = configJson,
        EnablePersistentStorage = enablePersistentStorage,
        LocalStorageDirectory = Path.Combine(RootDirectory, "local-ssd"),
        EnableLeaderElection = false,
    };

    public static ServiceOperationRequest CreateRequest(
        Microsoft.WindowsAzure.ResourceStack.Common.Collections.InsensitiveDictionary<Newtonsoft.Json.Linq.JToken> parameters,
        string? appLocation = null)
    {
        return new StubServiceOperationRequest(parameters, appLocation);
    }

    private sealed class StubServiceOperationRequest : ServiceOperationRequest
    {
        public StubServiceOperationRequest(
            Microsoft.WindowsAzure.ResourceStack.Common.Collections.InsensitiveDictionary<Newtonsoft.Json.Linq.JToken> parameters,
            string? appLocation)
        {
            Parameters = parameters;
            WorkflowAppLocation = appLocation;
            CancellationToken = CancellationToken.None;
        }

        public override Task<ServiceProviderAuthenticationToken> GetAuthenticationToken(string audience)
            => throw new NotSupportedException();
    }

    public async ValueTask DisposeAsync()
    {
        await BackendFactory.DisposeAsync();
        try
        {
            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
        }
        catch
        {
        }
    }
}
