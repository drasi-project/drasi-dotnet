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

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Provider;

public static class DrasiBrandConstants
{
    public const string ServiceName = "drasi";

    public const string ServiceId = "/serviceProviders/drasi";

    public const string DisplayName = "Drasi";

    public const string Description =
        "Detect meaningful graph changes and trigger workflows from Drasi continuous Cypher and GQL queries.";

    public const uint BrandColor = 0x0F6CBD;

    public static readonly Uri IconUri = new(
        "data:image/svg+xml;utf8," +
        "%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'%3E" +
        "%3Crect width='64' height='64' rx='12' fill='%230F6CBD'/%3E" +
        "%3Ccircle cx='20' cy='20' r='6' fill='white'/%3E" +
        "%3Ccircle cx='44' cy='20' r='6' fill='white'/%3E" +
        "%3Ccircle cx='32' cy='44' r='6' fill='white'/%3E" +
        "%3Cpath d='M25 22L39 22M23 25L29 39M41 25L35 39' stroke='white' stroke-width='3' stroke-linecap='round'/%3E" +
        "%3C/svg%3E");

    public static class Operations
    {
        public const string OnQueryResultChanged = "onQueryResultChanged";
        public const string OnInlineQueryChanged = "onInlineQueryChanged";

        public const string GetQueryResults = "getQueryResults";
        public const string WaitForQueryMatch = "waitForQueryMatch";
        public const string PushGraphChange = "pushGraphChange";
        public const string EnsureQuery = "ensureQuery";
        public const string RemoveQuery = "removeQuery";

        // Internal Designer dynamic-value & dynamic-schema helper operations
        public const string ListQueriesDynamic = "listQueriesDynamic";
        public const string ListSourcesDynamic = "listSourcesDynamic";
        public const string GetTriggerDynamicSchema = "getTriggerDynamicSchema";
        public const string GetResultsDynamicSchema = "getResultsDynamicSchema";
    }
}
