// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public sealed record SwitchWiring(HashSet<string> True, HashSet<string> False, HashSet<string> Group);

/* Finds the compiled permutations of a material: its own, and one for every instance below it that
 * overrides a static switch and so was cooked with shaders of its own. */
public static class MaterialPermutations
{
    private static readonly ConditionalWeakTable<IFileProvider, Dictionary<string, List<string>>> Children = new();

    /* What each static switch is when nothing overrides it, from the base material's parameter list */
    public static Dictionary<string, bool> SwitchDefaults(UMaterial material)
    {
        var defaults = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (material.CachedExpressionData is not { } cached) return LegacySwitchDefaults(material, defaults);
        if (!cached.TryGetAllValues(out FStructFallback[] entries, "RuntimeEntries")) return defaults;
        var slot = (int) EMaterialParameterType.StaticSwitch;
        if (slot >= entries.Length || !entries[slot].TryGetValue(out FMaterialParameterInfo[] infos, "ParameterInfoSet")) return defaults;
        var values = cached.TryGetValue(out bool[] v, "StaticSwitchValues") ? v : [];
        for (var i = 0; i < infos.Length; i++)
            if (infos[i].Association == EMaterialParameterAssociation.GlobalParameter)
                defaults[infos[i].Name.Text] = i < values.Length && values[i];
        return defaults;
    }

    /* A 4.x cook has no cached parameter list, but keeps the switch expressions themselves in the
     * material's expression list (they are what an instance overrides), each with its default */
    private static Dictionary<string, bool> LegacySwitchDefaults(UMaterial material, Dictionary<string, bool> defaults)
    {
        FPackageIndex[] list;
        try
        {
            if (!material.TryGetValue(out list, "Expressions")) return defaults;
        }
        catch (Exception)
        {
            return defaults;
        }

        foreach (var index in list)
        {
            if (index == null || index.IsNull) continue;
            try
            {
                if (!index.TryLoad(out UObject expression)) continue;
                if (expression.ExportType is not ("MaterialExpressionStaticSwitchParameter" or "MaterialExpressionStaticBoolParameter")) continue;
                if (!expression.TryGetValue(out FName name, "ParameterName") || name.IsNone) continue;
                defaults.TryAdd(name.Text, expression.TryGetValue(out bool value, "DefaultValue") && value);
            }
            catch (Exception)
            {
                /* A switch that will not load is one fewer to split on */
            }
        }
        return defaults;
    }

    /* The parameters each switch of a 4.x cook is wired to on its true and false side, through the
     * expressions the cook keeps (parameters, switches, samples and calls, which still name what feeds them) */
    public static Dictionary<string, SwitchWiring> SwitchWiringOf(UMaterial material)
    {
        var wiring = new Dictionary<string, SwitchWiring>(StringComparer.OrdinalIgnoreCase);
        FPackageIndex[] list;
        try
        {
            if (material.CachedExpressionData != null || !material.TryGetValue(out list, "Expressions")) return wiring;
        }
        catch (Exception)
        {
            return wiring;
        }

        var nodes = new Dictionary<string, (string Type, string? Parameter, string? Group, JToken Properties)>(StringComparer.OrdinalIgnoreCase);
        foreach (var index in list)
        {
            if (index == null || index.IsNull) continue;
            try
            {
                if (!index.TryLoad(out UObject expression)) continue;
                var json = JToken.Parse(JsonConvert.SerializeObject(expression));
                var group = expression.TryGetValue(out FName g, "Group") && !g.IsNone ? g.Text : null;
                nodes[expression.Name] = (expression.ExportType, expression.TryGetValue(out FName name, "ParameterName") && !name.IsNone ? name.Text : null, group, json["Properties"] ?? new JObject());
            }
            catch (Exception)
            {
                /* An expression that will not load is a link fewer */
            }
        }

        static IEnumerable<string> Feeds(JToken token) => token.SelectTokens("..ExpressionName").Select(t => t.ToString()).Where(n => n is not ("" or "None"));

        HashSet<string> Parameters(JToken? input)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (input == null) return found;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>(Feeds(input));
            while (stack.Count > 0)
            {
                var name = stack.Pop();
                if (!seen.Add(name) || !nodes.TryGetValue(name, out var node)) continue;
                if (node.Parameter != null) found.Add(node.Parameter);
                foreach (var feed in Feeds(node.Properties)) stack.Push(feed);
            }
            return found;
        }

