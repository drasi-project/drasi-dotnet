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

using System.Reflection;
using Drasi;
using Microsoft.Azure.WebJobs;
using Microsoft.Azure.WebJobs.Host;
using Microsoft.Azure.WebJobs.Host.Bindings;
using Microsoft.Azure.WebJobs.Host.Listeners;
using Microsoft.Azure.WebJobs.Host.Protocols;
using Microsoft.Azure.WebJobs.Host.Triggers;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;

internal sealed class DrasiTriggerBindingProvider : ITriggerBindingProvider
{
    private readonly IConfiguration _configuration;
    private readonly INameResolver _nameResolver;
    private readonly IDrasiBackendFactory _backendFactory;
    private readonly ILoggerFactory _loggerFactory;

    public DrasiTriggerBindingProvider(
        IConfiguration configuration,
        INameResolver nameResolver,
        IDrasiBackendFactory backendFactory,
        ILoggerFactory loggerFactory)
    {
        _configuration = configuration;
        _nameResolver = nameResolver;
        _backendFactory = backendFactory;
        _loggerFactory = loggerFactory;
    }
    public Task<ITriggerBinding?> TryCreateAsync(TriggerBindingProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var parameter = context.Parameter;
        var attribute = parameter.GetCustomAttribute<DrasiTriggerAttribute>(inherit: false);
        if (attribute is null)
        {
            return Task.FromResult<ITriggerBinding?>(null);
        }

        var supported =
            parameter.ParameterType == typeof(DrasiTriggerBatch)
            || parameter.ParameterType == typeof(JObject[])
            || parameter.ParameterType == typeof(JArray)
            || parameter.ParameterType == typeof(JObject)
            || parameter.ParameterType == typeof(JToken)
            || parameter.ParameterType == typeof(string);

        if (!supported)
        {
            throw new InvalidOperationException(
                $"Unsupported parameter type '{parameter.ParameterType}' for [DrasiTrigger]. " +
                "Supported types: JObject[], JArray, JObject, JToken, DrasiTriggerBatch, string.");
        }

        var config = ResolveTriggerConfiguration(attribute, parameter.Member.DeclaringType?.Name);
        ITriggerBinding binding = new DrasiTriggerBinding(
            parameter,
            config,
            _backendFactory,
            _loggerFactory.CreateLogger<DrasiTriggerListener>());
        return Task.FromResult<ITriggerBinding?>(binding);
    }

    private DrasiTriggerConfiguration ResolveTriggerConfiguration(
        DrasiTriggerAttribute attribute,
        string? defaultWorkflowName)
    {
        DrasiConnectionOptions connectionOptions;
        if (!string.IsNullOrWhiteSpace(attribute.ConnectionConfig))
        {
            connectionOptions = DrasiConnectionOptions.FromConnectionString(attribute.ConnectionConfig!);
        }
        else
        {
            var rawConnection = ResolveText(attribute.Connection);
            if (!string.IsNullOrWhiteSpace(rawConnection))
            {
                var fromConfig = _configuration[rawConnection!]
                    ?? _configuration.GetConnectionString(rawConnection!);
                connectionOptions = DrasiConnectionOptions.FromConnectionString(fromConfig ?? rawConnection!);
            }
            else
            {
                connectionOptions = new DrasiConnectionOptions();
            }
        }

        var langText = ResolveText(attribute.Language);
        var language = string.Equals(langText, "gql", StringComparison.OrdinalIgnoreCase)
            ? QueryLanguage.Gql
            : QueryLanguage.Cypher;

        return new DrasiTriggerConfiguration
        {
            ConnectionOptions = connectionOptions,
            OperationId = ResolveText(attribute.OperationId),
            WorkflowName = ResolveText(attribute.WorkflowName) ?? defaultWorkflowName,
            QueryId = ResolveText(attribute.QueryId),
            Language = language,
            Query = ResolveText(attribute.Query),
            Sources = DrasiTriggerConfiguration.ParseStringList(ResolveText(attribute.Sources)),
            AllowedDiffTypes = DrasiTriggerConfiguration.ParseDiffTypes(ResolveText(attribute.ChangeTypes)),
            IncludeInitialSnapshot = attribute.IncludeInitialSnapshot,
            EnableBootstrap = attribute.EnableBootstrap,
            RemoveQueryOnStop = attribute.RemoveQueryOnStop,
            MaxDeliveryRetries = attribute.MaxDeliveryRetries,
        };
    }

