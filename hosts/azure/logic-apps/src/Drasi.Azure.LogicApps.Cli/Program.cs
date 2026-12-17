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

using Drasi.Azure.LogicApps.Cli;

return CliRunner.Run(args);

namespace Drasi.Azure.LogicApps.Cli
{
    public static class CliRunner
    {
        public static int Run(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                PrintHelp();
                return 0;
            }

            var command = args[0].ToLowerInvariant();
            var options = ParseOptions(args.Skip(1).ToArray());

            try
            {
                switch (command)
                {
                    case "register-bundle":
                    {
                        var bundleDir = ResolveTargetBundleDir(options);
                        var result = ExtensionBundlePatcher.Register(
                            bundleVersionDirectory: bundleDir,
                            connectorBuildDir: options.GetValueOrDefault("connector-dir"),
                            nativeAssetsDir: options.GetValueOrDefault("native-dir"),
                            nupkgDirectory: options.GetValueOrDefault("nupkg-dir"));

                        Console.WriteLine($"Registered '{ExtensionBundlePatcher.ExtensionEntryName}' in {result.BundleDirectory}");
                        Console.WriteLine($"  Startup: {result.RegisteredTypeName}");
                        Console.WriteLine($"  Copied {result.CopiedFiles.Count} file(s).");

                        if (options.ContainsKey("verify"))
                        {
                            var check = ExtensionBundlePatcher.Verify(bundleDir);
                            if (!check.IsValid)
                            {
                                foreach (var issue in check.Issues)
                                {
                                    Console.Error.WriteLine($"Verification error: {issue}");
                                }

                                return 1;
                            }

                            Console.WriteLine("Bundle verification passed.");
                        }

                        return 0;
                    }

                    case "unregister-bundle":
                    {
                        var bundleDir = ResolveTargetBundleDir(options);
                        var changed = ExtensionBundlePatcher.Unregister(bundleDir);
                        Console.WriteLine(changed
                            ? $"Removed '{ExtensionBundlePatcher.ExtensionEntryName}' from {bundleDir}"
                            : $"'{ExtensionBundlePatcher.ExtensionEntryName}' was not present in {bundleDir}");
                        return 0;
                    }

                    case "verify-bundle":
                    {
                        var bundleDir = ResolveTargetBundleDir(options);
                        var check = ExtensionBundlePatcher.Verify(bundleDir);
                        if (!check.IsValid)
                        {
                            foreach (var issue in check.Issues)
                            {
                                Console.Error.WriteLine($"Verification failed: {issue}");
                            }

                            return 1;
                        }

                        Console.WriteLine($"Verified Drasi bundle registration at {bundleDir}");
                        return 0;
                    }

                    case "extract-zip":
                    {
                        var zipPath = options.GetValueOrDefault("zip")
                            ?? throw new ArgumentException("--zip <path> is required for extract-zip.");
                        var destDir = options.GetValueOrDefault("dest")
                            ?? throw new ArgumentException("--dest <dir> is required for extract-zip.");
                        Directory.CreateDirectory(destDir);
                        System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, destDir, overwriteFiles: true);
                        Console.WriteLine($"Extracted '{zipPath}' to '{destDir}'.");
                        return 0;
                    }

                    default:
                        Console.Error.WriteLine($"Unknown command '{command}'.");
                        PrintHelp();
                        return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        }

        private static string ResolveTargetBundleDir(Dictionary<string, string> options)
        {
            if (options.TryGetValue("bundle-dir", out var exactDir) && !string.IsNullOrWhiteSpace(exactDir))
            {
                return exactDir;
            }

            if (options.TryGetValue("bundle-root", out var rootDir) && !string.IsNullOrWhiteSpace(rootDir))
            {
                if (options.ContainsKey("init-skeleton"))
                {
                    return ExtensionBundlePatcher.CreateSyntheticBundleSkeleton(rootDir);
                }

                return ExtensionBundlePatcher.DiscoverLatestBundleDirectory(rootDir);
            }

            return ExtensionBundlePatcher.DiscoverLatestBundleDirectory();
        }

        private static Dictionary<string, string> ParseOptions(string[] rawArgs)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rawArgs.Length; i++)
            {
                var arg = rawArgs[i];
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    continue;
                }

                var key = arg[2..];
                if (i + 1 < rawArgs.Length && !rawArgs[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    dict[key] = rawArgs[++i];
                }
                else
                {
                    dict[key] = "true";
                }
            }

            return dict;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(
                """
                Usage: dotnet-drasi-logicapps <command> [options]

                Commands:
                  register-bundle     Patch ExtensionBundle.Workflows bin/extensions.json and copy Drasi managed + native assets
                  unregister-bundle   Remove Drasi registration and binaries from ExtensionBundle.Workflows
                  verify-bundle       Verify Drasi connector registration and native library presence in ExtensionBundle.Workflows
                  extract-zip         Extract a bundle archive (--zip <file> --dest <dir>)

                Options:
                  --bundle-dir <dir>      Exact ExtensionBundle.Workflows/<version> directory
                  --bundle-root <dir>     Root ExtensionBundles directory to discover latest version from
                  --init-skeleton         Create a synthetic bundle skeleton under --bundle-root if empty (for CI/testing)
                  --connector-dir <dir>   Build output directory containing Microsoft.Azure.Workflows.ServiceProvider.Extensions.Drasi.dll
                  --native-dir <dir>      Optional runtimes/ directory containing <rid>/native/{drasi_ffi.dll,libdrasi_ffi.so,libdrasi_ffi.dylib}
                  --nupkg-dir <dir>       Directory containing packed Drasi + connector .nupkg files
                  --verify                Verify bundle registration immediately after register-bundle
                """);
        }
    }
}
