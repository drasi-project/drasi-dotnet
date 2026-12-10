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

using System.Text.Json;
using System.Text.Json.Nodes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Serialization;

/// <summary>
/// Lossless bridge between <c>Drasi</c>'s <see cref="JsonNode"/> types and
/// Azure Logic Apps' <see cref="JToken"/> / <see cref="JObject"/> types.
/// </summary>
internal static class JsonNodeJTokenBridge
{
    private static readonly JsonSerializerSettings NoDateParseSettings = new()
    {
        DateParseHandling = DateParseHandling.None,
        FloatParseHandling = FloatParseHandling.Double,
    };

    public static JToken ToJToken(JsonNode? node)
    {
        if (node is null)
        {
            return JValue.CreateNull();
        }

        using var reader = new JsonTextReader(new StringReader(node.ToJsonString()))
        {
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Double,
        };
        return JToken.Load(reader);
    }

    public static JObject? ToJObject(JsonObject? node)
    {
        if (node is null)
        {
            return null;
        }

        return (JObject)ToJToken(node);
    }

    public static JArray ToJArray(IEnumerable<JsonObject> rows)
    {
        var array = new JArray();
        foreach (var row in rows)
        {
            array.Add(ToJObject(row) ?? new JObject());
        }

        return array;
    }

    public static JsonNode? ToJsonNode(JToken? token)
    {
        if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
        {
            return null;
        }

        var json = JsonConvert.SerializeObject(token, Formatting.None, NoDateParseSettings);
        return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
        });
    }

    public static JsonObject? ToJsonObject(JToken? token)
    {
        if (token is null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
        {
            return null;
        }

        if (token is JValue { Type: JTokenType.String } strValue)
        {
            var raw = strValue.Value<string>();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            return JsonNode.Parse(raw) as JsonObject
                ?? throw new ArgumentException("Expected a JSON object string.", nameof(token));
        }

        return ToJsonNode(token) as JsonObject
            ?? throw new ArgumentException($"Expected a JSON object token, got {token.Type}.", nameof(token));
    }
}
