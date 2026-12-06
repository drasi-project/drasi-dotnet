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

using Drasi;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Microsoft.WindowsAzure.ResourceStack.Common.Swagger.Entities;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;

/// <summary>
/// Builds Logic Apps Designer <see cref="SwaggerSchema"/> definitions for
/// trigger diff items (<c>before.*</c>, <c>after.*</c>, <c>data.*</c>) and
/// <c>GetQueryResults</c> rows from Drasi's Cypher / GQL projection AST.
/// </summary>
public static class QueryDynamicSchemaBuilder
{
    public static SwaggerSchema BuildRowSchema(
        string? queryText,
        QueryLanguage language = QueryLanguage.Cypher,
        GraphSchema? graphSchema = null,
        string? title = null)
    {
        var schema = new SwaggerSchema
        {
            Type = SwaggerSchemaType.Object,
            Title = title,
            AdditionalProperties = JToken.FromObject(true),
        };

        if (string.IsNullOrWhiteSpace(queryText))
        {
            return schema;
        }

        try
        {
            var projection = Engine.DescribeQuery(queryText!, language, graphSchema);
            if (projection.Columns.Count == 0)
            {
                return schema;
            }

            var props = new OrdinalDictionary<SwaggerSchema>();
            foreach (var col in projection.Columns)
            {
                if (string.IsNullOrWhiteSpace(col.Name))
                {
                    continue;
                }

                props[col.Name] = new SwaggerSchema
                {
                    Type = MapSchemaType(col.DataType),
                    Title = col.Name,
                    Description = $"Projected column '{col.Name}' ({col.DataType}).",
                };
            }

            schema.Properties = props;
        }
        catch (DrasiException)
        {
            // Fall back gracefully to an open object schema when the query is incomplete in the Designer.
        }

        return schema;
    }

    public static SwaggerSchema BuildDiffItemSchema(
        string? queryText = null,
        QueryLanguage language = QueryLanguage.Cypher,
        GraphSchema? graphSchema = null)
    {
        var beforeSchema = BuildRowSchema(queryText, language, graphSchema, "Before");
        var afterSchema = BuildRowSchema(queryText, language, graphSchema, "After");
        var dataSchema = BuildRowSchema(queryText, language, graphSchema, "Data");

        return new SwaggerSchema
        {
            Type = SwaggerSchemaType.Object,
            Properties = new OrdinalDictionary<SwaggerSchema>
            {
                ["queryId"] = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.String,
                    Title = "Query ID",
                    Description = "Identifier of the continuous query that emitted this diff.",
                },
                ["sequence"] = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Integer,
                    Title = "Sequence",
                    Description = "Monotonic sequence number assigned by the query.",
                },
                ["timestamp"] = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.String,
                    Format = "date-time",
                    Title = "Timestamp",
                    Description = "ISO-8601 timestamp when the diff was emitted.",
                },
                ["type"] = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.String,
                    Title = "Change Type",
                    Description = "Diff operation: ADD, UPDATE, DELETE, or AGGREGATION.",
                    Enum =
                    [
                        JToken.FromObject("ADD"),
                        JToken.FromObject("UPDATE"),
                        JToken.FromObject("DELETE"),
                        JToken.FromObject("AGGREGATION"),
                    ],
                },
                ["before"] = beforeSchema,
                ["after"] = afterSchema,
                ["data"] = dataSchema,
                ["groupingKeys"] = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Array,
                    Title = "Grouping Keys",
                    Description = "Grouping keys when the query uses aggregations.",
                    Items = new SwaggerSchema { Type = SwaggerSchemaType.String },
                },
                ["metadata"] = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Object,
                    Title = "Metadata",
                    AdditionalProperties = JToken.FromObject(true),
                },
            },
        };
    }

    public static SwaggerSchema BuildTriggerOutputsSchema(
        string? queryText = null,
        QueryLanguage language = QueryLanguage.Cypher,
        GraphSchema? graphSchema = null,
        SwaggerCustomDynamicProperties? dynamicProperties = null)
    {
        var itemSchema = BuildDiffItemSchema(queryText, language, graphSchema);
        if (dynamicProperties is not null)
        {
            itemSchema.DynamicProperties = dynamicProperties;
        }

        return new SwaggerSchema
        {
            Type = SwaggerSchemaType.Object,
            Properties = new OrdinalDictionary<SwaggerSchema>
            {
                ["body"] = new SwaggerSchema
                {
                    Type = SwaggerSchemaType.Array,
                    Title = "Query Diffs",
                    Description = "One or more continuous query diffs (split into individual runs when SplitOn is enabled).",
                    Items = itemSchema,
                },
            },
        };
    }

    private static SwaggerSchemaType? MapSchemaType(string dataType) =>
        dataType.Trim().ToLowerInvariant() switch
        {
            "string" => SwaggerSchemaType.String,
            "integer" => SwaggerSchemaType.Integer,
            "number" => SwaggerSchemaType.Number,
            "boolean" => SwaggerSchemaType.Boolean,
            "array" => SwaggerSchemaType.Array,
            "object" => SwaggerSchemaType.Object,
            _ => null,
        };
}
