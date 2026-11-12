using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Mirror.API.Models.GitHub.Responses;

namespace Mirror.Models;

public static class UpdatePackage
{
    public static GitHubReleaseAsset? SelectAsset(IEnumerable<GitHubReleaseAsset> assets, bool macOS, Architecture architecture)
    {
        var candidates = assets.Where(asset => !string.IsNullOrWhiteSpace(asset.Name)).ToArray();
        if (macOS)
        {
            var arch = architecture == Architecture.Arm64 ? new[] { "arm64", "aarch64" } : new[] { "x64", "x86_64", "amd64" };
            return candidates.Where(asset => IsMac(asset.Name) && IsMacPackage(asset.Name))
                .Where(asset => arch.Any(token => asset.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
                                || asset.Name.Contains("universal", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(asset => arch.Any(token => asset.Name.Contains(token, StringComparison.OrdinalIgnoreCase)))
                .ThenByDescending(asset => asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
        }
        // Retain legacy untagged Windows release archives, but never select a Mac/Linux package.
        return candidates.FirstOrDefault(asset => asset.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase) && asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(asset => !IsMac(asset.Name) && !asset.Name.Contains("linux", StringComparison.OrdinalIgnoreCase)
                && !asset.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase)
                && asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsMac(string name) => name.Contains("osx", StringComparison.OrdinalIgnoreCase) || name.Contains("mac", StringComparison.OrdinalIgnoreCase);
    private static bool IsMacPackage(string name) => new[] { ".zip", ".tar.gz", ".dmg", ".pkg" }.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
}
