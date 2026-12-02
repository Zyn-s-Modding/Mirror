// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* Two Texture Sample nodes reading the same texture at the same coordinates compile to one sample
 * instruction, so the shaders alone always rebuild them as one node feeding everything. A 4.x cook
 * still keeps the material's texture expressions (nulling the rest of the list), and those say how
 * many sample nodes each texture really had. Where the rebuild has fewer, the shared node is split
 * between what reads it: the material's own pins keep the node, each expression reading it gets a
 * copy, until there are as many nodes as the cook kept. hair_m's diffuse is read once for Base
 * Color and Opacity Mask and once, separately, for the Multiply on Specular. */
public sealed partial class MaterialGraphEmitter
{
    private void SplitSharedSamples(JObject pins)
    {
        var survivors = CookedTextureSamples();
        if (survivors.Count == 0) return;

        static string? TextureKey(JToken? texture)
        {
            var path = (string?) texture?["ObjectPath"];
            if (string.IsNullOrEmpty(path)) return null;
            path = path.Split('.')[0];
            return path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        }

        /* A parameter is its name (two different ones never share a sample, whatever their default
         * textures); a plain sample is its texture */
        static string? Key(JObject properties) => properties["ParameterName"] is JValue { Type: JTokenType.String } name
            ? "param:" + ((string) name!).ToLowerInvariant()
            : TextureKey(properties["Texture"]) is { } texture ? "tex:" + texture : null;

        var built = _expressions.Where(e => e.Type.Contains("TextureSample") && Key(e.Properties) != null)
            .GroupBy(e => Key(e.Properties)!)
            .ToList();

        foreach (var group in built)
        {
            if (!survivors.TryGetValue(group.Key, out var wanted)) continue;
            var have = group.Count();

            foreach (var node in group.ToList())
            {
                if (have >= wanted) break;

                var reference = Reference(node)["ObjectName"]!.ToString();
                var readers = _expressions.Where(e => e != node && e.Inputs.Contains(node.Name)).ToList();
                var pinned = pins.Properties().Any(p => Refers(p.Value, reference));

                /* The pins keep the node; without any, the first reader does */
                var movable = pinned ? readers : readers.Skip(1).ToList();
                foreach (var reader in movable)
                {
                    if (have >= wanted) break;

                    var copy = Create(node.Type["MaterialExpression".Length..]);
                    foreach (var property in node.Properties.Properties())
                        copy.Properties[property.Name] = property.Value.DeepClone();
                    copy.Inputs.AddRange(node.Inputs);

                    var copyReference = Reference(copy)["ObjectName"]!.ToString();
                    Repoint(reader.Properties, reference, copyReference);
                    for (var i = 0; i < reader.Inputs.Count; i++)
                        if (reader.Inputs[i] == node.Name) reader.Inputs[i] = copy.Name;
                    have++;
                }
            }
        }
    }

    /* How many texture sample nodes the cook kept, by parameter name or else by texture name */
    private Dictionary<string, int> CookedTextureSamples()
    {
        var counts = new Dictionary<string, int>();
        foreach (var (type, properties) in CookedSurvivors())
        {
            if (!type.Contains("TextureSample")) continue;
            string? key = null;
            if (properties["ParameterName"] is JValue { Type: JTokenType.String } name)
                key = "param:" + ((string) name!).ToLowerInvariant();
            else if ((string?) properties["Texture"]?["ObjectPath"] is { Length: > 0 } path)
            {
                path = path.Split('.')[0];
                key = "tex:" + path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
            }
            if (key != null) counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        return counts;
    }

    private List<(string Type, JObject Properties)>? _cookedSurvivors;

    /* The expressions a 4.x cook left in the material's list, as their export type and properties */
    private List<(string Type, JObject Properties)> CookedSurvivors()
    {
        if (_cookedSurvivors != null) return _cookedSurvivors;
        _cookedSurvivors = [];
        if (BaseMaterial(_material) is not { } material) return _cookedSurvivors;

        FPackageIndex[] list;
        try
        {
            if (!material.TryGetValue(out list, "Expressions")) return _cookedSurvivors;
        }
        catch (Exception)
        {
            return _cookedSurvivors;
        }

        foreach (var index in list)
        {
            if (index == null || index.IsNull) continue;
            try
            {
                if (index.TryLoad(out UObject expression) && JToken.FromObject(expression)["Properties"] is JObject properties)
                    _cookedSurvivors.Add((expression.ExportType, properties));
            }
            catch (Exception)
            {
                // a survivor that will not load says nothing either way
            }
        }
        return _cookedSurvivors;
    }

    /* Fields of a survivor that only mean something inside the graph it came from */
    private static readonly HashSet<string> GraphOnly = ["Material", "Function", "GraphNode", "MaterialExpressionEditorX", "MaterialExpressionEditorY"];

    /* A parameter the cook kept that the rebuild has no node for (behind a static switch that is off
     * by default, left unwired, or read by a shader the rebuild was not taken from) is added as its
     * own node, unconnected. The UE5 path does the same from the cached parameter list, which a 4.x
     * cook does not have. */
    private void AddCookedParameters()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in _expressions)
            if (e.Properties["ParameterName"] is JValue { Type: JTokenType.String } name)
                present.Add((string) name!);

        var added = new List<string>();
        foreach (var (type, properties) in CookedSurvivors())
        {
            if (properties["ParameterName"] is not JValue { Type: JTokenType.String } name || !present.Add((string) name!)) continue;
            if (!type.StartsWith("MaterialExpression")) continue;

            var e = Create(type["MaterialExpression".Length..]);
            foreach (var property in properties.Properties())
            {
                /* Inputs were wired into a graph that is gone; an unconnected node keeps none */
                if (GraphOnly.Contains(property.Name) || property.Value is JObject { } input && input.ContainsKey("Expression")) continue;
                e.Properties[property.Name] = property.Value.DeepClone();
            }
            _unreferenced.Add(e);
            added.Add((string) name!);
        }

        if (added.Count > 0)
            Warnings.Add($"{added.Count} parameter(s) the cooked material keeps but the rebuilt graph does not use were added unconnected: {string.Join(", ", added)}");
    }

    private static bool Refers(JToken token, string reference) => token switch
    {
        JObject o => o["ObjectName"] is JValue { Type: JTokenType.String } name && (string) name! == reference || o.Properties().Any(p => Refers(p.Value, reference)),
        JArray a => a.Any(t => Refers(t, reference)),
        _ => false
    };

    private static void Repoint(JToken token, string from, string to)
    {
        if (token is JObject o)
        {
            if (o["ObjectName"] is JValue { Type: JTokenType.String } name && (string) name! == from)
                o["ObjectName"] = to;
            foreach (var p in o.Properties()) Repoint(p.Value, from, to);
        }
        else if (token is JArray a)
            foreach (var t in a) Repoint(t, from, to);
    }
}
