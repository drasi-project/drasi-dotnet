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

using System.Security.Cryptography;
using System.Text;
using Drasi;
using Microsoft.WindowsAzure.ResourceStack.Common.Collections;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Backends;

public enum DrasiBackendMode
{
    Embedded,
    Remote,
}

public sealed record DrasiConnectionOptions
{
    public DrasiBackendMode Mode { get; init; } = DrasiBackendMode.Embedded;

    public string EngineId { get; init; } = "logicapps-drasi";

    public string? ConfigPath { get; init; }

    public string? ConfigJson { get; init; }

    public string? PluginsDirectory { get; init; }

    public bool InstallPluginsFromLockfile { get; init; }

    public bool EnablePersistentStorage { get; init; } = true;

    public string? LocalStorageDirectory { get; init; }

    public RecoveryPolicy RecoveryPolicy { get; init; } = RecoveryPolicy.Strict;

    public bool EnableLeaderElection { get; init; } = true;

    public string? ServerUrl { get; init; }

    public string? ApiKey { get; init; }

    public static DrasiConnectionOptions FromParameters(
        InsensitiveDictionary<JToken>? parameters,
        string? parameterSetName = null)
    {
        var dict = parameters ?? new InsensitiveDictionary<JToken>();
        var rawConnStr = ReadString(dict, "connectionString");
        if (!string.IsNullOrWhiteSpace(rawConnStr))
        {
            return FromConnectionString(rawConnStr!);
        }

        var isRemote = string.Equals(parameterSetName, "remoteServer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ReadString(dict, "mode"), "remote", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(ReadString(dict, "serverUrl"));

        var recoveryRaw = ReadString(dict, "recoveryPolicy");
        var recovery = recoveryRaw?.Trim().ToLowerInvariant() switch
        {
            "autoreset" or "auto_reset" => RecoveryPolicy.AutoReset,
            "skipgap" or "skip_gap" => RecoveryPolicy.SkipGap,
            _ => RecoveryPolicy.Strict,
        };

        return new DrasiConnectionOptions
        {
            Mode = isRemote ? DrasiBackendMode.Remote : DrasiBackendMode.Embedded,
            EngineId = ReadString(dict, "engineId") is { Length: > 0 } id ? id : "logicapps-drasi",
            ConfigPath = ReadString(dict, "configPath"),
            ConfigJson = ReadString(dict, "configJson"),
            PluginsDirectory = ReadString(dict, "pluginsDirectory"),
            InstallPluginsFromLockfile = ReadBool(dict, "installPluginsFromLockfile", defaultValue: false),
            EnablePersistentStorage = ReadBool(dict, "enablePersistentStorage", defaultValue: true),
            LocalStorageDirectory = ReadString(dict, "localStorageDirectory"),
            RecoveryPolicy = recovery,
            EnableLeaderElection = ReadBool(dict, "enableLeaderElection", defaultValue: true),
            ServerUrl = ReadString(dict, "serverUrl"),
            ApiKey = ReadString(dict, "apiKey"),
        };
    }

    public string ToBindingConnectionString()
        => JsonConvert.SerializeObject(this, Formatting.None);

    public static DrasiConnectionOptions FromConnectionString(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var trimmed = value.Trim();
        if (trimmed.StartsWith('{'))
        {
            return JsonConvert.DeserializeObject<DrasiConnectionOptions>(trimmed)
                ?? new DrasiConnectionOptions();
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return new DrasiConnectionOptions
            {
                Mode = DrasiBackendMode.Remote,
                ServerUrl = trimmed,
            };
        }

        var kvps = new InsensitiveDictionary<JToken>();
        foreach (var part in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            kvps[key] = JToken.FromObject(val);
        }

        return FromParameters(kvps);
    }

    public string ComputeCacheKey()
    {
        var canonical = JsonConvert.SerializeObject(this, Formatting.None);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return $"{Mode}:{EngineId}:{Convert.ToHexString(hash)[..16]}";
    }

    private static string? ReadString(InsensitiveDictionary<JToken> dict, string key)
    {
        if (!dict.TryGetValue(key, out var token) || token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        return token.Type == JTokenType.Object || token.Type == JTokenType.Array
            ? token.ToString(Formatting.None)
            : token.Value<string>();
    }

    private static bool ReadBool(InsensitiveDictionary<JToken> dict, string key, bool defaultValue)
    {
        if (!dict.TryGetValue(key, out var token) || token is null || token.Type == JTokenType.Null)
        {
            return defaultValue;
        }

        if (token.Type == JTokenType.Boolean)
        {
            return token.Value<bool>();
        }

        return bool.TryParse(token.ToString(), out var parsed) ? parsed : defaultValue;
    }
}
