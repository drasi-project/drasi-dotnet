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

using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions.Entities;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Microsoft.WindowsAzure.ResourceStack.Common.Swagger.Entities;
using Newtonsoft.Json.Linq;
using static Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider.DrasiBrandConstants;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;

internal static class DrasiOperationsManifest
{
    public static ServiceOperationApi CreateServiceApi() => new()
    {
        Id = ServiceId,
        Name = ServiceName,
        Type = DesignerApiType.ServiceProvider,
        Properties = new ServiceOperationApiProperties
        {
            DisplayName = DisplayName,
            Description = Description,
            Summary = Description,
            BrandColor = BrandColor,
            IconUri = IconUri,
            Capabilities = [ApiCapability.Triggers, ApiCapability.Actions],
            ConnectionParameterSets = new ConnectionParameterSets
            {
                UIDefinition = new UIDefinition
                {
                    DisplayName = "Execution mode",
                    Description = "Choose how Logic Apps connects to Drasi.",
                },
                Values =
                [
                    CreateEmbeddedConnectionParameterSet(),
                    CreateRemoteConnectionParameterSet(),
                ],
            },
        },
    };

    public static IReadOnlyList<ServiceOperation> CreateOperations(bool expandManifest)
    {
        var api = CreateServiceApi();
        var operations = new List<ServiceOperation>
        {
            BuildOnQueryResultChangedTrigger(api, expandManifest),
            BuildOnInlineQueryChangedTrigger(api, expandManifest),
            BuildGetQueryResultsAction(api, expandManifest),
            BuildWaitForQueryMatchAction(api, expandManifest),
            BuildPushGraphChangeAction(api, expandManifest),
            BuildEnsureQueryAction(api, expandManifest),
            BuildRemoveQueryAction(api, expandManifest),
            BuildInternalDynamicOperation(
                api,
                Operations.ListQueriesDynamic,
                "List registered queries",
                expandManifest),
            BuildInternalDynamicOperation(
                api,
                Operations.ListSourcesDynamic,
                "List registered sources",
                expandManifest),
            BuildInternalDynamicOperation(
                api,
                Operations.GetTriggerDynamicSchema,
                "Resolve query diff schema",
                expandManifest),
            BuildInternalDynamicOperation(
                api,
                Operations.GetResultsDynamicSchema,
                "Resolve query result row schema",
                expandManifest),
        };
        return operations;
    }

