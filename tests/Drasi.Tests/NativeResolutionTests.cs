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
using Xunit;

namespace Drasi.Tests;

public sealed class NativeResolutionTests
{
    [Fact]
    public void CandidatePathsIncludeEnvOverrideAndExtensionBundleAssemblyLocations()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "drasi-native-probe-" + Guid.NewGuid().ToString("N"));
        var hostBaseDir = Path.Combine(tempRoot, "functions-host");
        var bundleRoot = Path.Combine(tempRoot, "ExtensionBundles", "1.194.31");
        var bundleBin = Path.Combine(bundleRoot, "bin");
        var envDir = Path.Combine(tempRoot, "custom-native");

        var candidates = Native.CandidatePaths(
            "libdrasi_ffi.so",
            envOverride: envDir,
            baseDirectory: hostBaseDir,
            assemblyDirectory: bundleBin).ToList();

        Assert.Contains(Path.Combine(envDir, "libdrasi_ffi.so"), candidates);
        Assert.Contains(Path.Combine(hostBaseDir, "libdrasi_ffi.so"), candidates);
        Assert.Contains(Path.Combine(bundleBin, "libdrasi_ffi.so"), candidates);
        Assert.Contains(candidates, c => c.StartsWith(Path.Combine(bundleBin, "runtimes"), StringComparison.Ordinal));
        Assert.Contains(candidates, c => c.StartsWith(Path.Combine(bundleRoot, "runtimes"), StringComparison.Ordinal));
    }

    [Fact]
    public void CandidatePathsYieldDirectFileOverrideFirst()
    {
        var directFile = Path.Combine(Path.GetTempPath(), "explicit", "drasi_ffi.dll");
        var first = Native.CandidatePaths(
            "drasi_ffi.dll",
            envOverride: directFile,
            baseDirectory: AppContext.BaseDirectory,
            assemblyDirectory: AppContext.BaseDirectory).First();

        Assert.Equal(directFile, first);
    }
}
