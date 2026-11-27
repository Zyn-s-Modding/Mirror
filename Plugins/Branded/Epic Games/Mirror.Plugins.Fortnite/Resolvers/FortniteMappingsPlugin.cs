using System.Text.RegularExpressions;

using Serilog;

using Mirror.Plugins.Interfaces;
using Mirror.Plugins.Resolvers;
using Mirror.Resources.Framework.Base;

namespace Mirror.Plugins.Fortnite.Resolvers;

/* The mappings for Fortnite's current build, from UEDB.
 *
 * Asked by a detected Fortnite profile, and by one made by hand that points at a Fortnite install,
 * so every Fortnite profile is offered them whether or not it was detected. A profile with its own
 * mappings (an override, or the ones the archive resolver found for its version) keeps those. */
public sealed class FortniteMappingsPlugin : IOnlineMappingsPlugin, IGameIdPlugin
{
    public string Name => "Fortnite Mappings";
    public string GameId => "Fortnite";

    public bool DoesCharacteristicsMatch(BaseProfile profile) =>
        !string.IsNullOrEmpty(profile.ArchiveDirectory) && profile.ArchiveDirectory.Contains("Fortnite", StringComparison.OrdinalIgnoreCase);

    public async Task<string?> FetchMappingsAsync(BaseProfile profile, CancellationToken cancellationToken = default)
    {
        try
        {
            var mapping = await Globals.API.FetchMappingAsync(token: cancellationToken);

            if (mapping is { LocalPath: { } localPath } && File.Exists(localPath)) return localPath;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.Warning($"{Name}: failed to fetch online mappings {exception.Message}");
        }

        return NewestDownloaded();
    }

    /* Newest by the build it came from, not by when the file landed here.
     *
     * A folder of these is usually fetched in one go, so every file carries the same creation time
     * and picking the greatest of those picks whichever the disk happened to hand back first. That
     * is a mappings file from some older build read against today's packages, and a class that has
     * gained a property since counts one short from that property onwards: every number after it
     * lands on the entry before the one it meant, quietly, for every asset of every type that uses
     * the class.
     *
     * The name carries the changelist it was taken at, and a changelist only goes up. Where a name
     * does not say, the file's own time is all there is to go on. */
    private static string? NewestDownloaded()
    {
        var folder = Resources.Globals.UEDBMappingsFolder;
        if (!folder.Exists) return null;

        return folder.GetFiles("*.usmap")
            .OrderByDescending(ChangelistOf)
            .ThenByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.CreationTimeUtc)
            .FirstOrDefault()?
            .FullName;
    }

    /* The changelist a mappings file is named for, which is the build it was taken from */
    private static long ChangelistOf(FileSystemInfo file)
    {
        var found = Regex.Match(file.Name, @"CL-(\d+)");

        return found.Success && long.TryParse(found.Groups[1].Value, out var changelist) ? changelist : -1;
    }
}
