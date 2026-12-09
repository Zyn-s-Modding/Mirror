using System.Collections.Concurrent;

using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;
using CUE4Parse.UE4.Versions;
using CUE4Parse.Utils;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Win32;

using Newtonsoft.Json.Linq;

namespace Mirror.Cloud.Controllers;

public partial class CloudApiController
{
    private static readonly ConcurrentDictionary<string, string> ReconstructedMaterials = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<MaterialFunctionLibrary?>> FunctionLibraries = new(StringComparer.OrdinalIgnoreCase);

    private static MaterialFunctionLibrary? FunctionLibraryFor(VersionContainer versions)
    {
        var engines = new List<(string Directory, EGame Game)>();
        if (EngineDirectory(versions.Game) is { } directory) engines.Add((directory, versions.Game));
        if (versions.Game < EGame.GAME_UE5_0 && NearestNewerEngine(versions.Game) is { } newer
            && !engines.Any(e => e.Directory.Equals(newer.Directory, StringComparison.OrdinalIgnoreCase)))
            engines.Add(newer);
        if (engines.Count == 0) return null;
        return FunctionLibraries.GetOrAdd(string.Join("|", engines.Select(e => e.Directory)), _ => new Lazy<MaterialFunctionLibrary?>(() =>
        {
            try { return MaterialFunctionLibrary.ForEngines(engines.Select(e => (e.Directory, new VersionContainer(e.Game)))); }
            catch { return null; }
        })).Value;
    }

    /* The closest later UE4 engine installed: a game's engine functions are often a later revision
     * than the stock ones of the version it reports */
    private static (string Directory, EGame Game)? NearestNewerEngine(EGame game)
    {
        var known = KnownEngineDirectories().ToList();
        var siblings = known.Select(d => Path.GetDirectoryName(d.TrimEnd('\\', '/')))
            .Where(p => p != null && Directory.Exists(p)).SelectMany(p => Directory.GetDirectories(p!));
        (string Directory, EGame Game)? best = null;
        foreach (var directory in known.Concat(siblings).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (EngineGame(directory) is not { } other || other <= game || other >= EGame.GAME_UE5_0) continue;
            if (best == null || other < best.Value.Game) best = (directory, other);
        }
        return best;
    }

    private static EGame? EngineGame(string directory)
    {
        var file = Path.Combine(directory, "Engine", "Build", "Build.version");
        if (!System.IO.File.Exists(file) || !Directory.Exists(Path.Combine(directory, "Engine", "Content", "Functions"))) return null;
        try
        {
            var json = JObject.Parse(System.IO.File.ReadAllText(file));
            return Enum.TryParse<EGame>($"GAME_UE{(int?) json["MajorVersion"]}_{(int?) json["MinorVersion"]}", out var game) ? game : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? EngineDirectory(EGame game)
    {
        var overridden = Environment.GetEnvironmentVariable("MIRROR_ENGINE_DIR");
        if (!string.IsNullOrWhiteSpace(overridden) && Directory.Exists(overridden)) return overridden;

        var name = game.ToString();
        var marker = name.IndexOf("UE", StringComparison.Ordinal);
        if (marker < 0) return null;
        var parts = name[(marker + 2)..].Split('_');
        if (parts.Length < 2) return null;
        var version = $"{parts[0]}.{parts[1]}";

        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var key = root.OpenSubKey($@"SOFTWARE\EpicGames\Unreal Engine\{version}");
            if (key?.GetValue("InstalledDirectory") is string installed && Directory.Exists(installed)) return installed;
        }

        using var builds = Registry.CurrentUser.OpenSubKey(@"Software\Epic Games\Unreal Engine\Builds");
        if (builds?.GetValue(version) is string build && Directory.Exists(build)) return build;

        foreach (var known in KnownEngineDirectories())
        {
            var parent = Path.GetDirectoryName(known.TrimEnd('\\', '/'));
            if (parent is null) continue;
            foreach (var folder in new[] { $"UE_{version}", $"UE{version}", version })
            {
                var candidate = Path.Combine(parent, folder);
                if (Directory.Exists(Path.Combine(candidate, "Engine", "Content"))) return candidate;
            }
        }
        return null;
    }

    private static IEnumerable<string> KnownEngineDirectories()
    {
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var engines = root.OpenSubKey(@"SOFTWARE\EpicGames\Unreal Engine");
            if (engines is null) continue;
            foreach (var name in engines.GetSubKeyNames())
            {
                using var key = engines.OpenSubKey(name);
                if (key?.GetValue("InstalledDirectory") is string installed && Directory.Exists(installed)) yield return installed;
            }
        }

        using var builds = Registry.CurrentUser.OpenSubKey(@"Software\Epic Games\Unreal Engine\Builds");
        if (builds is null) yield break;
        foreach (var name in builds.GetValueNames())
            if (builds.GetValue(name) is string build && Directory.Exists(build)) yield return build;
    }

