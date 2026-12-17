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

using Microsoft.Azure.WebJobs.Description;
using Microsoft.Azure.WebJobs.Host.Config;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Startup;

[Extension("DrasiServiceProvider", configurationSection: "DrasiServiceProvider")]
public sealed class DrasiExtensionConfigProvider : IExtensionConfigProvider
{
    private readonly DrasiServiceOperationsProvider _operationsProvider;
    private readonly DrasiTriggerBindingProvider _triggerBindingProvider;

    public DrasiExtensionConfigProvider(
        IServiceProvider serviceProvider,
        DrasiServiceOperationsProvider operationsProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(operationsProvider);
        _operationsProvider = operationsProvider;
        _triggerBindingProvider = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<DrasiTriggerBindingProvider>(serviceProvider);

        var serviceOperationsProvider = serviceProvider.GetService(typeof(ServiceOperationsProvider)) as ServiceOperationsProvider;
        serviceOperationsProvider?.RegisterService(
            serviceName: DrasiBrandConstants.ServiceName,
            serviceOperationsProviderId: DrasiBrandConstants.ServiceId,
            serviceOperationsProviderInstance: _operationsProvider);
    }

    public static JObject[] ConvertBatchToJObjectArray(DrasiTriggerBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return batch.ToJObjectArray();
    }

    public static JObject ConvertBatchToJObject(DrasiTriggerBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return batch.ToEnvelopeJObject();
    }

    public static JToken ConvertBatchToJToken(DrasiTriggerBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return batch.ToEnvelopeJObject();
    }

    public void Initialize(ExtensionConfigContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.AddConverter<DrasiTriggerBatch, JObject[]>(ConvertBatchToJObjectArray);
        context.AddConverter<DrasiTriggerBatch, JObject>(ConvertBatchToJObject);
        context.AddConverter<DrasiTriggerBatch, JToken>(ConvertBatchToJToken);

        context.AddBindingRule<DrasiTriggerAttribute>()
            .BindToTrigger(_triggerBindingProvider);
    }
}
