// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* One material calling a game function: its graph as reconstructed from its shaders, without any of
 * the game's own functions put back, and how many calls to the function its cooked package holds. */
public sealed class FunctionUse
{
    public required string Material;
    public required JArray Exports;
    public required int Calls;
    public List<CookedCall> Cooked = [];
}

/* What a cook keeps of a call to a stripped function: each input's name and id, and the name of the
 * expression that fed it, which is still an export when it was a parameter */
public sealed class CookedCallInput
{
    public required string Name;
    public string? Id;
    public string? SourceType;
    public string? SourceParameter;
    public int Width;
}

public sealed class CookedCall
{
    public readonly List<CookedCallInput> Inputs = [];
    public readonly List<(string Name, string? Id)> Outputs = [];
}

public sealed class ReversedFunction
{
    public required MaterialFunctionGraph Graph;
    public readonly List<string> Warnings = [];
}

/* A cook keeps nothing of a game's own material function but how many expressions it had, and the few
 * of them that name an asset (a texture sample, a call to another function). Its body is still there,
 * inlined once per call into every material that calls it, which the shader reconstruction gives back
 * as plain nodes. So the function is reversed from its callers: the piece of graph found exactly once
 * per call is the body, the places where the calls disagree are its inputs, and the root is its output.
 * A function called only once has nothing to compare against, and there its size, the cooked
 * expression count, is what bounds how much of the caller is taken for it. */
public static class MaterialFunctionReverser
{
    private const int MaxShapeDepth = 4;

    private sealed class Link
    {
        public required string Pin;
        public required string Target;
        public required int Output;
    }

    private sealed class Node
    {
        public required Graph Graph;
        public required string Name;
        public required string Type;
        public required JObject Properties;
        public readonly List<Link> Links = [];
        public string Signature = "";
        public readonly Dictionary<int, string> Shapes = new();
    }

    private sealed class Graph
    {
        public required string Material;
        public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<(Node Node, string Pin)>> Consumers = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Components = new();
    }

    /* A node the body never holds: anything a material instance sets, or that names an asset the cooked
     * function did not keep, is something the caller handed in */
    [ThreadStatic] private static HashSet<string>? _internalSwitches;

    private static bool IsInput(Node n, ISet<string> survivingCalls, ISet<string> survivingTextures)
    {
        /* A switch on what the function takes as a static bool is the function's own switch */
        if (n.Type == "StaticSwitchParameter" && _internalSwitches != null && (string?) n.Properties["ParameterName"] is { } switchName && _internalSwitches.Contains(switchName))
            return false;
        if (n.Type.Contains("Parameter") || n.Type is "TextureObject" or "FunctionInput" or "FunctionOutput") return true;
        /* What a function's coordinates are read with: the caller does the reading */
        if (n.Type == "SceneTexture") return true;
        /* The texture a shader slot is read back as can be another of the caller's than the one the
         * function samples, so a plain sample is the function's own whenever it kept one */
        if (n.Type.StartsWith("TextureSample"))
            return !(n.Properties["Texture"] is JObject t && TextureName(t) is { } name && survivingTextures.Contains(name)
                     || survivingTextures.Count > 0 && n.Properties["ParameterName"] == null);
        if (n.Type == "MaterialFunctionCall")
            return !(CalledPath(n.Properties) is { } path && survivingCalls.Contains(path));
        return false;
    }

    private static string? TextureName(JObject reference)
    {
        var name = (string?) reference["ObjectName"];
        if (name == null) return null;
        var open = name.IndexOf('\'');
        return open < 0 ? name : name[(open + 1)..].TrimEnd('\'');
    }

    private static string? CalledPath(JObject properties)
        => (string?) properties["MaterialFunction"]?["ObjectPath"] is { } path ? MaterialFunctionLibrary.PackagePath(path) : null;

    private static readonly HashSet<string> Cosmetic = new(StringComparer.Ordinal)
    {
        "MaterialExpressionEditorX", "MaterialExpressionEditorY", "ExpressionGUID", "Desc", "Group", "SortPriority",
        "bCollapsed", "Outputs", "Material", "Function", "bRealtimePreview", "bNeedToUpdatePreview", "bIsParameterExpression"
    };

    private static bool IsLinkObject(JToken token) => token is JObject o && o["Expression"] is JObject e && e["ObjectName"] != null;

    private static string? LinkTarget(JToken token)
    {
        var name = (string?) token["Expression"]?["ObjectName"];
        if (name == null) return null;
        var colon = name.LastIndexOf(':');
        return colon < 0 ? null : name[(colon + 1)..].TrimEnd('\'');
    }

