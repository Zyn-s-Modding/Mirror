using CUE4Parse.UE4.Versions;
using Mirror.Plugins.Interfaces;
using Mirror.Resources.Framework.Base;
using Mirror.Resources.Platform;

namespace Mirror.Plugins.EpicGames.Detection;

public interface IEpicGamesDetection : IGameDetectionPlugin
{
    public static BaseProfile? DetectGame(string appName, string pakPath, EGame version, string gameId)
    {
        var relativePath = pakPath.TrimStart('\\', '/').Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        return (from install in EpicInstallations.Read()
                where install.AppName.Equals(appName, StringComparison.OrdinalIgnoreCase)
                let fullPath = Path.Combine(install.InstallLocation, relativePath)
                where Directory.Exists(fullPath)
                select new BaseProfile
                {
                    Name = appName,
                    ArchiveDirectory = fullPath,
                    Version = version,
                    AutoDetectedGameId = gameId
                }).FirstOrDefault();
    }
}
