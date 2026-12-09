using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using CUE4Parse.FileProvider;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.UObject;

using Microsoft.AspNetCore.Mvc;

using Newtonsoft.Json.Linq;

using Serilog;
using Mirror.Resources.Framework.Base;

namespace Mirror.Cloud.Controllers;

public partial class CloudApiController
{
    /* Per provider: which materials call each of the game's own functions, and each function as reversed
     * from them. Both are worked out once, the first time a material or function needs them. */
    private sealed class GameFunctionState
    {
        public Dictionary<string, List<string>>? Callers;
        public readonly ConcurrentDictionary<string, Lazy<ReversedFunction?>> Reversed = new(StringComparer.OrdinalIgnoreCase);
        public readonly object Sync = new();
    }

    private static readonly ConditionalWeakTable<IFileProvider, GameFunctionState> GameFunctionStates = new();

    private static GameFunctionState GameFunctionStateFor(IFileProvider provider) => GameFunctionStates.GetValue(provider, _ => new GameFunctionState());

    /* The game's package for a /Game path, as the provider names it */
    private static string ProviderPath(IFileProvider provider, string mounted)
        => mounted.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase) ? $"{provider.ProjectName}/Content/{mounted["/Game/".Length..]}" : mounted.TrimStart('/');

    private static string MountedPath(IFileProvider provider, string providerPath)
        => MaterialFunctionLibrary.MountedPath(MaterialFunctionLibrary.PackagePath(providerPath));

    /* Every game function a material lists, by the number of times it does: from the cached
     * expression data where there is one, and from the material's own list before 4.25 */
    private static Dictionary<string, int> ListedGameFunctions(UMaterialInterface material)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var cached = material.CachedExpressionData ?? MaterialGraphEmitter.BaseMaterial(material)?.CachedExpressionData;
        FStructFallback[]? infos = null;
        cached?.TryGetValue(out infos, "FunctionInfos");
        if (infos == null) MaterialGraphEmitter.BaseMaterial(material)?.TryGetValue(out infos, "MaterialFunctionInfos");
        if (infos == null) return counts;
        foreach (var info in infos)
        {
            if (!info.TryGetValue(out FPackageIndex function, "Function") || function.ResolvedObject?.GetPathName() is not { } path) continue;
            path = MaterialFunctionLibrary.PackagePath(path);
            if (!path.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)) continue;
            counts[path] = (counts.TryGetValue(path, out var c) ? c : 0) + 1;
        }
        return counts;
    }

    /* Which materials call each game function, read from the import tables. The asset registry narrows
     * the packages read to the materials when the game ships one. */
    private static Dictionary<string, List<string>> GameFunctionCallers(IFileProvider provider)
    {
        var state = GameFunctionStateFor(provider);
        lock (state.Sync)
        {
            if (state.Callers != null) return state.Callers;

            var materials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, file) in provider.Files)
            {
                if (!path.EndsWith("AssetRegistry.bin", StringComparison.OrdinalIgnoreCase) || path.Contains("Editor", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var registry = new FAssetRegistryState(file.CreateReader());
                    foreach (var asset in registry.PreallocatedAssetDataBuffers)
                        if (asset.AssetClass.Text is "Material") materials.Add(asset.PackageName.Text);
                }
                catch (Exception e)
                {
                    Log.Warning("[Mirror.Cloud]: Could not read {Path} for material callers: {Message}", path, e.Message);
                }
            }

            var callers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var content = provider.ProjectName + "/Content/";
            foreach (var path in provider.Files.Keys)
            {
                if (!path.StartsWith(content, StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) continue;
                var package = path[..^".uasset".Length];
                if (materials.Count > 0 && !materials.Contains("/Game/" + package[content.Length..])) continue;
                try
                {
                    if (!provider.TryLoadPackage(package, out var loaded) || loaded is not Package legacy) continue;
                    foreach (var import in legacy.ImportMap)
                    {
                        if (import.ClassName.Text != "MaterialFunction" || !import.OuterIndex.IsImport) continue;
                        var outer = legacy.ImportMap[-import.OuterIndex.Index - 1].ObjectName.Text;
                        if (!outer.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!callers.TryGetValue(outer, out var list)) callers[outer] = list = [];
                        if (!list.Contains(package)) list.Add(package);
                    }
                }
                catch
                {
                    /* A package that does not read is not one that calls anything */
                }
            }

            state.Callers = callers;
            return callers;
        }
    }

    private ReversedFunction? ReverseGameFunction(BaseProvider provider, string mounted)
    {
        var state = GameFunctionStateFor(provider);
        return state.Reversed.GetOrAdd(mounted, path => new Lazy<ReversedFunction?>(() =>
        {
            try { return ReverseGameFunctionNow(provider, path); }
            catch (Exception e)
            {
                Log.Warning("[Mirror.Cloud]: Could not reverse {Path}: {Message}", path, e.Message);
                return null;
            }
        })).Value;
    }

    private ReversedFunction? ReverseGameFunctionNow(BaseProvider provider, string mounted)
    {
        if (!provider.TryLoadPackage(ProviderPath(provider, mounted), out var package)) return null;

        var expressionCount = 0;
        var survivingCalls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var survivingTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lazy in package.ExportsLazy)
        {
            var export = lazy.Value;
            if (export is UMaterialFunction function && function.TryGetValue(out FPackageIndex[] expressions, "FunctionExpressions"))
                expressionCount = expressions.Length;
            else if (export.ExportType == "MaterialExpressionMaterialFunctionCall"
                     && export.TryGetValue(out FPackageIndex called, "MaterialFunction") && called.ResolvedObject?.GetPathName() is { } calledPath)
                survivingCalls.Add(MaterialFunctionLibrary.PackagePath(calledPath));
            else if (export.ExportType.StartsWith("MaterialExpressionTextureSample")
                     && export.TryGetValue(out FPackageIndex texture, "Texture") && texture.ResolvedObject is { } resolved)
                survivingTextures.Add(resolved.Name.Text);
        }

        var functions = FunctionLibraryFor(provider.Versions);
        var uses = new List<FunctionUse>();
        foreach (var caller in GameFunctionCallers(provider).TryGetValue(mounted, out var list) ? list : [])
        {
            if (!provider.TryLoadPackage(caller, out var callerPackage)) continue;
            var calls = 0;
            UMaterial? material = null;
            foreach (var lazy in callerPackage.ExportsLazy)
            {
                var export = lazy.Value;
                if (export is UMaterial m) material = m;
                else if (export.ExportType == "MaterialExpressionMaterialFunctionCall"
                         && export.TryGetValue(out FPackageIndex called, "MaterialFunction") && called.ResolvedObject?.GetPathName() is { } calledPath
                         && MaterialFunctionLibrary.PackagePath(calledPath).Equals(mounted, StringComparison.OrdinalIgnoreCase))
                    calls++;
            }
            if (material == null || calls == 0) continue;

            /* Without the game's functions put back, or the function would be looked for in a graph
             * already reading it as a call */
            var graph = ReconstructGraph(provider, material, functions, null, true);
            if (graph?["exports"] is JArray exports)
                uses.Add(new FunctionUse { Material = caller, Exports = exports, Calls = calls, Cooked = MaterialFunctionReverser.CookedCalls(callerPackage, mounted) });
        }

        var reversed = MaterialFunctionReverser.Reverse(mounted, expressionCount, survivingCalls, survivingTextures, uses);
        if (reversed != null)
            Log.Information("[Mirror.Cloud]: Reversed {Path} from {Callers} caller(s): {Inputs} input(s), {Nodes} node(s)",
                mounted, uses.Count, reversed.Graph.Inputs.Count, reversed.Graph.Types.Count);
        return reversed;
    }

    private static JObject? ReconstructGraph(BaseProvider provider, UMaterial material, MaterialFunctionLibrary? functions,
        IReadOnlyDictionary<string, MaterialFunctionGraph>? gameFunctions, bool permutations)
    {
        var pins = MaterialShaderAnalyzer.Analyze(provider, material);
        if (pins is null) return null;
        var emitter = new MaterialGraphEmitter(pins, material, provider, functions, gameFunctions);
        var result = emitter.Build();
        if (permutations)
            result = MaterialPermutations.Reconstruct(provider, material, result,
                (instancePins, instance) => new MaterialGraphEmitter(instancePins, instance, provider, functions, gameFunctions).Build());
        return result;
    }

    /* The game functions a material calls, each reversed from its callers. Those that could not be are
     * left inlined, as the shaders give them. */
    private Dictionary<string, MaterialFunctionGraph>? GameFunctionsFor(BaseProvider provider, UMaterialInterface material)
    {
        Dictionary<string, MaterialFunctionGraph>? found = null;
        foreach (var path in ListedGameFunctions(material).Keys)
        {
            if (ReverseGameFunction(provider, path) is not { } reversed) continue;
            (found ??= new Dictionary<string, MaterialFunctionGraph>(StringComparer.OrdinalIgnoreCase))[path] = reversed.Graph;
        }
        return found;
    }

    [HttpGet("export/materialfunction/reconstructed")]
    public ActionResult GetReconstructedMaterialFunction(string? path)
    {
        if (!IsBaseProfileReady || MainProfile is null) return NotInitializedResponse;

        if (string.IsNullOrWhiteSpace(path)) return BadRequest(new
        {
            errorCode = "cloud.materialfunction.no_path",
            errorMessage = "No asset supplied",
            numericErrorCode = 1005
        });

        path = MainProfile.Provider.NormalizePath(path.SubstringBeforeDot());

        var profile = BuildForPath(path, out var routeError, out var found);
        if (routeError is not null) return routeError;
        if (profile is null || !found) return NotFoundResponse;

        var mounted = MountedPath(profile.Provider, path);
        ReversedFunction? reversed;
        try
        {
            reversed = ReverseGameFunction(profile.Provider, mounted);
        }
        catch (Exception e)
        {
            return StatusCode(500, new
            {
                errorCode = "cloud.materialfunction.reverse_failed",
                errorMessage = e.Message,
                numericErrorCode = 1502
            });
        }

        if (reversed is null) return UnprocessableEntity(new
        {
            errorCode = "cloud.materialfunction.no_callers",
            errorMessage = "The function could not be reversed from the materials calling it",
            numericErrorCode = 1423
        });

        var result = MaterialFunctionReverser.ToExports(reversed);
        result["path"] = path;
        return Content(result.ToString(Newtonsoft.Json.Formatting.None), "application/json");
    }
}

internal static class GameFunctionPathExtensions
{
    public static string SubstringBeforeDot(this string path)
    {
        var slash = path.LastIndexOf('/');
        var dot = path.IndexOf('.', slash < 0 ? 0 : slash);
        return dot < 0 ? path : path[..dot];
    }
}