    private static Graph Parse(FunctionUse use)
    {
        var graph = new Graph { Material = use.Material };
        foreach (var export in use.Exports.OfType<JObject>())
        {
            var type = (string?) export["Type"];
            var name = (string?) export["Name"];
            if (type == null || name == null || export["Properties"] is not JObject properties) continue;
            if (!type.StartsWith("MaterialExpression"))
            {
                /* The material's own pins consume nodes too, which keeps a root there from being taken
                 * as unused */
                Walk(properties, "", (pin, link) =>
                {
                    if (LinkTarget(link) is { } target) Consume(graph, target, null, pin);
                });
                continue;
            }
            graph.Nodes[name] = new Node { Graph = graph, Name = name, Type = type["MaterialExpression".Length..], Properties = properties };
        }

        foreach (var node in graph.Nodes.Values)
        {
            Walk(node.Properties, "", (pin, link) =>
            {
                if (LinkTarget(link) is not { } target || !graph.Nodes.ContainsKey(target)) return;
                node.Links.Add(new Link { Pin = pin, Target = target, Output = (int?) link["OutputIndex"] ?? 0 });
                Consume(graph, target, node, pin);
            });
            node.Signature = node.Type + Canonical(node.Properties);
        }
        return graph;
    }

    private static void Consume(Graph graph, string target, Node? consumer, string pin)
    {
        if (!graph.Consumers.TryGetValue(target, out var list)) graph.Consumers[target] = list = [];
        list.Add((consumer!, pin));
    }

