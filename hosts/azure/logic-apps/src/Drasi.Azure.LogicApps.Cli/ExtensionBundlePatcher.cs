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

using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Drasi.Azure.LogicApps.Cli;

/// <summary>
/// Cross-platform patcher for <c>Microsoft.Azure.Functions.ExtensionBundle.Workflows</c>
/// <c>bin/extensions.json</c> and native/managed runtime assets.
/// </summary>
public static class ExtensionBundlePatcher
{
    public const string ExtensionEntryName = "DrasiServiceProvider";
    public const string StartupClassFullName = "Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.DrasiStartup";
    public const string ConnectorAssemblyFileName = "Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.dll";
    public const string CoreAssemblyFileName = "Drasi.dll";
    public const string BundleId = "Microsoft.Azure.Functions.ExtensionBundle.Workflows";

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
    };

    public static string DiscoverLatestBundleDirectory(string? explicitBundleRoot = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitBundleRoot))
        {
            candidates.Add(Path.GetFullPath(explicitBundleRoot!));
        }
        else
        {
            var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userHome))
            {
                candidates.Add(Path.Combine(userHome, ".azure-functions-core-tools", "Functions", "ExtensionBundles", BundleId));
            }

            candidates.Add(Path.Combine("/FuncExtensionBundles", BundleId));
            candidates.Add(Path.Combine("/home/site/wwwroot/.azure-functions-core-tools/Functions/ExtensionBundles", BundleId));
        }

        foreach (var root in candidates.Where(Directory.Exists))
        {
            // Direct version folder if bin/extensions.json is already right underneath
            if (File.Exists(Path.Combine(root, "bin", "extensions.json")))
            {
                return root;
            }

            // Nested Microsoft.Azure.Functions.ExtensionBundle.Workflows/<ver>
            var nestedBundleRoot = Path.Combine(root, BundleId);
            var scanRoot = Directory.Exists(nestedBundleRoot) ? nestedBundleRoot : root;

            var versionDirs = Directory.GetDirectories(scanRoot)
                .Where(d => File.Exists(Path.Combine(d, "bin", "extensions.json"))
                            || File.Exists(Path.Combine(d, "bin_v3", "extensions.json")))
                .OrderByDescending(d => ParseVersionOrZero(Path.GetFileName(d)))
                .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (versionDirs.Count > 0)
            {
                return versionDirs[0];
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not locate an installed '{BundleId}' directory containing bin/extensions.json. " +
            "Run 'func host start' once or pass --bundle-dir <path>.");
    }

    public static BundlePatchResult Register(
        string bundleVersionDirectory,
        string? connectorBuildDir = null,
        string? nativeAssetsDir = null,
        string? nupkgDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleVersionDirectory);
        var fullBundleDir = Path.GetFullPath(bundleVersionDirectory);
        var binDirs = ResolveBundleBinDirectories(fullBundleDir);
        if (binDirs.Count == 0)
        {
            throw new FileNotFoundException(
                $"No bin/extensions.json or bin_v3/extensions.json found under '{fullBundleDir}'.");
        }

        string? tempExtractDir = null;
        try
        {
            if (string.IsNullOrWhiteSpace(connectorBuildDir) && !string.IsNullOrWhiteSpace(nupkgDirectory))
            {
                tempExtractDir = Path.Combine(Path.GetTempPath(), "drasi-bundle-stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempExtractDir);
                ExtractPackagesToStage(nupkgDirectory!, tempExtractDir);
                connectorBuildDir = Path.Combine(tempExtractDir, "lib");
                if (string.IsNullOrWhiteSpace(nativeAssetsDir) && Directory.Exists(Path.Combine(tempExtractDir, "runtimes")))
                {
                    nativeAssetsDir = Path.Combine(tempExtractDir, "runtimes");
                }
            }

            if (string.IsNullOrWhiteSpace(connectorBuildDir))
            {
                throw new ArgumentException("Either connectorBuildDir or nupkgDirectory must be provided.");
            }

            var connectorDll = Path.Combine(connectorBuildDir!, ConnectorAssemblyFileName);
            if (!File.Exists(connectorDll))
            {
                throw new FileNotFoundException($"Connector assembly not found at '{connectorDll}'.", connectorDll);
            }

            var coreDll = Path.Combine(connectorBuildDir!, CoreAssemblyFileName);
            if (!File.Exists(coreDll))
            {
                throw new FileNotFoundException($"Core Drasi assembly not found at '{coreDll}'.", coreDll);
            }

            var assemblyFullName = AssemblyName.GetAssemblyName(connectorDll).FullName;
            var typeName = $"{StartupClassFullName}, {assemblyFullName}";
            var copiedFiles = new List<string>();

            foreach (var binDir in binDirs)
            {
                CopyFile(connectorDll, Path.Combine(binDir, ConnectorAssemblyFileName), copiedFiles);
                CopyFile(coreDll, Path.Combine(binDir, CoreAssemblyFileName), copiedFiles);

                var sourceRuntimes = !string.IsNullOrWhiteSpace(nativeAssetsDir)
                    ? nativeAssetsDir!
                    : Path.Combine(connectorBuildDir!, "runtimes");
                if (Directory.Exists(sourceRuntimes))
                {
                    CopyRuntimesTree(sourceRuntimes, Path.Combine(binDir, "runtimes"), copiedFiles);
                }

                foreach (var directNative in Directory.GetFiles(connectorBuildDir!)
                             .Where(IsNativeFfiBinary))
                {
                    CopyFile(directNative, Path.Combine(binDir, Path.GetFileName(directNative)), copiedFiles);
                }

                PatchExtensionsJson(Path.Combine(binDir, "extensions.json"), typeName);
            }

            return new BundlePatchResult(
                BundleDirectory: fullBundleDir,
                BinDirectories: binDirs,
                RegisteredTypeName: typeName,
                CopiedFiles: copiedFiles);
        }
        finally
        {
            if (tempExtractDir is not null && Directory.Exists(tempExtractDir))
            {
                try
                {
                    Directory.Delete(tempExtractDir, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    public static bool Unregister(string bundleVersionDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleVersionDirectory);
        var binDirs = ResolveBundleBinDirectories(Path.GetFullPath(bundleVersionDirectory));
        var modified = false;

        foreach (var binDir in binDirs)
        {
            var extJsonPath = Path.Combine(binDir, "extensions.json");
            if (RemoveFromExtensionsJson(extJsonPath))
            {
                modified = true;
            }

            foreach (var file in new[] { ConnectorAssemblyFileName, CoreAssemblyFileName, "drasi_ffi.dll", "libdrasi_ffi.so", "libdrasi_ffi.dylib" })
            {
                var target = Path.Combine(binDir, file);
                if (File.Exists(target))
                {
                    File.Delete(target);
                    modified = true;
                }
            }
        }

        return modified;
    }

    public static BundleVerificationResult Verify(string bundleVersionDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleVersionDirectory);
        var fullBundleDir = Path.GetFullPath(bundleVersionDirectory);
        var binDirs = ResolveBundleBinDirectories(fullBundleDir);
        var issues = new List<string>();

        if (binDirs.Count == 0)
        {
            issues.Add($"No bin/extensions.json found in '{fullBundleDir}'.");
            return new BundleVerificationResult(false, issues);
        }

        foreach (var binDir in binDirs)
        {
            var extJson = Path.Combine(binDir, "extensions.json");
            var root = JsonNode.Parse(File.ReadAllText(extJson)) as JsonObject;
            var extensions = root?["extensions"] as JsonArray;
            var hasEntry = extensions?.Any(e =>
                string.Equals(e?["name"]?.GetValue<string>(), ExtensionEntryName, StringComparison.OrdinalIgnoreCase)) == true;
            if (!hasEntry)
            {
                issues.Add($"Missing '{ExtensionEntryName}' in '{extJson}'.");
            }

            foreach (var requiredDll in new[] { ConnectorAssemblyFileName, CoreAssemblyFileName })
            {
                var dllPath = Path.Combine(binDir, requiredDll);
                if (!File.Exists(dllPath))
                {
                    issues.Add($"Missing '{requiredDll}' in '{binDir}'.");
                }
            }

            var hasDirectNative = Directory.GetFiles(binDir).Any(IsNativeFfiBinary);
            var runtimesDir = Path.Combine(binDir, "runtimes");
            var hasRidNative = Directory.Exists(runtimesDir)
                && Directory.GetFiles(runtimesDir, "*", SearchOption.AllDirectories).Any(IsNativeFfiBinary);

            if (!hasDirectNative && !hasRidNative)
            {
                issues.Add($"Missing native drasi_ffi library in '{binDir}' or '{runtimesDir}'.");
            }
        }

        return new BundleVerificationResult(issues.Count == 0, issues);
    }

    public static string CreateSyntheticBundleSkeleton(string rootDirectory, string version = "1.194.31")
    {
        var bundleVerDir = Path.Combine(rootDirectory, BundleId, version);
        var binDir = Path.Combine(bundleVerDir, "bin");
        Directory.CreateDirectory(binDir);
        File.WriteAllText(
            Path.Combine(binDir, "extensions.json"),
            """
            {
              "extensions": [
                {
                  "name": "workflow",
                  "typeName": "Microsoft.Azure.Workflows.WebJobs.Extensions.Initialization.WorkflowExtensionStartup, Microsoft.Azure.Workflows.WebJobs.Extensions, Version=1.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35"
                }
              ]
            }
            """);
        return bundleVerDir;
    }

    private static List<string> ResolveBundleBinDirectories(string bundleVersionDirectory)
    {
        var list = new List<string>();
        foreach (var sub in new[] { "bin", "bin_v3", Path.Combine("DotNetIsolated", "bin") })
        {
            var candidate = Path.Combine(bundleVersionDirectory, sub);
            if (File.Exists(Path.Combine(candidate, "extensions.json")))
            {
                list.Add(candidate);
            }
        }

        return list;
    }

    private static void PatchExtensionsJson(string extensionsJsonPath, string startupTypeName)
    {
        var backupPath = extensionsJsonPath + ".drasi.bak";
        if (!File.Exists(backupPath))
        {
            File.Copy(extensionsJsonPath, backupPath, overwrite: false);
        }

        var root = JsonNode.Parse(File.ReadAllText(extensionsJsonPath)) as JsonObject
            ?? new JsonObject();
        if (root["extensions"] is not JsonArray extensions)
        {
            extensions = [];
            root["extensions"] = extensions;
        }

        JsonObject? existing = null;
        foreach (var item in extensions)
        {
            if (item is JsonObject obj
                && string.Equals(obj["name"]?.GetValue<string>(), ExtensionEntryName, StringComparison.OrdinalIgnoreCase))
            {
                existing = obj;
                break;
            }
        }

        if (existing is not null)
        {
            existing["typeName"] = startupTypeName;
        }
        else
        {
            extensions.Add(new JsonObject
            {
                ["name"] = ExtensionEntryName,
                ["typeName"] = startupTypeName,
            });
        }

        File.WriteAllText(extensionsJsonPath, root.ToJsonString(PrettyJson) + Environment.NewLine);
    }

    private static bool RemoveFromExtensionsJson(string extensionsJsonPath)
    {
        if (!File.Exists(extensionsJsonPath))
        {
            return false;
        }

        var root = JsonNode.Parse(File.ReadAllText(extensionsJsonPath)) as JsonObject;
        if (root?["extensions"] is not JsonArray extensions)
        {
            return false;
        }

        var removed = false;
        for (var i = extensions.Count - 1; i >= 0; i--)
        {
            if (extensions[i] is JsonObject obj
                && string.Equals(obj["name"]?.GetValue<string>(), ExtensionEntryName, StringComparison.OrdinalIgnoreCase))
            {
                extensions.RemoveAt(i);
                removed = true;
            }
        }

        if (removed)
        {
            File.WriteAllText(extensionsJsonPath, root.ToJsonString(PrettyJson) + Environment.NewLine);
        }

        return removed;
    }

    private static void ExtractPackagesToStage(string nupkgDir, string stageDir)
    {
        var libDir = Path.Combine(stageDir, "lib");
        var runtimesDir = Path.Combine(stageDir, "runtimes");
        Directory.CreateDirectory(libDir);

        var nupkgs = Directory.GetFiles(nupkgDir, "*.nupkg", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (nupkgs.Count == 0)
        {
            throw new FileNotFoundException($"No .nupkg files found in '{nupkgDir}'.");
        }

        foreach (var pkg in nupkgs)
        {
            using var archive = ZipFile.OpenRead(pkg);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                var norm = entry.FullName.Replace('\\', '/');
                if (norm.StartsWith("lib/net8.0/", StringComparison.OrdinalIgnoreCase)
                    && norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    var dest = ResolveContainedPath(libDir, entry.Name, entry.FullName);
                    entry.ExtractToFile(dest, overwrite: true);
                }
                else if (norm.StartsWith("runtimes/", StringComparison.OrdinalIgnoreCase))
                {
                    var relative = norm["runtimes/".Length..];
                    var dest = ResolveContainedPath(
                        runtimesDir,
                        relative.Replace('/', Path.DirectorySeparatorChar),
                        entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }
        }
    }

    private static string ResolveContainedPath(string rootDirectory, string relativePath, string entryFullName)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var fullRootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var fullDest = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullDest.StartsWith(fullRootWithSep, comparison))
        {
            throw new InvalidOperationException(
                $"Package entry '{entryFullName}' resolves outside the staging directory '{fullRoot}'.");
        }

        return fullDest;
    }

    private static void CopyRuntimesTree(string sourceRuntimes, string destRuntimes, List<string> copied)
    {
        foreach (var file in Directory.GetFiles(sourceRuntimes, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceRuntimes, file);
            var target = Path.Combine(destRuntimes, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyFile(file, target, copied);
        }
    }

    private static void CopyFile(string source, string destination, List<string> copied)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        copied.Add(destination);
    }

    private static bool IsNativeFfiBinary(string path)
    {
        var name = Path.GetFileName(path);
        return string.Equals(name, "drasi_ffi.dll", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "libdrasi_ffi.so", StringComparison.Ordinal)
            || string.Equals(name, "libdrasi_ffi.dylib", StringComparison.Ordinal);
    }

    private static Version ParseVersionOrZero(string folderName) =>
        Version.TryParse(folderName.Split('-')[0], out var parsed) ? parsed : new Version(0, 0, 0);
}

public sealed record BundlePatchResult(
    string BundleDirectory,
    IReadOnlyList<string> BinDirectories,
    string RegisteredTypeName,
    IReadOnlyList<string> CopiedFiles);

public sealed record BundleVerificationResult(
    bool IsValid,
    IReadOnlyList<string> Issues);
