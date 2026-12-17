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

using System.Text.Json.Nodes;
using Drasi;
using Xunit;

namespace Drasi.Tests;

public sealed class ProjectionSchemaTests
{
    [Fact]
    public void DescribeQueryExtractsCypherColumnsAndGraphSchemaTypes()
    {
        var graphSchema = new GraphSchema
        {
            Nodes = new JsonObject
            {
                ["Record"] = new JsonObject
                {
                    ["properties"] = new JsonObject
                    {
                        ["id"] = new JsonObject { ["type"] = "string" },
                        ["amount"] = new JsonObject { ["dataType"] = "double" },
                        ["active"] = new JsonObject { ["type"] = "boolean" },
                    },
                },
            },
            Relations = new JsonObject
            {
                ["LINKED"] = new JsonObject
                {
                    ["properties"] = new JsonObject
                    {
                        ["seq"] = new JsonObject { ["type"] = "int64" },
                    },
                },
            },
        };

        var projection = Engine.DescribeQuery(
            "MATCH (r:Record)-[e:LINKED]->(other:Record) RETURN r.id AS recordId, r.amount AS amount, r.active AS isActive, e.seq AS seq",
            QueryLanguage.Cypher,
            graphSchema);

        Assert.Equal(QueryLanguage.Cypher, projection.Language);
        Assert.False(projection.IsAggregation);
        Assert.Equal(4, projection.Columns.Count);
        Assert.Equal("recordId", projection.Columns[0].Name);
        Assert.Equal("string", projection.Columns[0].DataType);
        Assert.Equal("amount", projection.Columns[1].Name);
        Assert.Equal("number", projection.Columns[1].DataType);
        Assert.Equal("isActive", projection.Columns[2].Name);
        Assert.Equal("boolean", projection.Columns[2].DataType);
        Assert.Equal("seq", projection.Columns[3].Name);
        Assert.Equal("integer", projection.Columns[3].DataType);
    }

    [Fact]
    public void DescribeQuerySupportsGqlAndAggregations()
    {
        var gql = Engine.DescribeQuery(
            "MATCH (n:Entity) RETURN n.key AS key, count(n) AS total",
            QueryLanguage.Gql);

        Assert.Equal(QueryLanguage.Gql, gql.Language);
        Assert.True(gql.IsAggregation);
        Assert.Equal(2, gql.Columns.Count);
        Assert.Equal("key", gql.Columns[0].Name);
        Assert.Equal("any", gql.Columns[0].DataType);
        Assert.Equal("total", gql.Columns[1].Name);
        Assert.Equal("integer", gql.Columns[1].DataType);
    }

    [Fact]
    public void DescribeQueryRejectsInvalidSyntax()
    {
        Assert.Throws<ArgumentException>(() => Engine.DescribeQuery(""));
        var ex = Assert.Throws<ConfigException>(() => Engine.DescribeQuery("NOT VALID CYPHER"));
        Assert.Equal(DrasiErrorCodes.ConfigInvalid, ex.Code);
    }

    [Fact]
    public void ParseQueryProjectionSchemaHandlesEdgeCases()
    {
        Assert.Throws<DrasiException>(() => Engine.ParseQueryProjectionSchema("[]"));
        var parsed = Engine.ParseQueryProjectionSchema("""
            {
              "language": "gql",
              "isAggregation": true,
              "columns": [
                "skip-non-object",
                { "name": "c1", "data_type": "integer" }
              ]
            }
            """);
        Assert.Equal(QueryLanguage.Gql, parsed.Language);
        Assert.True(parsed.IsAggregation);
        var col = Assert.Single(parsed.Columns);
        Assert.Equal("c1", col.Name);
        Assert.Equal("integer", col.DataType);
    }
}
