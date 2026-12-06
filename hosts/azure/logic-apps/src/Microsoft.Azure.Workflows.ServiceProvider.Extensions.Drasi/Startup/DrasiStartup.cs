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

using Microsoft.Azure.WebJobs;
using Microsoft.Azure.WebJobs.Host;
using Microsoft.Azure.WebJobs.Hosting;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Startup;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

[assembly: WebJobsStartup(typeof(DrasiStartup))]

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi;

/// <summary>
/// WebJobs startup entry point for the Drasi built-in Logic Apps Standard connector.
/// </summary>
public sealed class DrasiStartup : IWebJobsStartup
{
    public void Configure(IWebJobsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        RegisterDrasiServices(builder.Services);
        builder.AddExtension<DrasiExtensionConfigProvider>();
    }

#pragma warning disable CS0618
    public static void RegisterDrasiServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<DrasiStoragePathResolver>();
        services.TryAddSingleton(sp => new DrasiLeaderCoordinator(
            sp.GetService<IDistributedLockManager>(),
            sp.GetService<ILogger<DrasiLeaderCoordinator>>()));
        services.TryAddSingleton<IDrasiBackendFactory, DrasiBackendFactory>();
        services.TryAddSingleton<DrasiServiceOperationsProvider>();
        services.TryAddSingleton<DrasiTriggerBindingProvider>();
    }
#pragma warning restore CS0618
}
