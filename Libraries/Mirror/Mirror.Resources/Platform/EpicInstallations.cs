using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Serilog;

namespace Mirror.Resources.Platform;

public static class EpicInstallations
{
    public sealed record Installation(string AppName, string InstallLocation);

    public static IEnumerable<Installation> Read()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var paths = OperatingSystem.IsMacOS()
            ? new[]
            {
                Path.Combine(home, "Library", "Application Support", "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat"),
                "/Users/Shared/Epic/UnrealEngineLauncher/LauncherInstalled.dat",
                "/Users/Shared/Epic Games/UnrealEngineLauncher/LauncherInstalled.dat"
            }
            : new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat") };

        var allPaths = OperatingSystem.IsWindows()
            ? paths.Concat(DriveInfo.GetDrives().Select(drive => Path.Combine(drive.Name, "ProgramData", "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat")))
            : paths;
        return allPaths.Distinct().Where(File.Exists).SelectMany(ReadFile)
            .DistinctBy(install => install.InstallLocation);
    }

    private static IEnumerable<Installation> ReadFile(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("InstallationList", out var list)) return [];
            var result = new List<Installation>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.TryGetProperty("AppName", out var app) && item.TryGetProperty("InstallLocation", out var location)
                    && app.GetString() is { } name && location.GetString() is { } folder)
                    result.Add(new Installation(name, folder));
            }
            return result;
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Could not read Epic installation manifest {Path}", path);
            return [];
        }
    }
}
