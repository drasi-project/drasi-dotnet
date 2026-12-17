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

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Drasi;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Serialization;

/// <summary>
/// Loads Drasi topology configuration from YAML (<c>drasi.yaml</c> / <c>drasi.yml</c>)
/// or JSON (<c>drasi.json</c>) into a <see cref="JsonObject"/> suitable for <see cref="Engine.FromConfigAsync(JsonNode, EngineOptions?, CancellationToken)"/>.
/// </summary>
internal static class DrasiConfigReader
{
    private static readonly string[] DefaultConfigNames = ["drasi.yaml", "drasi.yml", "drasi.json"];

    public static JsonObject? LoadOptional(
        DrasiConnectionOptions options,
        DrasiStoragePathResolver pathResolver,
        string? workflowAppLocation,
        bool throwOnError)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(options.ConfigJson))
            {
                return ParseText(options.ConfigJson!, filePathHint: null);
            }

            if (string.IsNullOrWhiteSpace(options.ConfigPath))
            {
                foreach (var defaultName in DefaultConfigNames)
                {
                    var candidate = pathResolver.ResolveApplicationFilePath(defaultName, workflowAppLocation);
                    if (File.Exists(candidate))
                    {
                        return ParseText(File.ReadAllText(candidate), candidate);
                    }
                }

                return null;
            }

            var resolvedPath = pathResolver.ResolveApplicationFilePath(options.ConfigPath!, workflowAppLocation);
            if (!File.Exists(resolvedPath))
            {
                if (throwOnError)
                {
                    throw new FileNotFoundException(
                        $"Drasi configuration file '{options.ConfigPath}' was not found at '{resolvedPath}'.",
                        resolvedPath);
                }

                return null;
            }

            return ParseText(File.ReadAllText(resolvedPath), resolvedPath);
        }
        catch when (!throwOnError)
        {
            return null;
        }
    }

    public static JsonObject ParseText(string raw, string? filePathHint = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ConfigException(
                DrasiErrorCodes.ConfigInvalid,
                $"Drasi configuration '{filePathHint ?? "config"}' cannot be empty.");
        }

        var isYamlFile = filePathHint is not null &&
            (filePathHint.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
             filePathHint.EndsWith(".yml", StringComparison.OrdinalIgnoreCase));
        var isJsonFile = filePathHint is not null &&
            filePathHint.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

        if (!isYamlFile && (isJsonFile || raw.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)))
        {
            var parsedJson = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject;

            return parsedJson ?? throw new ConfigException(
                DrasiErrorCodes.ConfigInvalid,
                $"'{filePathHint ?? "configJson"}' must contain a JSON object.");
        }

        return ParseYamlObject(raw, filePathHint ?? "configYaml");
    }

    private static JsonObject ParseYamlObject(string yaml, string sourceLabel)
    {
        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(yaml);
            stream.Load(reader);

            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode rootMapping)
            {
                throw new ConfigException(
                    DrasiErrorCodes.ConfigInvalid,
                    $"'{sourceLabel}' must contain a top-level YAML mapping.");
            }

            return ConvertMapping(rootMapping);
        }
        catch (ConfigException)
        {
            throw;
        }
        catch (YamlException ex)
        {
            throw new ConfigException(
                DrasiErrorCodes.ConfigInvalid,
                $"Failed to parse YAML configuration '{sourceLabel}': {ex.Message}");
        }
    }

    private static JsonObject ConvertMapping(YamlMappingNode mapping)
    {
        var obj = new JsonObject();
        foreach (var entry in mapping.Children)
        {
            var key = (entry.Key as YamlScalarNode)?.Value ?? entry.Key.ToString();
            obj[key] = ConvertNode(entry.Value);
        }

        return obj;
    }

    private static JsonArray ConvertSequence(YamlSequenceNode sequence)
    {
        var arr = new JsonArray();
        foreach (var item in sequence.Children)
        {
            arr.Add(ConvertNode(item));
        }

        return arr;
    }

    private static JsonNode? ConvertNode(YamlNode node) =>
        node switch
        {
            YamlMappingNode mapping => ConvertMapping(mapping),
            YamlSequenceNode sequence => ConvertSequence(sequence),
            YamlScalarNode scalar => ConvertScalar(scalar),
            _ => JsonValue.Create(node.ToString()),
        };

    private static JsonNode? ConvertScalar(YamlScalarNode scalar)
    {
        var val = scalar.Value;
        if (scalar.Style != ScalarStyle.Plain)
        {
            return val is null ? null : JsonValue.Create(val);
        }

        if (string.IsNullOrEmpty(val) ||
            string.Equals(val, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(val, "~", StringComparison.Ordinal))
        {
            return null;
        }

        if (string.Equals(val, "true", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create(true);
        }

        if (string.Equals(val, "false", StringComparison.OrdinalIgnoreCase))
        {
            return JsonValue.Create(false);
        }

        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
        {
            return JsonValue.Create(intVal);
        }

        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var floatVal) &&
            double.IsFinite(floatVal))
        {
            return JsonValue.Create(floatVal);
        }

        return JsonValue.Create(val);
    }
}