    private static ConnectionParameterSet CreateEmbeddedConnectionParameterSet()
    {
        var set = new ConnectionParameterSet
        {
            Name = "embedded",
            UIDefinition = new UIDefinition
            {
                DisplayName = "Embedded in-process engine",
                Description = "Runs Drasi in-process inside the Logic Apps worker with local state/index storage.",
            },
        };
        set.Parameters["engineId"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.StringType,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "Engine ID",
                Description = "Logical identifier for the embedded Drasi engine.",
                Constraints = new Constraints
                {
                    Required = "false",
                    Default = "logicapps-drasi",
                },
            },
        };
        set.Parameters["configPath"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.StringType,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "Configuration file path",
                Description = "Optional relative or absolute path to drasi.yaml or drasi.json (auto-discovers drasi.yaml, drasi.yml, or drasi.json if omitted).",
                Constraints = new Constraints
                {
                    Required = "false",
                },
            },
        };
        set.Parameters["pluginsDirectory"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.StringType,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "Plugins directory",
                Description = "Optional directory of Drasi native plugins (staged to local temp SSD before loading).",
                Constraints = new Constraints
                {
                    Required = "false",
                },
            },
        };
        set.Parameters["enablePersistentStorage"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.BooleanType,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "Enable durable state & index storage",
                Description = "Stores RocksDB indexes and redb durable checkpoints on worker-local temp SSD.",
                Constraints = new Constraints
                {
                    Required = "false",
                    Default = "true",
                },
            },
        };
        set.Parameters["recoveryPolicy"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.StringType,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "Durable recovery policy",
                Description = "Checkpoint gap recovery policy for durable triggers.",
                Constraints = new Constraints
                {
                    Required = "false",
                    Default = "Strict",
                    AllowedValues =
                    [
                        new ConstraintAllowedValue { Text = "Strict", Value = "Strict" },
                        new ConstraintAllowedValue { Text = "SkipGap", Value = "SkipGap" },
                    ],
                },
            },
        };
        set.Parameters["enableLeaderElection"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.BooleanType,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "Single-leader lease across scale-out workers",
                Description = "Coordinates a blob lease so only one worker runs the embedded engine when scaled out.",
                Constraints = new Constraints
                {
                    Required = "false",
                    Default = "true",
                },
            },
        };
        return set;
    }

    private static ConnectionParameterSet CreateRemoteConnectionParameterSet()
    {
        var set = new ConnectionParameterSet
        {
            Name = "remoteServer",
            UIDefinition = new UIDefinition
            {
                DisplayName = "Remote Drasi Server (Preview)",
                Description = "Connects to an external drasi-server endpoint.",
            },
        };
        set.Parameters["serverUrl"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.StringType,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "Server URL",
                Description = "Base URL of the remote drasi-server.",
                Constraints = new Constraints { Required = "true" },
            },
        };
        set.Parameters["apiKey"] = new ConnectionStringParameters
        {
            Type = ConnectionStringType.SecureString,
            ParameterSource = ConnectionParameterSource.AppConfiguration,
            UIDefinition = new UIDefinition
            {
                DisplayName = "API Key / Token",
                Description = "Optional bearer token or API key.",
                Constraints = new Constraints { Required = "false" },
            },
        };
        return set;
    }

    private static ServiceOperation BuildOnQueryResultChangedTrigger(ServiceOperationApi api, bool expandManifest)
    {
        var op = new ServiceOperation
        {
            Id = Operations.OnQueryResultChanged,
            Name = Operations.OnQueryResultChanged,
            Type = Operations.OnQueryResultChanged,
            Properties = new ServiceOperationProperties
            {
                Api = api.GetFlattenedApi(),
                Summary = "When a continuous query result changes",
                Description = "Triggers immediately when a registered Drasi continuous query emits ADD, UPDATE, or DELETE diffs.",
                Visibility = Visibility.Important,
                OperationType = OperationType.ServiceProvider,
                BrandColor = BrandColor,
                IconUri = IconUri,
                Trigger = TriggerType.Batch,
                Annotation = new ServiceOperationAnnotation { Status = StatusAnnotation.Preview },
            },
        };

        if (expandManifest)
        {
            op.Properties.Manifest = new ServiceOperationManifest
            {
                ConnectionReference = new ConnectionReferenceFormat
                {
                    ReferenceKeyFormat = ConnectionReferenceKeyFormat.ServiceProvider,
                },
                Connector = api,
                Trigger = TriggerType.Batch,
                Recurrence = new RecurrenceSetting { Type = RecurrenceType.None },
                InputsLocation = [InputsLocation.Inputs, InputsLocation.Parameters],
                DynamicContent = CreateDefaultDynamicContent(),
                Settings = CreateDefaultManifestSettings(OperationScope.Trigger),
                Inputs = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Required = ["queryId"],
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Query ID",
                            Description = "Identifier of the registered continuous query to watch.",
                            DynamicList = CreateDynamicList(Operations.ListQueriesDynamic),
                        },
                        ["changeTypes"] = CreateChangeTypesSchema(),
                        ["includeInitialSnapshot"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Boolean,
                            Title = "Include Initial Snapshot",
                            Description = "When false (default), suppresses initial bootstrap snapshot rows and triggers only on live changes.",
                            Default = JToken.FromObject(false),
                        },
                    },
                },
                Outputs = QueryDynamicSchemaBuilder.BuildTriggerOutputsSchema(
                    dynamicProperties: CreateDynamicProperties(
                        Operations.GetTriggerDynamicSchema,
                        new OrdinalDictionary<SwaggerCustomDynamicParameter>
                        {
                            ["queryId"] = new SwaggerCustomDynamicParameter
                            {
                                ParameterReference = "queryId",
                                Required = true,
                            },
                        })),
            };
        }

        return op;
    }

    private static ServiceOperation BuildOnInlineQueryChangedTrigger(ServiceOperationApi api, bool expandManifest)
    {
        var op = new ServiceOperation
        {
            Id = Operations.OnInlineQueryChanged,
            Name = Operations.OnInlineQueryChanged,
            Type = Operations.OnInlineQueryChanged,
            Properties = new ServiceOperationProperties
            {
                Api = api.GetFlattenedApi(),
                Summary = "When an inline continuous query result changes",
                Description = "Provisions a Cypher or GQL continuous query for this workflow and triggers on result diffs.",
                Visibility = Visibility.Important,
                OperationType = OperationType.ServiceProvider,
                BrandColor = BrandColor,
                IconUri = IconUri,
                Trigger = TriggerType.Batch,
                Annotation = new ServiceOperationAnnotation { Status = StatusAnnotation.Preview },
            },
        };

        if (expandManifest)
        {
            op.Properties.Manifest = new ServiceOperationManifest
            {
                ConnectionReference = new ConnectionReferenceFormat
                {
                    ReferenceKeyFormat = ConnectionReferenceKeyFormat.ServiceProvider,
                },
                Connector = api,
                Trigger = TriggerType.Batch,
                Recurrence = new RecurrenceSetting { Type = RecurrenceType.None },
                InputsLocation = [InputsLocation.Inputs, InputsLocation.Parameters],
                DynamicContent = CreateDefaultDynamicContent(),
                Settings = CreateDefaultManifestSettings(OperationScope.Trigger),
                Inputs = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Required = ["query", "sources"],
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["language"] = CreateLanguageSchema(),
                        ["query"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Continuous Query",
                            Description = "Cypher or GQL continuous query text.",
                        },
                        ["sources"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Array,
                            Title = "Source IDs",
                            Description = "One or more Drasi source IDs subscribed by the query.",
                            Items = new SwaggerSchema
                            {
                                Type = SwaggerSchemaType.String,
                                DynamicList = CreateDynamicList(Operations.ListSourcesDynamic),
                            },
                        },
                        ["queryId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Query ID (Optional)",
                            Description = "Optional explicit query ID. Defaults to inline-<workflowName>.",
                        },
                        ["changeTypes"] = CreateChangeTypesSchema(),
                        ["includeInitialSnapshot"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Boolean,
                            Title = "Include Initial Snapshot",
                            Description = "When false (default), suppresses initial bootstrap snapshot rows.",
                            Default = JToken.FromObject(false),
                        },
                        ["removeQueryOnStop"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Boolean,
                            Title = "Remove Query When Stopped",
                            Description = "Removes the inline query when the workflow listener stops.",
                            Default = JToken.FromObject(false),
                        },
                    },
                },
                Outputs = QueryDynamicSchemaBuilder.BuildTriggerOutputsSchema(
                    dynamicProperties: CreateDynamicProperties(
                        Operations.GetTriggerDynamicSchema,
                        new OrdinalDictionary<SwaggerCustomDynamicParameter>
                        {
                            ["language"] = new SwaggerCustomDynamicParameter { ParameterReference = "language" },
                            ["query"] = new SwaggerCustomDynamicParameter
                            {
                                ParameterReference = "query",
                                Required = true,
                            },
                        })),
            };
        }

        return op;
    }

    private static ServiceOperation BuildGetQueryResultsAction(ServiceOperationApi api, bool expandManifest)
    {
        var op = CreateActionSkeleton(
            api,
            Operations.GetQueryResults,
            "Get current query results",
            "Returns the live materialized result set of a running Drasi continuous query.");

        if (expandManifest)
        {
            var rowSchema = QueryDynamicSchemaBuilder.BuildRowSchema(null, title: "Result Row");
            rowSchema.DynamicProperties = CreateDynamicProperties(
                Operations.GetResultsDynamicSchema,
                new OrdinalDictionary<SwaggerCustomDynamicParameter>
                {
                    ["queryId"] = new SwaggerCustomDynamicParameter
                    {
                        ParameterReference = "queryId",
                        Required = true,
                    },
                });

            op.Properties.Manifest = CreateActionManifest(
                api,
                inputs: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Required = ["queryId"],
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Query ID",
                            Description = "Identifier of the continuous query.",
                            DynamicList = CreateDynamicList(Operations.ListQueriesDynamic),
                        },
                    },
                },
                bodySchema: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Query ID" },
                        ["count"] = new SwaggerSchema { Type = SwaggerSchemaType.Integer, Title = "Row Count" },
                        ["results"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Array,
                            Title = "Results",
                            Items = rowSchema,
                        },
                    },
                });
        }

        return op;
    }

    private static ServiceOperation BuildWaitForQueryMatchAction(ServiceOperationApi api, bool expandManifest)
    {
        var op = CreateActionSkeleton(
            api,
            Operations.WaitForQueryMatch,
            "Wait for continuous query match",
            "Waits until a Drasi continuous query contains or emits a matching result row, then returns that row.");

        if (expandManifest)
        {
            var bodySchema = QueryDynamicSchemaBuilder.BuildRowSchema(null, title: "Matched Row");
            bodySchema.DynamicProperties = CreateDynamicProperties(
                Operations.GetResultsDynamicSchema,
                new OrdinalDictionary<SwaggerCustomDynamicParameter>
                {
                    ["queryId"] = new SwaggerCustomDynamicParameter
                    {
                        ParameterReference = "queryId",
                        Required = true,
                    },
                });

            op.Properties.Manifest = CreateActionManifest(
                api,
                inputs: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Required = ["queryId"],
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Query ID",
                            Description = "Identifier of the continuous query to watch.",
                            DynamicList = CreateDynamicList(Operations.ListQueriesDynamic),
                        },
                        ["matchField"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Match Field",
                            Description = "Optional projected field name to correlate (when omitted, matches any row).",
                        },
                        ["matchValue"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Match Value",
                            Description = "Expected value for Match Field (matches string, numeric, or boolean equivalents).",
                        },
                        ["changeTypes"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Array,
                            Title = "Change Types",
                            Description = "Diff types that satisfy the wait when streaming live changes (defaults to ADD and UPDATE).",
                            Items = new SwaggerSchema
                            {
                                Type = SwaggerSchemaType.String,
                                Enum =
                                [
                                    JToken.FromObject("ADD"),
                                    JToken.FromObject("UPDATE"),
                                    JToken.FromObject("DELETE"),
                                    JToken.FromObject("AGGREGATION"),
                                ],
                            },
                        },
                        ["checkExistingResults"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Boolean,
                            Title = "Check Existing Results",
                            Description = "Resolve immediately if a matching row is already present in the query's current result set.",
                            Default = JToken.FromObject(true),
                        },
                        ["initialWaitSeconds"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Integer,
                            Title = "Initial Probe Window (Seconds)",
                            Description = "Optional short wait on the first attempt before returning 408 RequestTimeout so Logic Apps Monitoring View immediately displays the step as Running.",
                        },
                        ["timeoutSeconds"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Integer,
                            Title = "Wait Window (Seconds)",
                            Description = "Maximum seconds per wait attempt before returning 408 RequestTimeout for Logic Apps retry.",
                            Default = JToken.FromObject(240),
                        },
                    },
                },
                bodySchema: bodySchema);
        }

        return op;
    }

    private static ServiceOperation BuildPushGraphChangeAction(ServiceOperationApi api, bool expandManifest)
    {
        var op = CreateActionSkeleton(
            api,
            Operations.PushGraphChange,
            "Push graph change",
            "Pushes a Node or Relation Insert, Update, or Delete event into an in-process Drasi source.");

        if (expandManifest)
        {
            op.Properties.Manifest = CreateActionManifest(
                api,
                inputs: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Required = ["sourceId", "operation", "id"],
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["sourceId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Source ID",
                            Description = "Target Drasi in-process source identifier (created automatically if not yet registered).",
                        },
                        ["operation"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Operation",
                            Description = "Graph mutation operation.",
                            Default = JToken.FromObject("Insert"),
                            Enum =
                            [
                                JToken.FromObject("Insert"),
                                JToken.FromObject("Update"),
                                JToken.FromObject("Delete"),
                            ],
                        },
                        ["elementType"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Element Type",
                            Description = "Graph element kind (Node or Relation).",
                            Default = JToken.FromObject("Node"),
                            Enum =
                            [
                                JToken.FromObject("Node"),
                                JToken.FromObject("Relation"),
                            ],
                        },
                        ["id"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Element ID",
                            Description = "Unique graph element identifier.",
                        },
                        ["labels"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Array,
                            Title = "Labels",
                            Description = "Node or relation labels.",
                            Items = new SwaggerSchema { Type = SwaggerSchemaType.String },
                        },
                        ["properties"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Object,
                            Title = "Properties",
                            Description = "JSON object of element properties.",
                            AdditionalProperties = JToken.FromObject(true),
                        },
                        ["startId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Start Node ID (Relation)",
                            Description = "Origin/in node ID when Element Type is Relation.",
                        },
                        ["endId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "End Node ID (Relation)",
                            Description = "Target/out node ID when Element Type is Relation.",
                        },
                        ["effectiveFrom"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Integer,
                            Title = "Effective From (Epoch ms)",
                            Description = "Optional effective timestamp in milliseconds since Unix epoch.",
                        },
                    },
                },
                bodySchema: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["sourceId"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Source ID" },
                        ["id"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Element ID" },
                        ["operation"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Operation" },
                        ["elementType"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Element Type" },
                        ["accepted"] = new SwaggerSchema { Type = SwaggerSchemaType.Boolean, Title = "Accepted" },
                    },
                });
        }

        return op;
    }

    private static ServiceOperation BuildEnsureQueryAction(ServiceOperationApi api, bool expandManifest)
    {
        var op = CreateActionSkeleton(
            api,
            Operations.EnsureQuery,
            "Create or update continuous query",
            "Registers or updates a Cypher or GQL continuous query on the Drasi engine.");

        if (expandManifest)
        {
            op.Properties.Manifest = CreateActionManifest(
                api,
                inputs: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Required = ["queryId", "query", "sources"],
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Query ID",
                            Description = "Unique identifier for the continuous query.",
                        },
                        ["language"] = CreateLanguageSchema(),
                        ["query"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Continuous Query",
                            Description = "Cypher or GQL query text.",
                        },
                        ["sources"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Array,
                            Title = "Source IDs",
                            Description = "Source IDs subscribed by the query.",
                            Items = new SwaggerSchema
                            {
                                Type = SwaggerSchemaType.String,
                                DynamicList = CreateDynamicList(Operations.ListSourcesDynamic),
                            },
                        },
                        ["waitForRunning"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.Boolean,
                            Title = "Wait Until Running",
                            Description = "Wait until the query finishes bootstrapping and enters the Running state.",
                            Default = JToken.FromObject(true),
                        },
                    },
                },
                bodySchema: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Query ID" },
                        ["status"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Status" },
                    },
                });
        }

        return op;
    }

    private static ServiceOperation BuildRemoveQueryAction(ServiceOperationApi api, bool expandManifest)
    {
        var op = CreateActionSkeleton(
            api,
            Operations.RemoveQuery,
            "Remove continuous query",
            "Stops and removes a continuous query from the Drasi engine.");

        if (expandManifest)
        {
            op.Properties.Manifest = CreateActionManifest(
                api,
                inputs: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Required = ["queryId"],
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema
                        {
                            Type = SwaggerSchemaType.String,
                            Title = "Query ID",
                            Description = "Identifier of the continuous query to remove.",
                            DynamicList = CreateDynamicList(Operations.ListQueriesDynamic),
                        },
                    },
                },
                bodySchema: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Properties = new OrdinalDictionary<SwaggerSchema>
                    {
                        ["queryId"] = new SwaggerSchema { Type = SwaggerSchemaType.String, Title = "Query ID" },
                        ["removed"] = new SwaggerSchema { Type = SwaggerSchemaType.Boolean, Title = "Removed" },
                    },
                });
        }

        return op;
    }

    private static ServiceOperation BuildInternalDynamicOperation(
        ServiceOperationApi api,
        string operationId,
        string summary,
        bool expandManifest)
    {
        var op = new ServiceOperation
        {
            Id = operationId,
            Name = operationId,
            Type = operationId,
            Properties = new ServiceOperationProperties
            {
                Api = api.GetFlattenedApi(),
                Summary = summary,
                Description = summary,
                Visibility = Visibility.Internal,
                OperationType = OperationType.ServiceProvider,
                BrandColor = BrandColor,
                IconUri = IconUri,
            },
        };

        if (expandManifest)
        {
            op.Properties.Manifest = CreateActionManifest(
                api,
                inputs: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    AdditionalProperties = JToken.FromObject(true),
                },
                bodySchema: new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    AdditionalProperties = JToken.FromObject(true),
                });
        }

        return op;
    }

    private static ServiceOperation CreateActionSkeleton(
        ServiceOperationApi api,
        string operationId,
        string summary,
        string description) => new()
    {
        Id = operationId,
        Name = operationId,
        Type = operationId,
        Properties = new ServiceOperationProperties
        {
            Api = api.GetFlattenedApi(),
            Summary = summary,
            Description = description,
            Visibility = Visibility.Important,
            OperationType = OperationType.ServiceProvider,
            BrandColor = BrandColor,
            IconUri = IconUri,
            Annotation = new ServiceOperationAnnotation { Status = StatusAnnotation.Preview },
        },
    };

    private static ServiceOperationManifest CreateActionManifest(
        ServiceOperationApi api,
        SwaggerSchema inputs,
        SwaggerSchema bodySchema) => new()
    {
        ConnectionReference = new ConnectionReferenceFormat
        {
            ReferenceKeyFormat = ConnectionReferenceKeyFormat.ServiceProvider,
        },
        Connector = api,
        InputsLocation = [InputsLocation.Inputs, InputsLocation.Parameters],
        DynamicContent = CreateDefaultDynamicContent(),
        Settings = CreateDefaultManifestSettings(OperationScope.Action),
        Inputs = inputs,
        Outputs = new SwaggerSchema
        {
            Type = SwaggerSchemaType.Object,
            Properties = new OrdinalDictionary<SwaggerSchema>
            {
                ["body"] = bodySchema,
            },
        },
    };

    private static DynamicContent CreateDefaultDynamicContent() => new()
    {
        PayloadConfiguration = [PayloadConfiguration.Connection, PayloadConfiguration.WorkflowAppLocation],
    };

    private static DynamicStateCustomDynamicList CreateDynamicList(string operationId) => new()
    {
        DynamicState = new DynamicState
        {
            OperationId = operationId,
            Parameters = new OrdinalDictionary<SwaggerCustomDynamicParameter>(),
        },
        Parameters = new OrdinalDictionary<SwaggerCustomDynamicParameter>(),
    };

    private static DynamicStateCustomDynamicProperties CreateDynamicProperties(
        string operationId,
        OrdinalDictionary<SwaggerCustomDynamicParameter> parameters,
        bool? isInput = null) => new()
    {
        DynamicState = new DynamicState
        {
            IsInput = isInput,
            Extension = new DynamicState
            {
                OperationId = operationId,
                Parameters = new OrdinalDictionary<SwaggerCustomDynamicParameter>(),
            },
        },
        Parameters = parameters,
    };

    private static OperationManifestSettings CreateDefaultManifestSettings(OperationScope scope) => new()
    {
        SecureData = new OperationManifestSettingWithOptions<SecureDataOptions>(),
        TrackedProperties = new OperationManifestSetting { Scopes = [scope] },
        RetryPolicy = scope == OperationScope.Action
            ? new OperationManifestSetting { Scopes = [scope] }
            : null,
    };

    private static SwaggerSchema CreateLanguageSchema() => new()
    {
        Type = SwaggerSchemaType.String,
        Title = "Query Language",
        Description = "Graph query language (Cypher or Gql).",
        Default = JToken.FromObject("Cypher"),
        Enum =
        [
            JToken.FromObject("Cypher"),
            JToken.FromObject("Gql"),
        ],
    };

    private static SwaggerSchema CreateChangeTypesSchema() => new()
    {
        Type = SwaggerSchemaType.Array,
        Title = "Change Types",
        Description = "Diff types that trigger the workflow (defaults to ADD, UPDATE, DELETE, AGGREGATION).",
        Items = new SwaggerSchema
        {
            Type = SwaggerSchemaType.String,
            Enum =
            [
                JToken.FromObject("ADD"),
                JToken.FromObject("UPDATE"),
                JToken.FromObject("DELETE"),
                JToken.FromObject("AGGREGATION"),
            ],
        },
    };
}
