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

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;

/// <summary>
/// WebJobs push trigger binding attribute for Drasi continuous queries.
/// Matches <c>GetFunctionTriggerType() == "DrasiTrigger"</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
[Binding]
public sealed class DrasiTriggerAttribute : Attribute
{
    public const string TriggerTypeName = "DrasiTrigger";

    public DrasiTriggerAttribute()
    {
    }

    public DrasiTriggerAttribute(string queryId)
    {
        QueryId = queryId;
    }

    /// <summary>
    /// App-setting name resolved by Logic Apps' <c>ServiceProviderEngine</c> when
    /// <c>connectionString</c> uses <c>@appsetting('...')</c>.
    /// </summary>
    [AutoResolve]
    public string? Connection { get; set; }

    /// <summary>
    /// Direct serialized <c>DrasiConnectionOptions</c> populated by <c>GetFunctionTriggerDefinition</c>
    /// from <c>ResolvedConnectionParameters</c> (supports inline literals and <c>@appsetting</c> alike).
    /// </summary>
    public string? ConnectionConfig { get; set; }

    [AutoResolve]
    public string? OperationId { get; set; }

    [AutoResolve]
    public string? WorkflowName { get; set; }

    [AutoResolve]
    public string? QueryId { get; set; }

    [AutoResolve]
    public string? Language { get; set; }

    [AutoResolve]
    public string? Query { get; set; }

    /// <summary>JSON array or comma-separated list of source IDs for inline queries.</summary>
    [AutoResolve]
    public string? Sources { get; set; }

    /// <summary>JSON array or comma-separated list of diff types (<c>ADD,UPDATE,DELETE,AGGREGATION</c>).</summary>
    [AutoResolve]
    public string? ChangeTypes { get; set; }

    public bool IncludeInitialSnapshot { get; set; }

    public bool EnableBootstrap { get; set; } = true;

    public bool RemoveQueryOnStop { get; set; }

    public int MaxDeliveryRetries { get; set; } = 2;
}