    [HttpGet("export/material/reconstructed")]
    public ActionResult GetReconstructedMaterial(string? path, bool? refresh, bool? permutations)
    {
        if (!IsBaseProfileReady || MainProfile is null) return NotInitializedResponse;

        if (string.IsNullOrWhiteSpace(path)) return BadRequest(new
        {
            errorCode = "cloud.material.no_path",
            errorMessage = "No asset supplied",
            numericErrorCode = 1005
        });

        path = MainProfile.Provider.NormalizePath(path.SubstringBefore('.'));

        var profile = BuildForPath(path, out var routeError, out var found);
        if (routeError is not null) return routeError;
        if (profile is null || !found) return NotFoundResponse;

        var key = $"{profile.GetHashCode()}:{path}:{permutations != false}";
        if (refresh != true && ReconstructedMaterials.TryGetValue(key, out var cached))
            return Content(cached, "application/json");

        if (LoadExportOfType<UMaterial>(profile.Provider, path) is not { } material) return NotFoundResponse;

        MaterialPinSet? pins;
        try
        {
            pins = MaterialShaderAnalyzer.Analyze(profile.Provider, material);
        }
        catch (Exception e)
        {
            return StatusCode(500, new
            {
                errorCode = "cloud.material.analysis_failed",
                errorMessage = e.Message,
                numericErrorCode = 1500
            });
        }

        if (pins is null) return UnprocessableEntity(new
        {
            errorCode = "cloud.material.no_shader",
            errorMessage = "The material has no base pass pixel shader that could be analyzed",
            numericErrorCode = 1422
        });

        JObject result;
        try
        {
            var functions = FunctionLibraryFor(profile.Provider.Versions);
            /* The game's own functions, cooked down to nothing, put back as calls where they could be
             * reversed from the materials calling them */
            var gameFunctions = GameFunctionsFor(profile.Provider, material);
            var emitter = new MaterialGraphEmitter(pins, material, profile.Provider, functions, gameFunctions);
            result = emitter.Build();

            /* Static switches only show the branch they take by default in the material's own shaders.
             * Each instance cooked with switches of its own has shaders showing the other branch, so the
             * graphs of all of them are merged into one with the switches put back. */
            if (permutations != false)
                result = MaterialPermutations.Reconstruct(profile.Provider, material, result,
                    (instancePins, instance) => new MaterialGraphEmitter(instancePins, instance, profile.Provider, functions, gameFunctions).Build());

            if (emitter.OpacityMaskClipValue is { } clip) result["opacityMaskClipValue"] = clip;
        }
        catch (Exception e)
        {
            return StatusCode(500, new
            {
                errorCode = "cloud.material.emit_failed",
                errorMessage = e.Message,
                numericErrorCode = 1501
            });
        }

        result["path"] = path;
        var json = result.ToString(Newtonsoft.Json.Formatting.None);
        ReconstructedMaterials[key] = json;
        return Content(json, "application/json");
    }
}
