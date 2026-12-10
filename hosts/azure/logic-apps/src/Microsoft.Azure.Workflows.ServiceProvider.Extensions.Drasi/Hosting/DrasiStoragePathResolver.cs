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

namespace Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.Hosting;

/// <summary>
/// Resolves worker-local storage directories for <c>rocksdb</c>, <c>redb</c>,
/// WAL files, and copied plugin shared libraries so Drasi never holds
/// exclusive file locks or <c>LoadLibrary</c> handles on Azure Files (SMB)
/// under <c>%HOME%/site/wwwroot</c>.
/// </summary>
public sealed class DrasiStoragePathResolver
{
    private readonly string? _rootOverride;
    private readonly string? _appRootOverride;

    public DrasiStoragePathResolver(string? rootOverride = null, string? appRootOverride = null)
    {
        _rootOverride = rootOverride;
        _appRootOverride = appRootOverride;
    }

    public string ResolveEngineWorkDirectory(string engineId, string? explicitStorageRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineId);

        var baseRoot = !string.IsNullOrWhiteSpace(explicitStorageRoot) && !LooksLikeAzureFilesMount(explicitStorageRoot)
            ? explicitStorageRoot!
            : !string.IsNullOrWhiteSpace(_rootOverride)
                ? _rootOverride!
                : GetDefaultLocalTempRoot();

        var siteName = SanitizeSegment(
            Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME")
            ?? Environment.GetEnvironmentVariable("CONTAINER_APP_NAME")
            ?? "local");
        var safeEngineId = SanitizeSegment(engineId);
        var combined = Path.GetFullPath(Path.Combine(baseRoot, $"{siteName}-{safeEngineId}"));
        Directory.CreateDirectory(combined);
        return combined;
    }

    public DrasiLocalStorePaths ResolveStorePaths(string engineId, string? explicitStorageRoot = null)
    {
        var engineDir = ResolveEngineWorkDirectory(engineId, explicitStorageRoot);
        var indexDir = Path.Combine(engineDir, "index");
        var walDir = Path.Combine(engineDir, "wal");
        var pluginsDir = Path.Combine(engineDir, "plugins");
        Directory.CreateDirectory(indexDir);
        Directory.CreateDirectory(walDir);
        Directory.CreateDirectory(pluginsDir);

        return new DrasiLocalStorePaths(
            EngineDirectory: engineDir,
            StateStoreFilePath: Path.Combine(engineDir, "state.redb"),
            IndexStoreDirectoryPath: indexDir,
            WalDirectoryPath: walDir,
            StagedPluginsDirectoryPath: pluginsDir);
    }

    public string ResolveApplicationFilePath(string relativeOrAbsolutePath, string? workflowAppLocation = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeOrAbsolutePath);
        if (Path.IsPathRooted(relativeOrAbsolutePath))
        {
            return Path.GetFullPath(relativeOrAbsolutePath);
        }

        foreach (var candidateRoot in GetApplicationRoots(workflowAppLocation))
        {
            var candidate = Path.GetFullPath(Path.Combine(candidateRoot, relativeOrAbsolutePath));
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        var fallbackRoot = GetApplicationRoots(workflowAppLocation).FirstOrDefault() ?? Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(fallbackRoot, relativeOrAbsolutePath));
    }

    /// <summary>
    /// Copies plugin cdylibs and optional <c>drasi-plugins.lock</c> from a source
    /// directory (such as <c>%HOME%/site/wwwroot/plugins</c>) into the worker-local
    /// SSD directory so <c>LoadLibrary</c> / <c>dlopen</c> never locks files on SMB.
    /// </summary>
    public string StagePluginsToLocalTemp(string sourcePluginsDir, string engineId, string? explicitStorageRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePluginsDir);
        var resolvedSource = ResolveApplicationFilePath(sourcePluginsDir);
        var storePaths = ResolveStorePaths(engineId, explicitStorageRoot);
        if (!Directory.Exists(resolvedSource))
        {
            return storePaths.StagedPluginsDirectoryPath;
        }

        if (PathsEqual(resolvedSource, storePaths.StagedPluginsDirectoryPath))
        {
            return storePaths.StagedPluginsDirectoryPath;
        }

        foreach (var file in Directory.GetFiles(resolvedSource))
        {
            var name = Path.GetFileName(file);
            var ext = Path.GetExtension(name);
            var isPluginArtifact =
                string.Equals(name, "plugins.lock", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "drasi-plugins.lock", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".so", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".dylib", StringComparison.OrdinalIgnoreCase);
            if (!isPluginArtifact)
            {
                continue;
            }

            var destination = Path.Combine(storePaths.StagedPluginsDirectoryPath, name);
            CopyIfNewerOrDifferentSize(file, destination);
        }

        return storePaths.StagedPluginsDirectoryPath;
    }

    public static bool LooksLikeAzureFilesMount(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        var home = Environment.GetEnvironmentVariable("HOME");
        var hasWebsiteInstance = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID"));
        if (!hasWebsiteInstance)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(home))
        {
            var wwwroot = Path.GetFullPath(Path.Combine(home, "site", "wwwroot"));
            if (full.StartsWith(wwwroot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return true;
            }
        }

        return full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase)
            || full.StartsWith("/home/site/", StringComparison.Ordinal);
    }

    private IEnumerable<string> GetApplicationRoots(string? workflowAppLocation)
    {
        if (!string.IsNullOrWhiteSpace(workflowAppLocation))
        {
            yield return workflowAppLocation!;
        }

        if (!string.IsNullOrWhiteSpace(_appRootOverride))
        {
            yield return _appRootOverride!;
        }

        var projectDir = Environment.GetEnvironmentVariable("ProjectDirectoryPath")
            ?? Environment.GetEnvironmentVariable("AzureWebJobsScriptRoot");
        if (!string.IsNullOrWhiteSpace(projectDir))
        {
            yield return projectDir!;
        }

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            var siteRoot = Path.Combine(home, "site", "wwwroot");
            if (Directory.Exists(siteRoot))
            {
                yield return siteRoot;
            }
        }

        yield return Directory.GetCurrentDirectory();
        yield return AppContext.BaseDirectory;
    }

    private static string GetDefaultLocalTempRoot()
    {
        var envRoot = Environment.GetEnvironmentVariable("DRASI_LOCAL_STORAGE_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot) && !LooksLikeAzureFilesMount(envRoot))
        {
            return envRoot;
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "Temp", "drasi");
            }
        }

        return Path.Combine(Path.GetTempPath(), "drasi");
    }

    private static void CopyIfNewerOrDifferentSize(string source, string destination)
    {
        var srcInfo = new FileInfo(source);
        var dstInfo = new FileInfo(destination);
        if (dstInfo.Exists
            && dstInfo.Length == srcInfo.Length
            && dstInfo.LastWriteTimeUtc >= srcInfo.LastWriteTimeUtc)
        {
            return;
        }

        File.Copy(source, destination, overwrite: true);
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }

    public static string SanitizeSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "default";
        }

        Span<char> buffer = stackalloc char[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            buffer[i] = char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }

        return new string(buffer);
    }
}

public sealed record DrasiLocalStorePaths(
    string EngineDirectory,
    string StateStoreFilePath,
    string IndexStoreDirectoryPath,
    string WalDirectoryPath,
    string StagedPluginsDirectoryPath);
