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
using Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Serialization;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Triggers;

/// <summary>
/// Normalized batch payload emitted by <see cref="DrasiTriggerListener"/>.
/// Supports conversion to both <see cref="JObject"/>[] (default <c>SplitOn</c> batch
/// workflow trigger) and <see cref="JObject"/> / <see cref="JToken"/> (single envelope).
/// </summary>
public sealed class DrasiTriggerBatch
{
    public required string QueryId { get; init; }

    public required ulong Sequence { get; init; }

    public required DateTimeOffset Timestamp { get; init; }

    public required IReadOnlyList<JObject> Items { get; init; }

    public JObject? Metadata { get; init; }

    public static DrasiTriggerBatch? FromQueryResultEvent(
        QueryResultEvent evt,
        ISet<DiffType>? allowedDiffTypes)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var items = new List<JObject>(evt.Results.Count);
        var metadataObj = JsonNodeJTokenBridge.ToJObject(evt.Metadata);

        foreach (var diff in evt.Results)
        {
            if (diff.Type == DiffType.Noop)
            {
                continue;
            }

            if (allowedDiffTypes is { Count: > 0 } && !allowedDiffTypes.Contains(diff.Type))
            {
                continue;
            }

            items.Add(NormalizeDiffItem(evt.QueryId, evt.Sequence, evt.Timestamp, diff, metadataObj));
        }

        if (items.Count == 0)
        {
            return null;
        }

        return new DrasiTriggerBatch
        {
            QueryId = evt.QueryId,
            Sequence = evt.Sequence,
            Timestamp = evt.Timestamp,
            Items = items,
            Metadata = metadataObj,
        };
    }

    /// <summary>
    /// Normalizes a single <see cref="QueryDiff"/> so Designer tokens
    /// <c>before.*</c> and <c>after.*</c> work uniformly across <c>ADD</c>,
    /// <c>UPDATE</c>, and <c>DELETE</c>, while preserving raw <c>data</c>.
    /// </summary>
    public static JObject NormalizeDiffItem(
        string queryId,
        ulong sequence,
        DateTimeOffset timestamp,
        QueryDiff diff,
        JObject? metadata = null)
    {
        var rawData = JsonNodeJTokenBridge.ToJObject(diff.Data);
        var rawBefore = JsonNodeJTokenBridge.ToJObject(diff.Before);
        var rawAfter = JsonNodeJTokenBridge.ToJObject(diff.After);

        var (typeString, normalizedBefore, normalizedAfter, normalizedData) = diff.Type switch
        {
            DiffType.Add => ("ADD", null, rawAfter ?? (JObject?)rawData?.DeepClone(), rawData ?? rawAfter),
            DiffType.Update => ("UPDATE", rawBefore, rawAfter, rawData ?? (JObject?)rawAfter?.DeepClone()),
            DiffType.Delete => ("DELETE", rawBefore ?? (JObject?)rawData?.DeepClone(), null, rawData ?? rawBefore),
            DiffType.Aggregation => ("AGGREGATION", rawBefore, rawAfter ?? (JObject?)rawData?.DeepClone(), rawData ?? rawAfter),
            _ => ("NOOP", rawBefore, rawAfter, rawData),
        };

        var item = new JObject
        {
            ["queryId"] = queryId,
            ["sequence"] = sequence,
            ["timestamp"] = timestamp.ToString("O"),
            ["type"] = typeString,
            ["before"] = normalizedBefore is not null ? normalizedBefore : JValue.CreateNull(),
            ["after"] = normalizedAfter is not null ? normalizedAfter : JValue.CreateNull(),
            ["data"] = normalizedData is not null ? normalizedData : JValue.CreateNull(),
        };

        if (diff.GroupingKeys is { Count: > 0 } keys)
        {
            item["groupingKeys"] = new JArray(keys);
        }

        if (metadata is not null)
        {
            item["metadata"] = metadata.DeepClone();
        }

        return item;
    }

    public JObject[] ToJObjectArray() => [.. Items];

    public JObject ToEnvelopeJObject() => new()
    {
        ["queryId"] = QueryId,
        ["sequence"] = Sequence,
        ["timestamp"] = Timestamp.ToString("O"),
        ["results"] = new JArray(Items),
        ["metadata"] = Metadata is not null ? Metadata.DeepClone() : JValue.CreateNull(),
    };
}