    private string? ResolveText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return _nameResolver is not null ? _nameResolver.ResolveWholeString(value) : value;
    }
}

internal sealed class DrasiTriggerBinding : ITriggerBinding
{
    private readonly ParameterInfo _parameter;
    private readonly DrasiTriggerConfiguration _config;
    private readonly IDrasiBackendFactory _backendFactory;
    private readonly ILogger _logger;
    private readonly Dictionary<string, Type> _bindingDataContract = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QueryId"] = typeof(string),
        ["Sequence"] = typeof(ulong),
        ["Timestamp"] = typeof(DateTimeOffset),
        ["ItemCount"] = typeof(int),
    };

    public DrasiTriggerBinding(
        ParameterInfo parameter,
        DrasiTriggerConfiguration config,
        IDrasiBackendFactory backendFactory,
        ILogger logger)
    {
        _parameter = parameter;
        _config = config;
        _backendFactory = backendFactory;
        _logger = logger;
    }

    public Type TriggerValueType => typeof(DrasiTriggerBatch);

    public IReadOnlyDictionary<string, Type> BindingDataContract => _bindingDataContract;

    public Task<ITriggerData> BindAsync(object value, ValueBindingContext context)
    {
        var batch = value switch
        {
            DrasiTriggerBatch b => b,
            JObject[] arr => new DrasiTriggerBatch
            {
                QueryId = _config.QueryId ?? "unknown",
                Sequence = 0,
                Timestamp = DateTimeOffset.UtcNow,
                Items = arr,
            },
            _ => throw new ArgumentException($"Unexpected trigger value type '{value?.GetType()}'.", nameof(value)),
        };

        object converted = _parameter.ParameterType switch
        {
            var t when t == typeof(DrasiTriggerBatch) => batch,
            var t when t == typeof(JObject[]) => batch.ToJObjectArray(),
            var t when t == typeof(JArray) => new JArray(batch.Items),
            var t when t == typeof(JObject) => batch.ToEnvelopeJObject(),
            var t when t == typeof(JToken) => batch.ToEnvelopeJObject(),
            var t when t == typeof(string) => batch.ToEnvelopeJObject().ToString(),
            _ => batch.ToJObjectArray(),
        };

        var bindingData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["QueryId"] = batch.QueryId,
            ["Sequence"] = batch.Sequence,
            ["Timestamp"] = batch.Timestamp,
            ["ItemCount"] = batch.Items.Count,
        };

        IValueProvider valueProvider = new ConstantValueProvider(converted, _parameter.ParameterType);
        return Task.FromResult<ITriggerData>(new TriggerData(valueProvider, bindingData));
    }

    public Task<IListener> CreateListenerAsync(ListenerFactoryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var listenerConfig = _config with
        {
            WorkflowName = _config.WorkflowName ?? context.Descriptor.ShortName,
        };
        IListener listener = new DrasiTriggerListener(
            context.Executor,
            listenerConfig,
            _backendFactory,
            _logger);
        return Task.FromResult(listener);
    }

    public ParameterDescriptor ToParameterDescriptor() => new TriggerParameterDescriptor
    {
        Name = _parameter.Name,
        DisplayHints = new ParameterDisplayHints
        {
            Description = $"Drasi continuous query push trigger ({_config.QueryId ?? "inline"})",
        },
    };

    private sealed class ConstantValueProvider(object value, Type type) : IValueProvider
    {
        public Type Type => type;

        public Task<object> GetValueAsync() => Task.FromResult(value);

        public string ToInvokeString() => value?.ToString() ?? string.Empty;
    }
}