        HashSet<string> Grouped(string? group) => group == null ? [] : nodes.Values
            .Where(n => n.Parameter != null && n.Group == group && n.Type is not ("MaterialExpressionStaticSwitchParameter" or "MaterialExpressionStaticBoolParameter"))
            .Select(n => n.Parameter!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, node) in nodes)
        {
            if (node.Parameter == null) continue;
            if (node.Type == "MaterialExpressionStaticSwitchParameter")
            {
                wiring[node.Parameter] = new SwitchWiring(Parameters(node.Properties["A"]), Parameters(node.Properties["B"]), Grouped(node.Group));
            }
            else if (node.Type == "MaterialExpressionStaticBoolParameter")
            {
                var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (_, user) in nodes.Where(n => Feeds(n.Value.Properties).Contains(name, StringComparer.OrdinalIgnoreCase)))
                    users.UnionWith(Parameters(user.Properties));
                users.Remove(node.Parameter);
                wiring[node.Parameter] = new SwitchWiring(users, users, Grouped(node.Group));
            }
        }
        return wiring;
    }

    /* The switches a material was compiled with: the base material's defaults, overridden by each
     * instance on the way down to this one */
    public static Dictionary<string, bool> SwitchValues(UMaterialInterface material)
    {
        var chain = new List<UMaterialInstance>();
        UMaterial? root = null;
        for (UMaterialInterface? at = material; at != null && chain.Count < 32;)
        {
            if (at is UMaterial m) { root = m; break; }
            if (at is not UMaterialInstance instance) break;
            chain.Add(instance);
            at = instance.Parent?.Load<UMaterialInterface>();
        }

        var values = root != null ? SwitchDefaults(root) : new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            if (chain[i].StaticParameters?.StaticSwitchParameters is not { } switches) continue;
            foreach (var s in switches)
                if (s.ParameterInfo is { Association: EMaterialParameterAssociation.GlobalParameter } info && s.bOverride)
                    values[info.Name.Text] = s.Value;
        }
        return values;
    }

    /* Instances name their parent in the asset registry (Parent is AssetRegistrySearchable), so every
     * material's instances are found without loading a package */
    public static Dictionary<string, List<string>> InstanceIndex(IFileProvider provider)
    {
        lock (Children)
        {
            if (Children.TryGetValue(provider, out var cached)) return cached;
            var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var untagged = new List<(string Package, string ObjectPath)>();
            foreach (var (path, file) in provider.Files)
            {
                if (!path.EndsWith("AssetRegistry.bin", StringComparison.OrdinalIgnoreCase) || path.Contains("Editor", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var registry = new FAssetRegistryState(file.CreateReader());
                    foreach (var asset in registry.PreallocatedAssetDataBuffers)
                    {
                        if (asset.TagsAndValues is null || !asset.AssetClass.Text.StartsWith("MaterialInstance", StringComparison.Ordinal)) continue;
                        var parent = asset.TagsAndValues.FirstOrDefault(t => t.Key.Text == "Parent").Value;
                        if (string.IsNullOrEmpty(parent))
                        {
                            untagged.Add((asset.PackageName.Text, asset.ObjectPath));
                            continue;
                        }
                        var quote = parent.IndexOf('\'');
                        if (quote >= 0) parent = parent[(quote + 1)..].TrimEnd('\'', '"');
                        if (!index.TryGetValue(parent, out var list)) index[parent] = list = [];
                        list.Add(asset.ObjectPath);
                    }
                }
                catch (Exception)
                {
                    /* A registry this can't read only means fewer permutations */
                }
            }
            foreach (var (package, objectPath) in untagged.DistinctBy(u => u.ObjectPath))
                foreach (var parent in ImportedMaterials(provider, package))
                {
                    if (!index.TryGetValue(parent, out var list)) index[parent] = list = [];
                    list.Add(objectPath);
                }
            Children.Add(provider, index);
            return index;
        }
    }

    private static IEnumerable<string> ImportedMaterials(IFileProvider provider, string package)
    {
        Package? loaded;
        try
        {
            loaded = provider.LoadPackage(package) as Package;
        }
        catch (Exception)
        {
            yield break;
        }
        if (loaded == null) yield break;

        var imports = loaded.ImportMap;
        foreach (var import in imports)
        {
            if (import.ClassName.Text is not ("Material" or "MaterialInstanceConstant")) continue;
            var outer = -import.OuterIndex.Index - 1;
            if (!import.OuterIndex.IsImport || outer >= imports.Length || !imports[outer].OuterIndex.IsNull) continue;
            yield return imports[outer].ObjectName.Text + "." + import.ObjectName.Text;
        }
    }

    private static string GamePath(string objectPath)
    {
        var content = objectPath.IndexOf("/Content/", StringComparison.OrdinalIgnoreCase);
        return !objectPath.StartsWith('/') && content > 0 ? "/Game/" + objectPath[(content + "/Content/".Length)..] : objectPath;
    }

    private static bool DescendsFrom(UMaterialInterface material, string objectPath)
    {
        UMaterialInterface? at = material;
        for (var depth = 0; at != null && depth < 32; depth++)
        {
            if (at is UMaterial) return string.Equals(GamePath(at.GetPathName()), GamePath(objectPath), StringComparison.OrdinalIgnoreCase);
            at = (at as UMaterialInstance)?.Parent?.Load<UMaterialInterface>();
        }
        return false;
    }

    public static IEnumerable<string> Descendants(IFileProvider provider, string objectPath)
    {
        var index = InstanceIndex(provider);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>([objectPath]);

        /* The registry names parents the way the game does (/Game/...), and a package loaded from the
         * files is named by where it sits in them (Project/Content/...) */
        if (GamePath(objectPath) is var game && game != objectPath)
            queue.Enqueue(game);
        while (queue.Count > 0)
        {
            if (!index.TryGetValue(queue.Dequeue(), out var children)) continue;
            foreach (var child in children)
                if (seen.Add(child))
                {
                    queue.Enqueue(child);
                    yield return child;
                }
        }
    }

    /* The base material's graph, merged with one from each distinct permutation its instances were
     * cooked with. Returns the base graph unchanged when no instance has shaders of its own. */
    public static JObject Reconstruct(IVfsFileProvider provider, UMaterial material, JObject baseGraph,
        Func<MaterialPinSet, UMaterialInterface, JObject> build, int maxPermutations = 32)
    {
        var defaults = SwitchDefaults(material);
        if (defaults.Count == 0) return baseGraph;

        string Key(Dictionary<string, bool> switches) => string.Join(",", defaults.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(k => k + "=" + (switches.TryGetValue(k, out var v) ? v : defaults[k])));

        var permutations = new List<MaterialPermutation> { new() { Graph = baseGraph, Switches = defaults, Source = material.Name } };
        var seen = new HashSet<string> { Key(defaults) };
        var skipped = new List<string>();
        foreach (var path in Descendants(provider, material.GetPathName()))
        {
            if (permutations.Count >= maxPermutations) { skipped.Add(path); continue; }
            UMaterialInstance? instance;
            try { instance = provider.LoadPackageObject<UMaterialInstance>(path); }
            catch (Exception) { continue; }
            if (instance is not { bHasStaticPermutationResource: true } || !DescendsFrom(instance, material.GetPathName())) continue;

            var switches = SwitchValues(instance);
            if (!seen.Add(Key(switches))) continue;
            try
            {
                if (MaterialShaderAnalyzer.Analyze(provider, instance) is not { } pins) continue;
                permutations.Add(new MaterialPermutation { Graph = build(pins, instance), Switches = switches, Source = instance.Name });
            }
            catch (Exception)
            {
                seen.Remove(Key(switches));
            }
        }

        if (permutations.Count == 1) return baseGraph;
        JObject merged;
        try
        {
            merged = MaterialPermutationMerger.Merge(permutations, material.Name, material.GetPathName().Split('.')[0], SwitchWiringOf(material));
        }
        catch (InvalidOperationException e)
        {
            ((JArray) baseGraph["warnings"]!).Add($"static switches were not rebuilt: {e.Message}");
            return baseGraph;
        }
        if (skipped.Count > 0)
            ((JArray) merged["warnings"]!).Add($"only the first {maxPermutations} permutations were read; {skipped.Count} more instance(s) were left out");
        return merged;
    }
}