    private static void Walk(JToken token, string path, Action<string, JObject> link)
    {
        switch (token)
        {
            case JObject o when IsLinkObject(o):
                link(path, o);
                return;
            case JObject o:
                foreach (var p in o.Properties())
                    if (!Cosmetic.Contains(p.Name)) Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name, link);
                return;
            case JArray a:
                for (var i = 0; i < a.Count; i++) Walk(a[i], $"{path}[{i}]", link);
                return;
        }
    }

    /* Everything but the links and what only the editor shows */
    private static string Canonical(JObject properties)
    {
        JToken Strip(JToken t) => t switch
        {
            JObject o when IsLinkObject(o) => new JValue("@" + ((int?) o["OutputIndex"] ?? 0)),
            JObject o => new JObject(o.Properties().Where(p => !Cosmetic.Contains(p.Name)).OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new JProperty(p.Name, Strip(p.Value)))),
            JArray a => new JArray(a.Select(Strip)),
            JValue v when v.Type == JTokenType.Float => new JValue(Math.Round((double) v, 4)),
            _ => t.DeepClone()
        };
        return Strip(properties).ToString(Formatting.None);
    }

    private static string Shape(Node n, int depth, ISet<string> calls, ISet<string> textures)
    {
        if (IsInput(n, calls, textures)) return "?";
        if (n.Shapes.TryGetValue(depth, out var cached)) return cached;
        var shape = depth == 0
            ? n.Signature
            : n.Signature + "(" + string.Join(",", n.Links.OrderBy(l => l.Pin, StringComparer.Ordinal)
                .Select(l => l.Pin + "#" + l.Output + "=" + Shape(n.Graph.Nodes[l.Target], depth - 1, calls, textures))) + ")";
        n.Shapes[depth] = shape;
        return shape;
    }

    /* The body, as one node standing for the same node at every call */
    private sealed class Part
    {
        public bool IsInput;
        public required Node[] Occurrences;
        public int[] Outputs = [];
        public readonly List<(string Pin, Part Target, int Output)> Children = [];
        public string Name = "";
        public int Depth = int.MaxValue;
    }

    private sealed class Unifier(ISet<string> calls, ISet<string> textures, int limit)
    {
        public readonly Dictionary<string, Part> Parts = new(StringComparer.Ordinal);
        public readonly List<Part> Inputs = [];
        public int Internal;

        private static string Key(Node[] occurrences, int[] outputs)
            => string.Join("|", occurrences.Select((n, i) => n.Graph.GetHashCode() + ":" + n.Name + "#" + (outputs.Length > i ? outputs[i] : 0)));

        public Part Unify(Node[] occurrences, int[] outputs, int depth)
        {
            var key = Key(occurrences, outputs);
            if (Parts.TryGetValue(key, out var known))
            {
                known.Depth = Math.Min(known.Depth, depth);
                return known;
            }

            var first = occurrences[0];
            var same = outputs.Distinct().Count() <= 1
                       && occurrences.All(o => o.Signature == first.Signature)
                       && !occurrences.Any(o => IsInput(o, calls, textures))
                       && occurrences.All(o => o.Links.Select(l => l.Pin).OrderBy(p => p).SequenceEqual(first.Links.Select(l => l.Pin).OrderBy(p => p)))
                       && depth < limit;

            /* One input per distinct value handed in: the same parameter feeding every call is one
             * input, not one per place it is read. Keyed without the outputs, since an input is
             * the whole value and the parent's own link picks the part it reads. */
            if (!same)
            {
                var inputKey = "in:" + Key(occurrences, outputs);
                if (Parts.TryGetValue(inputKey, out var input)) return input;
                input = new Part { IsInput = true, Occurrences = occurrences, Outputs = outputs, Depth = depth };
                Parts[inputKey] = input;
                Parts[key] = input;
                Inputs.Add(input);
                return input;
            }

            var part = new Part { Occurrences = occurrences, Outputs = outputs, Depth = depth };
            Parts[key] = part;
            Internal++;
            foreach (var link in first.Links)
            {
                var targets = new Node[occurrences.Length];
                var targetOutputs = new int[occurrences.Length];
                var consistent = true;
                for (var i = 0; i < occurrences.Length; i++)
                {
                    var match = occurrences[i].Links.FirstOrDefault(l => l.Pin == link.Pin);
                    if (match == null) { consistent = false; break; }
                    targets[i] = occurrences[i].Graph.Nodes[match.Target];
                    targetOutputs[i] = match.Output;
                }
                if (!consistent) continue;
                /* Calls reading different outputs of the same kind of node read different values */
                var child = targetOutputs.Distinct().Count() == 1
                    ? Unify(targets, [], depth + 1)
                    : Unify(targets, targetOutputs, depth + 1);
                part.Children.Add((link.Pin, child, child.IsInput && child.Outputs.Length > 0 ? 0 : targetOutputs[0]));
            }
            return part;
        }
    }

    public static List<CookedCall> CookedCalls(IPackage package, string functionPath)
    {
        var calls = new List<CookedCall>();
        var exports = new Dictionary<string, UObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var lazy in package.ExportsLazy)
        {
            var export = lazy.Value;
            exports[export.Name] = export;
        }

        foreach (var export in exports.Values)
        {
            if (export.ExportType != "MaterialExpressionMaterialFunctionCall"
                || !export.TryGetValue(out FPackageIndex called, "MaterialFunction") || called.ResolvedObject?.GetPathName() is not { } calledPath
                || !MaterialFunctionLibrary.PackagePath(calledPath).Equals(functionPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (JObject.Parse(JsonConvert.SerializeObject(export))["Properties"] is not JObject properties) continue;

            var call = new CookedCall();
            foreach (var entry in properties["FunctionInputs"] as JArray ?? [])
            {
                var input = entry["Input"] as JObject;
                var name = (string?) input?["InputName"];
                if (name == null) continue;
                var cooked = new CookedCallInput { Name = name, Id = (string?) entry["ExpressionInputId"] };
                var source = (string?) input!["ExpressionName"];
                if (!string.IsNullOrEmpty(source) && source != "None")
                {
                    if (exports.TryGetValue(source, out var expression))
                    {
                        cooked.SourceType = expression.ExportType.Replace("MaterialExpression", "");
                        if (expression.TryGetValue(out FName parameter, "ParameterName")) cooked.SourceParameter = parameter.Text;
                    }
                    else
                    {
                        var type = source.Replace("MaterialExpression", "");
                        var underscore = type.LastIndexOf('_');
                        cooked.SourceType = underscore > 0 && int.TryParse(type[(underscore + 1)..], out _) ? type[..underscore] : type;
                    }
                }
                if ((int?) input["Mask"] == 1)
                    cooked.Width = new[] { "MaskR", "MaskG", "MaskB", "MaskA" }.Count(m => (int?) input[m] == 1);
                call.Inputs.Add(cooked);
            }
            foreach (var entry in properties["FunctionOutputs"] as JArray ?? [])
                if ((string?) entry["Output"]?["OutputName"] is { } outputName)
                    call.Outputs.Add((outputName, (string?) entry["ExpressionOutputId"]));
            calls.Add(call);
        }
        return calls;
    }

    public static ReversedFunction? Reverse(string path, int expressionCount, ISet<string> survivingCalls, ISet<string> survivingTextures, IReadOnlyList<FunctionUse> uses)
    {
        var cooked = uses.SelectMany(u => u.Cooked).FirstOrDefault();
        var switches = uses.SelectMany(u => u.Cooked).SelectMany(c => c.Inputs)
            .Where(i => i.SourceType == "StaticBoolParameter" && i.SourceParameter != null).Select(i => i.SourceParameter!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previous = _internalSwitches;
        _internalSwitches = switches;
        try { return ReverseNow(path, expressionCount, survivingCalls, survivingTextures, uses, cooked, switches); }
        finally { _internalSwitches = previous; }
    }

    private static ReversedFunction? ReverseNow(string path, int expressionCount, ISet<string> survivingCalls, ISet<string> survivingTextures,
        IReadOnlyList<FunctionUse> uses, CookedCall? cooked, HashSet<string> switches)
    {
        /* The parameters the cook names as fed straight into the call: a body that takes none of them
         * is some other piece of the caller */
        var required = uses.SelectMany(u => u.Cooked).SelectMany(c => c.Inputs)
            .Where(i => i.SourceParameter != null && i.SourceType is not ("StaticBoolParameter" or "StaticSwitchParameter")).Select(i => i.SourceParameter!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var opaque = cooked != null && cooked.Inputs.Any(i => i.SourceType != null && i.SourceParameter == null
                                                             && !i.SourceType.StartsWith("Constant") && i.SourceType is not ("TextureCoordinate" or "StaticBool"));
        var graphs = uses.Where(u => u.Calls > 0).Select(u => (Use: u, Graph: Parse(u))).ToList();
        var cookedByGraph = graphs.Where(g => g.Use.Cooked.Count > 0).ToDictionary(g => g.Graph, g => g.Use.Cooked[0]);
        CookedCall? CookedOf(Node n) => cookedByGraph.TryGetValue(n.Graph, out var c) ? c : null;
        var total = graphs.Sum(g => g.Use.Calls);
        if (total == 0) return null;

        (Unifier Unifier, Part Root, Node[] Roots, double Score, bool Anchored)? best = null;
        var bestMatched = 0;
        var functionName = path[(path.LastIndexOf('/') + 1)..];
        var nameTokens = Tokens(functionName);

        void Consider(Node[] roots, int limit, bool single)
        {
            var unifier = new Unifier(survivingCalls, survivingTextures, limit);
            var root = unifier.Unify(roots, [], 0);
            if (root.IsInput || unifier.Internal < (single ? 2 : 1)) return;

            var size = unifier.Internal + unifier.Inputs.Count + 1;
            var calls = unifier.Parts.Values.Distinct().Count(p => !p.IsInput && p.Occurrences[0].Type == "MaterialFunctionCall");
            /* A body only ever holds what a function can: no more expressions than it was cooked with.
             * Repeated calls bound themselves where they disagree, and there the count is loosened,
             * since the shaders give some nodes back as several (a desaturation is a lerp, a dot and
             * the luminance constant). */
            if (expressionCount > 0 && size > (single ? expressionCount : expressionCount * 3 / 2 + 1)) return;

            double score = unifier.Internal;
            if (single)
            {
                /* With nothing to compare against, the body that fills the cooked count exactly is
                 * the likeliest, and of those the one leaving more to its inputs */
                score = (size == expressionCount ? 1000 : 0) + unifier.Internal * 10 + unifier.Inputs.Count;
            }
            score += calls * 100;
            /* Where calls agree on more than one piece of graph, the one fed by parameters named for
             * what the function is called after is the likelier: a material's author names the knobs
             * after what they turn */
            score += 50 * unifier.Inputs.Sum(input => input.Occurrences.Any(o => Tokens((string?) o.Properties["ParameterName"] ?? "").Any(t => nameTokens.Any(n => Related(n, t)))) ? 1 : 0);
            var bound = unifier.Inputs.SelectMany(i => i.Occurrences).Select(o => (string?) o.Properties["ParameterName"])
                .Where(n => n != null).Select(n => n!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matched = required.Count(bound.Contains);
            if (cooked != null)
            {
                if (required.Count > 0 && matched == 0) return;
                var switchFed = cooked.Inputs.Where(i => i.SourceType == "StaticSwitchParameter").Select(i => i.SourceParameter).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var stray = unifier.Inputs.SelectMany(i => i.Occurrences)
                    .Count(o => (string?) o.Properties["ParameterName"] is { } n && !required.Contains(n) && !switchFed.Contains(n) && o.Type != "StaticSwitchParameter");
                if (!opaque && stray > 0) return;
                if (AssignInputs(unifier.Inputs, CookedOf) == null) return;
                score += matched * 2000 - stray * 300;
            }
            var anchored = matched > 0 || calls > 0 || unifier.Parts.Values.Any(p => !p.IsInput && p.Occurrences[0].Type.StartsWith("TextureSample"));
            if (best == null || score > best.Value.Score)
            {
                best = (unifier, root, roots, score, anchored);
                bestMatched = matched;
            }
        }

        if (total > 1)
        {
            for (var depth = 1; depth <= MaxShapeDepth; depth++)
            {
                var groups = new Dictionary<string, List<Node>>(StringComparer.Ordinal);
                foreach (var (_, graph) in graphs)
                    foreach (var node in graph.Nodes.Values)
                    {
                        if (IsInput(node, survivingCalls, survivingTextures) || node.Links.Count == 0) continue;
                        var shape = Shape(node, depth, survivingCalls, survivingTextures);
                        if (!groups.TryGetValue(shape, out var list)) groups[shape] = list = [];
                        list.Add(node);
                    }

                foreach (var group in groups.Values)
                {
                    if (group.Count != total) continue;
                    if (graphs.Any(g => group.Count(n => n.Graph == g.Graph) != g.Use.Calls)) continue;
                    Consider(group.ToArray(), 64, false);
                }
            }
        }

        /* Callers rebuilt from their shaders seldom agree node for node, so where comparing them finds
         * nothing the cooked call vouches for, the body is looked for in the one caller that holds the
         * most of the parameters the call is fed by, as if it were the only one */
        var single = graphs.Count == 1;
        if (!single && cooked != null && required.Count > 0 && bestMatched == 0)
        {
            var richest = graphs.Select(g => g.Graph)
                .OrderByDescending(g => g.Nodes.Values.Count(n => (string?) n.Properties["ParameterName"] is { } name && required.Contains(name)))
                .First();
            graphs = graphs.Where(g => g.Graph == richest).ToList();
            best = null;
            single = true;
        }
        if (best == null && single)
        {
            var graph = graphs[0].Graph;
            foreach (var node in graph.Nodes.Values)
            {
                if (IsInput(node, survivingCalls, survivingTextures) || node.Links.Count == 0) continue;
                for (var limit = 1; limit <= 24; limit++) Consider([node], limit, true);
            }
        }

        if (best == null) return null;

        /* What is kept has to be believable as the whole function, since a wrong one is worse than
         * one left inlined in its callers */
        var size = best.Value.Unifier.Internal + best.Value.Unifier.Inputs.Count + 1;
        if (expressionCount > 0 && total > 1 && bestMatched == 0 && size * 2 < expressionCount) return null;
        if (total == 1 && !best.Value.Anchored && !(size == expressionCount && expressionCount >= 10)) return null;

        var reversed = new ReversedFunction { Graph = BuildGraph(path, best.Value.Unifier, best.Value.Root, best.Value.Roots, cooked, CookedOf) };
        if (total == 1 && bestMatched == 0) reversed.Warnings.Add("the function is called once, so where its body ends was inferred from the size it was cooked with");
        if (bestMatched > 0) reversed.Warnings.Add($"the body was found by {bestMatched} of the parameters the cooked call is fed by");
        return reversed;
    }

    private static MaterialFunctionGraph BuildGraph(string path, Unifier unifier, Part root, Node[] roots, CookedCall? cooked, Func<Node, CookedCall?> cookedOf)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var graph = new MaterialFunctionGraph { Path = path, Name = name };
        var parts = unifier.Parts.Values.Distinct().Where(p => !p.IsInput).OrderBy(p => p.Depth).ToList();
        var counters = new Dictionary<string, int>();
        string NewName(string type)
        {
            var n = counters.TryGetValue(type, out var c) ? c : 0;
            counters[type] = n + 1;
            return $"{type}_{n}";
        }

        foreach (var part in parts) part.Name = NewName(part.Occurrences[0].Type == "StaticSwitchParameter" ? "StaticSwitch" : part.Occurrences[0].Type);
        var inputs = unifier.Inputs.OrderBy(p => p.Depth).ToList();
        foreach (var input in inputs) input.Name = NewName("FunctionInput");

        /* The call's own interface where the cook kept it: each input found by the parameter that fed
         * it, else by the kind of expression, in the order and with the names and ids the call has */
        var cookedInputs = cooked?.Inputs ?? [];
        var assigned = cookedInputs.Count > 0 ? AssignInputs(inputs, cookedOf) ?? new Dictionary<Part, int>() : new Dictionary<Part, int>();
        var free = Enumerable.Range(0, cookedInputs.Count).Where(k => !assigned.ContainsValue(k)).ToList();
        var unconnected = free.ToDictionary(i => i, _ => NewName("FunctionInput"));
        string? CookedInputNode(string parameter)
        {
            var k = Enumerable.Range(0, cookedInputs.Count).FirstOrDefault(i => cookedInputs[i].SourceParameter?.Equals(parameter, StringComparison.OrdinalIgnoreCase) == true, -1);
            if (k < 0) return null;
            return unconnected.TryGetValue(k, out var n) ? n : assigned.FirstOrDefault(a => a.Value == k).Key?.Name;
        }
        var output = NewName("FunctionOutput");

        JObject Reference(string type, string target, int outputIndex) => new()
        {
            ["Expression"] = new JObject
            {
                ["ObjectName"] = $"MaterialExpression{type}'{name}:{target}'",
                ["ObjectPath"] = $"{path}.0"
            },
            ["OutputIndex"] = outputIndex
        };

        /* Laid out from the output leftwards, one column per step away from it */
        var rows = new Dictionary<int, int>();
        void Place(JObject properties, int depth)
        {
            var row = rows.TryGetValue(depth, out var r) ? r : 0;
            rows[depth] = row + 1;
            properties["MaterialExpressionEditorX"] = -280 * (depth + 1);
            properties["MaterialExpressionEditorY"] = 160 * row;
        }

        foreach (var part in parts)
        {
            var source = part.Occurrences[0];
            var properties = (JObject) source.Properties.DeepClone();
            properties.Remove("ExpressionGUID");
            properties.Remove("Material");
            foreach (var (pin, child, childOutput) in part.Children)
            {
                if (properties.SelectToken(ToJsonPath(pin)) is not JObject holder) continue;
                var childType = child.IsInput ? "FunctionInput" : child.Occurrences[0].Type == "StaticSwitchParameter" ? "StaticSwitch" : child.Occurrences[0].Type;
                var replacement = Reference(childType, child.Name, child.IsInput ? 0 : childOutput);
                foreach (var extra in holder.Properties().Where(p => p.Name is not ("Expression" or "OutputIndex")).ToList())
                    replacement[extra.Name] = extra.Value.DeepClone();
                if (child.IsInput) foreach (var mask in new[] { "Mask", "MaskR", "MaskG", "MaskB", "MaskA" }) replacement.Remove(mask);
                holder.Replace(replacement);
            }
            var type = source.Type;
            if (type == "StaticSwitchParameter")
            {
                type = "StaticSwitch";
                var parameter = (string?) properties["ParameterName"];
                foreach (var field in new[] { "ParameterName", "Group", "SortPriority", "ExpressionGUID", "bIsParameterExpression" }) properties.Remove(field);
                if (parameter != null && CookedInputNode(parameter) is { } staticInput) properties["Value"] = Reference("FunctionInput", staticInput, 0);
            }
            Place(properties, part.Depth);
            graph.Properties[part.Name] = properties;
            graph.Types[part.Name] = type;
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<(string Node, Part? Part, CookedCallInput? Cooked)>();
        for (var k = 0; k < cookedInputs.Count; k++)
        {
            if (unconnected.TryGetValue(k, out var node)) order.Add((node, null, cookedInputs[k]));
            else if (assigned.FirstOrDefault(a => a.Value == k).Key is { } part) order.Add((part.Name, part, cookedInputs[k]));
        }
        foreach (var input in inputs.Where(i => !assigned.ContainsKey(i))) order.Add((input.Name, input, null));

        for (var i = 0; i < order.Count; i++)
        {
            var (node, input, cookedInput) = order[i];
            var label = cookedInput?.Name ?? InputName(input!, i);
            var unique = label;
            for (var n = 2; !used.Add(unique); n++) unique = $"{label} {n}";
            var properties = new JObject
            {
                ["InputName"] = unique,
                ["InputType"] = cookedInput != null && (input == null || CookedInputType(cookedInput) is not null && cookedInput.SourceType != null)
                    ? CookedInputType(cookedInput) ?? "FunctionInput_Vector3"
                    : InputType(input!),
                ["Id"] = cookedInput?.Id ?? Guid(path + ":input:" + i),
                ["SortPriority"] = i
            };
            /* What a switch hands in is a constant zero in the permutations that leave it off, which the
             * compiler folds away; an input that defaults to zero reads the same left unwired */
            if (cookedInput?.SourceType == "StaticSwitchParameter" && (string?) properties["InputType"] is not ("FunctionInput_StaticBool" or "FunctionInput_Texture2D"))
            {
                properties["bUsePreviewValueAsDefault"] = true;
                properties["PreviewValue"] = new JObject { ["X"] = 0f, ["Y"] = 0f, ["Z"] = 0f, ["W"] = 0f };
            }
            Place(properties, input?.Depth ?? 1);
            graph.Properties[node] = properties;
            graph.Types[node] = "FunctionInput";
            graph.Inputs.Add(node);
        }

        var consumedOutput = roots.SelectMany(r => r.Graph.Consumers.TryGetValue(r.Name, out var c) ? c : [])
            .Where(c => c.Node != null)
            .Select(c => c.Node.Links.FirstOrDefault(l => roots.Any(r => r.Graph == c.Node.Graph && r.Name == l.Target) && l.Pin == c.Pin)?.Output ?? 0)
            .GroupBy(o => o).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var consumerPins = roots.SelectMany(r => r.Graph.Consumers.TryGetValue(r.Name, out var c) ? c : []).Select(c => c.Pin).ToList();
        var cookedOutput = cooked?.Outputs.Count == 1 ? cooked.Outputs[0] : ((string Name, string? Id)?) null;
        var outputProperties = new JObject
        {
            ["OutputName"] = cookedOutput?.Name ?? (consumerPins.Count > 0 && consumerPins.All(p => p.EndsWith("Coordinates")) ? "UV" : "Result"),
            ["A"] = Reference(root.Occurrences[0].Type == "StaticSwitchParameter" ? "StaticSwitch" : root.Occurrences[0].Type, root.Name, consumedOutput),
            ["Id"] = cookedOutput?.Id ?? Guid(path + ":output:0"),
            ["SortPriority"] = 0
        };
        outputProperties["MaterialExpressionEditorX"] = 0;
        outputProperties["MaterialExpressionEditorY"] = 0;
        graph.Properties[output] = outputProperties;
        graph.Types[output] = "FunctionOutput";
        graph.Outputs.Add(output);
        return graph;
    }

    private static List<string> Tokens(string name)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        void Flush()
        {
            if (current.Length >= 3) tokens.Add(current.ToString().ToLowerInvariant());
            current.Clear();
        }
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetter(c)) { Flush(); continue; }
            if (char.IsUpper(c) && current.Length > 0 && char.IsLower(name[i - 1])) Flush();
            current.Append(c);
        }
        Flush();
        tokens.RemoveAll(t => t is "mf" or "the");
        return tokens;
    }

    /* Desaturate and Desaturation, Tile and Tiling */
    private static bool Related(string a, string b)
    {
        var k = 0;
        while (k < a.Length && k < b.Length && a[k] == b[k]) k++;
        return k >= Math.Min(4, Math.Min(a.Length, b.Length));
    }

    private static string ToJsonPath(string pin)
    {
        var builder = new StringBuilder("$");
        foreach (var segment in pin.Split('.'))
        {
            var bracket = segment.IndexOf('[');
            builder.Append(bracket < 0 ? $"['{segment}']" : $"['{segment[..bracket]}']{segment[bracket..]}");
        }
        return builder.ToString();
    }

    private static string InputName(Part input, int index)
    {
        var names = input.Occurrences.Select(o => (string?) o.Properties["ParameterName"]).ToList();
        if (names.All(n => !string.IsNullOrWhiteSpace(n)))
        {
            var prefix = names[0]!;
            foreach (var n in names.Skip(1))
            {
                var k = 0;
                while (k < prefix.Length && k < n!.Length && char.ToLowerInvariant(prefix[k]) == char.ToLowerInvariant(n[k])) k++;
                prefix = prefix[..k];
            }
            prefix = prefix.TrimEnd(' ', '(', '_', '-', '[', '#', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            if (prefix.Length >= 2) return prefix;
            return names[0]!;
        }
        var type = input.Occurrences[0].Type;
        if (type is "Constant" or "Constant2Vector" or "Constant3Vector" or "Constant4Vector") return "Value";
        if (type.StartsWith("TextureSample") || type == "TextureObject") return "Texture";
        return index == 0 ? "Input" : $"Input {index + 1}";
    }

    /* Whether a value the caller hands in could be what the cook says fed an input: the parameter it
     * names, or an expression of the kind it names, where the shaders give the stripped ones back as
     * their math. An input left unwired, or fed a constant, takes nothing in: its value is folded. */
    private static bool Fits(CookedCallInput input, Node node)
    {
        var name = (string?) node.Properties["ParameterName"];
        /* A switch picks between values the permutations are rebuilt with switches of their own for, so
         * what it fed is whatever value reaches the call */
        if (input.SourceType == "StaticSwitchParameter")
            return name == null || name.Equals(input.SourceParameter, StringComparison.OrdinalIgnoreCase) || node.Type == "StaticSwitchParameter";
        if (input.SourceParameter != null) return name != null && name.Equals(input.SourceParameter, StringComparison.OrdinalIgnoreCase);
        if (input.SourceType == null || input.SourceType is "StaticBool" or "StaticBoolParameter") return false;
        if (input.SourceType == node.Type) return true;
        if (name != null || input.SourceType.StartsWith("Constant") || input.SourceType.StartsWith("TextureSample") || input.SourceType.Contains("Parameter")) return false;
        if (input.SourceType == "MaterialFunctionCall") return true;
        return node.Type != "MaterialFunctionCall" && !node.Type.StartsWith("TextureSample");
    }

    /* Each input of the body to one of the call's, most particular first; none when one is left over */
    private static Dictionary<Part, int>? AssignInputs(IReadOnlyList<Part> inputs, Func<Node, CookedCall?> cookedOf)
    {
        var assigned = new Dictionary<Part, int>();
        var taken = new HashSet<int>();
        bool FitsAll(Part part, int k) => part.Occurrences.All(o => cookedOf(o) is { } c && k < c.Inputs.Count && Fits(c.Inputs[k], o));
        int Specificity(Part part, int k)
        {
            var c = cookedOf(part.Occurrences[0])!.Inputs[k];
            return c.SourceParameter != null ? 0 : c.SourceType == part.Occurrences[0].Type ? 1 : 2;
        }
        var count = inputs.Select(i => cookedOf(i.Occurrences[0])?.Inputs.Count ?? 0).DefaultIfEmpty(0).Max();
        var options = inputs.SelectMany(i => Enumerable.Range(0, count).Where(k => FitsAll(i, k)).Select(k => (Part: i, K: k, S: Specificity(i, k))))
            .OrderBy(o => o.S).ThenBy(o => o.K).ToList();
        foreach (var (part, k, _) in options)
        {
            if (assigned.ContainsKey(part) || taken.Contains(k)) continue;
            assigned[part] = k;
            taken.Add(k);
        }
        return assigned.Count == inputs.Count ? assigned : null;
    }

    /* The input's type as what fed it says, where that settles it */
    private static string? CookedInputType(CookedCallInput input)
    {
        if (input.SourceType is "StaticBool" or "StaticBoolParameter") return "FunctionInput_StaticBool";
        if (input.SourceType is "TextureObjectParameter" or "TextureObject") return "FunctionInput_Texture2D";
        var width = input.Width > 0 ? input.Width : input.SourceType switch
        {
            "ScalarParameter" or "Constant" => 1,
            "Constant2Vector" or "TextureCoordinate" => 2,
            "Constant3Vector" or "VectorParameter" => 3,
            "Constant4Vector" => 4,
            _ => 0
        };
        return width switch
        {
            1 => "FunctionInput_Scalar",
            2 => "FunctionInput_Vector2",
            3 => "FunctionInput_Vector3",
            4 => "FunctionInput_Vector4",
            _ => null
        };
    }

    private static string InputType(Part input)
    {
        var first = input.Occurrences[0];
        if (first.Type is "TextureObject" or "TextureObjectParameter") return "FunctionInput_Texture2D";
        if (first.Type is "StaticBool" or "StaticBoolParameter") return "FunctionInput_StaticBool";
        var components = input.Occurrences.Select((o, i) => Components(o, input.Outputs.Length > i ? input.Outputs[i] : 0, 0)).Max();
        return components switch
        {
            1 => "FunctionInput_Scalar",
            2 => "FunctionInput_Vector2",
            4 => "FunctionInput_Vector4",
            _ => "FunctionInput_Vector3"
        };
    }

    /* How wide a node's output is, for typing the input it becomes */
    private static int Components(Node n, int output, int depth)
    {
        var key = n.Name + "#" + output;
        if (n.Graph.Components.TryGetValue(key, out var known)) return known;
        if (depth > 32) return 3;
        int Of(string pin)
        {
            var link = n.Links.FirstOrDefault(l => l.Pin == pin);
            return link == null ? 1 : Components(n.Graph.Nodes[link.Target], link.Output, depth + 1);
        }
        int Widest() => n.Links.Count == 0 ? 1 : n.Links.Max(l => Components(n.Graph.Nodes[l.Target], l.Output, depth + 1));

        var p = n.Properties;
        var count = n.Type switch
        {
            "ScalarParameter" or "Constant" or "Time" or "DotProduct" or "Distance" or "Length" or "StaticBoolParameter" => 1,
            "Constant4Vector" => output == 0 ? 4 : 1,
            "VectorParameter" or "DoubleVectorParameter" => output switch { 0 => 3, 5 => 4, _ => 1 },
            "Constant2Vector" or "TextureCoordinate" or "ScreenPosition" or "PixelPosition" or "ViewSize" => 2,
            "Constant3Vector" or "WorldPosition" or "PixelNormalWS" or "VertexNormalWS" or "CameraPositionWS" or "CameraVectorWS"
                or "ObjectPositionWS" or "ActorPositionWS" or "CrossProduct" or "Desaturation" => 3,
            "VertexColor" or "TextureSample" or "TextureSampleParameter2D" or "TextureSampleParameterCube" => output switch { 0 => 3, 5 => 4, _ => 1 },
            "ComponentMask" => Math.Max(1, new[] { "R", "G", "B", "A" }.Count(c => (bool?) p[c] == true)),
            "AppendVector" => Math.Min(4, Of("A") + Of("B")),
            "Clamp" or "Saturate" or "Abs" or "Floor" or "Ceil" or "Frac" or "OneMinus" or "Normalize" or "DDX" or "DDY"
                or "Sine" or "Cosine" or "SquareRoot" or "Round" or "Truncate" or "Reroute" => Of(n.Links.FirstOrDefault()?.Pin ?? "Input"),
            "MaterialFunctionCall" => 3,
            _ => Widest()
        };
        n.Graph.Components[key] = count;
        return count;
    }

    private static string Guid(string seed)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(seed));
        return string.Join("-", Enumerable.Range(0, 4).Select(i => BitConverter.ToUInt32(hash, i * 4).ToString("X8")));
    }

    /* The function as the exports Reflection builds an asset from */
    public static JObject ToExports(ReversedFunction reversed)
    {
        var graph = reversed.Graph;
        var exports = new JArray();
        var references = new JArray();
        foreach (var (name, type) in graph.Types)
        {
            exports.Add(new JObject
            {
                ["Type"] = "MaterialExpression" + type,
                ["Name"] = name,
                ["Outer"] = graph.Name,
                ["Class"] = $"UScriptClass'MaterialExpression{type}'",
                ["Properties"] = graph.Properties[name].DeepClone()
            });
            references.Add(new JObject
            {
                ["ObjectName"] = $"MaterialExpression{type}'{graph.Name}:{name}'",
                ["ObjectPath"] = $"{graph.Path}.0"
            });
        }
        exports.Insert(0, new JObject
        {
            ["Type"] = "MaterialFunctionEditorOnlyData",
            ["Name"] = graph.Name + "EditorOnlyData",
            ["Outer"] = graph.Name,
            ["Properties"] = new JObject { ["ExpressionCollection"] = new JObject { ["Expressions"] = references } }
        });
        return new JObject
        {
            ["exports"] = exports,
            ["inputs"] = new JArray(graph.Inputs.Select(i => (string?) graph.Properties[i]["InputName"])),
            ["warnings"] = new JArray(reversed.Warnings)
        };
    }
}
