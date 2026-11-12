using System;
using System.IO;
using System.Linq;
using Mirror.Resources.Platform;

using Microsoft.Win32;

namespace Mirror.Models.Plugins;

/* Turns a project's EngineAssociation into the engine on disk, the same two places
 * UnrealVersionSelector looks: launcher installs under EpicGames, source builds
 * under the per-user Builds key keyed by a generated identifier */
public static class UnrealEngineInstall
{
    public static string BuildScriptName => OperatingSystem.IsMacOS() ? "Build.sh" : "Build.bat";
    public static string BuildPlatform => OperatingSystem.IsMacOS() ? "Mac" : "Win64";
    public static bool IsSourceBuild(string? association)
        => !string.IsNullOrWhiteSpace(association) && Guid.TryParse(association.Trim('{', '}'), out _);

    public static string? ResolveDirectory(string? association)
    {
        if (string.IsNullOrWhiteSpace(association)) return null;

        var directory = IsSourceBuild(association)
            ? ResolveSourceBuild(association)
            : ResolveLauncherBuild(association);

        return Directory.Exists(directory) ? directory : null;
    }

    /* A source build that was never registered can still be reached when the project
     * sits inside the engine tree, which is how UE lays its own projects out */
    public static string? ResolveFromProject(string? projectFolder)
    {
        if (string.IsNullOrWhiteSpace(projectFolder)) return null;

        var directory = new DirectoryInfo(projectFolder);

        while (directory is not null)
        {
            if (BatchFile(directory.FullName, BuildScriptName) is not null) return directory.FullName;

            directory = directory.Parent;
        }

        return null;
    }

    public static string? BatchFile(string? engineDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory)) return null;

        var path = OperatingSystem.IsMacOS()
            ? Path.Combine(engineDirectory, "Engine", "Build", "BatchFiles", "Mac", fileName)
            : Path.Combine(engineDirectory, "Engine", "Build", "BatchFiles", fileName);

        return File.Exists(path) ? path : null;
    }

    /* The Builds key stores identifiers braced, the .uproject may or may not */
    private static string? ResolveSourceBuild(string association)
    {
        if (OperatingSystem.IsMacOS())
        {
            var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "Epic", "UnrealEngine", "Install.ini");
            if (!File.Exists(config)) return null;
            foreach (var line in File.ReadLines(config))
            {
                var pair = line.Split('=', 2);
                if (pair.Length == 2 && pair[0].Trim().Trim('{', '}').Equals(association.Trim('{', '}'), StringComparison.OrdinalIgnoreCase))
                    return Normalize(pair[1].Trim());
            }
            return null;
        }
        if (!OperatingSystem.IsWindows()) return null;
        using var builds = Registry.CurrentUser.OpenSubKey(@"Software\Epic Games\Unreal Engine\Builds");

        if (builds is null) return null;

        var bare = association.Trim('{', '}');

        foreach (var name in builds.GetValueNames())
        {
            if (!name.Trim('{', '}').Equals(bare, StringComparison.OrdinalIgnoreCase)) continue;

            return Normalize(builds.GetValue(name) as string);
        }

        return null;
    }

    private static string? ResolveLauncherBuild(string association)
    {
        var launcher = EpicInstallations.Read().FirstOrDefault(install => install.AppName.Equals($"UE_{association}", StringComparison.OrdinalIgnoreCase));
        if (launcher is not null && Directory.Exists(launcher.InstallLocation)) return Normalize(launcher.InstallLocation);
        if (OperatingSystem.IsMacOS())
        {
            string[] candidates = [$"/Users/Shared/Epic Games/UE_{association}", $"/Users/Shared/UnrealEngine/{association}", $"/Users/Shared/UnrealEngine/UE_{association}"];
            return candidates.FirstOrDefault(path => BatchFile(path, BuildScriptName) is not null);
        }
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var key = root.OpenSubKey($@"SOFTWARE\EpicGames\Unreal Engine\{association}");

            if (key?.GetValue("InstalledDirectory") is string directory) return Normalize(directory);
        }

        return null;
    }

    private static string? Normalize(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? null
            : Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar));
}
