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
        var directory = EngineDirectory(versions.Game);
        if (directory is null) return null;
        return FunctionLibraries.GetOrAdd(directory, d => new Lazy<MaterialFunctionLibrary?>(() =>
        {
            try { return MaterialFunctionLibrary.ForEngine(d, new VersionContainer(versions.Game)); }
            catch { return null; }
        })).Value;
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
        return null;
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
