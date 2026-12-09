// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* One compiled permutation of a material: the graph rebuilt from its shaders, and the value each
 * static switch had when it was compiled. */
public sealed class MaterialPermutation
{
    public required JObject Graph;
    public required Dictionary<string, bool> Switches;
    public required string Source;
}

/* A material's base shaders only show the branch each static switch takes by default. An instance
 * that overrides a switch is cooked with shaders of its own, which show the other branch. Rebuilding
 * every permutation and lining their graphs up shows where they part: wherever they differ, a static
 * switch decides between them, and the switch is the one whose values split the permutations the same
 * way their graphs split. The first permutation is the base material's, whose parameter defaults and
 * unconnected nodes are the ones kept. */
public static partial class MaterialPermutationMerger
{
    private const string EditorX = "MaterialExpressionEditorX";
    private const string EditorY = "MaterialExpressionEditorY";

    private static readonly string[] ParameterValueFields = ["DefaultValue", "Texture", "SamplerType"];

    private sealed class Graph
    {
        public required int Index;
        public required MaterialPermutation Permutation;
        public readonly Dictionary<string, JObject> Nodes = new();
        public readonly Dictionary<string, string> Types = new();
        public readonly Dictionary<string, string> Canonical = new();
        public required Dictionary<string, string> Interned;
        public JObject Pins = new();
    }

    private readonly record struct Item(Graph Graph, string? Node, int Output, string Pin);

    private sealed class Built
    {
        public required string Name;
        public required string Type;
        public required JObject Properties;
    }

    private sealed class State
    {
        public required List<Graph> Graphs;
        public required Dictionary<string, bool> Defaults;
        public readonly List<Built> Nodes = [];
        public readonly Dictionary<string, Built> ByName = new();
        public readonly Dictionary<string, int> Counters = new();
        public readonly Dictionary<string, (string Node, int Output)> Memo = new();
        public readonly Dictionary<string, JObject> BaseParameters = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Warnings = [];
        public readonly HashSet<string> UsedSwitches = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<(int, string)> Copying = [];
        public IReadOnlyDictionary<string, SwitchWiring> Wiring = new Dictionary<string, SwitchWiring>();
    }

    public static JObject Merge(IReadOnlyList<MaterialPermutation> permutations, string materialName, string materialPath,
        IReadOnlyDictionary<string, SwitchWiring>? wiring = null)
    {
        if (permutations.Count == 0) throw new ArgumentException("No permutations", nameof(permutations));
        var interned = new Dictionary<string, string>();
        var graphs = permutations.Select((p, i) => Parse(p, i, interned)).ToList();
        var state = new State { Graphs = graphs, Defaults = permutations[0].Switches };
        if (wiring != null) state.Wiring = wiring;

        foreach (var (_, node) in graphs[0].Nodes)
            if (node["Properties"]?["ParameterName"] is JValue { Type: JTokenType.String } name)
                state.BaseParameters.TryAdd((string) name!, node);

        var pinNames = graphs.SelectMany(g => g.Pins.Properties().Select(p => p.Name)).Distinct().ToList();
        var pins = new JObject();
        var roots = new List<string>();
        foreach (var pin in pinNames)
        {
            var items = graphs.Select(g => g.Pins[pin] is JObject input && NodeOf(input) is { } node
                ? new Item(g, node, input.Value<int?>("OutputIndex") ?? 0, pin)
                : new Item(g, null, 0, pin)).ToList();
            var (name, output) = MergeItems(state, items);
            pins[pin] = new JObject { ["Expression"] = Placeholder(name), ["OutputIndex"] = output };
            roots.Add(name);
        }

        foreach (var outputType in graphs.SelectMany(g => g.Types.Where(t => t.Value.EndsWith("MaterialOutput")).Select(t => t.Value)).Distinct().ToList())
        {
            var items = graphs.Select(g => g.Types.FirstOrDefault(t => t.Value == outputType).Key is { } node
                ? new Item(g, node, 0, outputType) : new Item(g, null, 0, outputType)).ToList();
            if (items.Any(i => i.Node == null))
            {
                state.Warnings.Add($"{outputType[18..]} is only in some permutations; it was kept from {items.First(i => i.Node != null).Graph.Permutation.Source}");
                items = items.Where(i => i.Node != null).ToList();
            }
            roots.Add(MergeItems(state, items).Node);
        }

        var placedParameters = new HashSet<string>(state.Nodes.Select(n => n.Properties["ParameterName"]).OfType<JValue>().Select(v => (string) v!), StringComparer.OrdinalIgnoreCase);
        var reachable = Reachable(graphs[0], graphs[0].Pins.Properties().Select(p => NodeOf(p.Value as JObject)).OfType<string>()
            .Concat(graphs[0].Types.Where(t => t.Value.EndsWith("MaterialOutput")).Select(t => t.Key)));
        var unconnected = new List<Built>();
        foreach (var (name, node) in graphs[0].Nodes)
        {
            if (reachable.Contains(name)) continue;
            if (node["Properties"]?["ParameterName"] is JValue { Type: JTokenType.String } parameter && placedParameters.Contains((string) parameter!)) continue;
            var built = Add(state, graphs[0].Types[name], (JObject) node["Properties"]!.DeepClone());
            built.Properties.Remove(EditorX);
            built.Properties.Remove(EditorY);
            unconnected.Add(built);
        }

        /* Every permutation's copy of a parameter came with its GUID; one node keeps it */
        var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in state.Nodes)
            if (node.Properties["ExpressionGUID"] is JValue { Type: JTokenType.String } guid && !guids.Add((string) guid!))
                node.Properties.Remove("ExpressionGUID");

        Layout(state, roots, unconnected);
        return Serialize(state, pins, materialName, materialPath);
    }

    public static IEnumerable<string> WarningsOf(JObject merged) => merged["warnings"]?.Values<string>().OfType<string>() ?? [];

    private static Graph Parse(MaterialPermutation permutation, int index, Dictionary<string, string> interned)
    {
        var graph = new Graph { Index = index, Permutation = permutation, Interned = interned };
        var exports = (JArray) permutation.Graph["exports"]!;
        foreach (var export in exports.OfType<JObject>())
        {
            var type = (string) export["Type"]!;
            if (type == "MaterialEditorOnlyData")
            {
                graph.Pins = (JObject) export["Properties"]!.DeepClone();
                graph.Pins.Remove("ExpressionCollection");
                continue;
            }
            var name = (string) export["Name"]!;
            graph.Nodes[name] = export;
            graph.Types[name] = type;
        }
        return graph;
    }

    private static string? NodeOf(JObject? input)
    {
        if (input?["Expression"]?["ObjectName"] is not JValue { Type: JTokenType.String } objectName) return null;
        var text = (string) objectName!;
        var colon = text.LastIndexOf(':');
        return colon < 0 ? null : text[(colon + 1)..].TrimEnd('\'');
    }

    private static IEnumerable<(string Path, JObject Input)> Inputs(JToken token, string path = "")
    {
        switch (token)
        {
            case JObject o when o.ContainsKey("Expression") && o["Expression"] is JObject:
                yield return (path, o);
                break;
            case JObject o:
                foreach (var p in o.Properties())
                foreach (var x in Inputs(p.Value, path + "." + p.Name))
                    yield return x;
                break;
            case JArray a:
                for (var i = 0; i < a.Count; i++)
                foreach (var x in Inputs(a[i], path + "[" + i + "]"))
                    yield return x;
                break;
        }
    }

    private static HashSet<string> Reachable(Graph graph, IEnumerable<string> roots)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>(roots);
        while (stack.Count > 0)
        {
            var name = stack.Pop();
            if (!graph.Nodes.TryGetValue(name, out var node) || !seen.Add(name)) continue;
            foreach (var (_, input) in Inputs(node["Properties"]!))
                if (NodeOf(input) is { } child) stack.Push(child);
        }
        return seen;
    }

    /* What a node computes, written out with everything below it and without the names and places a
     * rebuild gives it. A parameter is its type and name: its value is whatever the permutation's own
     * expression set held, which is a default only in the base material's. */
    private static string Canonical(Graph graph, string node)
    {
        if (graph.Canonical.TryGetValue(node, out var known)) return known;
        graph.Canonical[node] = "<cycle>";
        var properties = (JObject) graph.Nodes[node]["Properties"]!;
        var isParameter = properties.ContainsKey("ParameterName");
        var text = new StringBuilder(graph.Types[node]).Append('{');
        foreach (var p in properties.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (p.Name is EditorX or EditorY) continue;
            if (isParameter && ParameterValueFields.Contains(p.Name)) continue;
            text.Append(p.Name).Append('=').Append(Write(graph, p.Value, true)).Append(';');
        }
        var written = text.Append('}').ToString();
        if (!graph.Interned.TryGetValue(written, out var result))
            graph.Interned[written] = result = "#" + graph.Interned.Count;
        graph.Canonical[node] = result;
        return result;
    }

    /* The same, with what feeds each input left out: two nodes of one shape differ only below them */
    private static string Shape(Graph graph, string node)
    {
        var properties = (JObject) graph.Nodes[node]["Properties"]!;
        var isParameter = properties.ContainsKey("ParameterName");
        var text = new StringBuilder(graph.Types[node]).Append('{');
        foreach (var p in properties.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (p.Name is EditorX or EditorY) continue;
            if (isParameter && ParameterValueFields.Contains(p.Name)) continue;
            text.Append(p.Name).Append('=').Append(Write(graph, p.Value, false)).Append(';');
        }
        return text.Append('}').ToString();
    }

    private static string Write(Graph graph, JToken token, bool deep)
    {
        switch (token)
        {
            case JObject o when o.ContainsKey("Expression") && o["Expression"] is JObject:
            {
                var rest = string.Join(",", o.Properties().Where(p => p.Name != "Expression").OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.Name + ":" + Write(graph, p.Value, deep)));
                var child = NodeOf(o);
                var below = deep && child != null && graph.Nodes.ContainsKey(child) ? Canonical(graph, child) : "#";
                return "@(" + below + "|" + rest + ")";
            }
            case JObject o:
                return "{" + string.Join(",", o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.Name + ":" + Write(graph, p.Value, deep))) + "}";
            case JArray a:
                return "[" + string.Join(",", a.Select(x => Write(graph, x, deep))) + "]";
            case JValue { Type: JTokenType.Float } f:
                return ((double) f).ToString("R", CultureInfo.InvariantCulture);
            default:
                return token.ToString(Newtonsoft.Json.Formatting.None);
        }
    }

    private static string KeyOf(Item item) => item.Node == null ? "default:" + item.Pin : Canonical(item.Graph, item.Node) + "#" + item.Output;

    private static (string Node, int Output) MergeItems(State state, List<Item> items)
    {
        var merged = "items:" + string.Join("|", items.Select(i => i.Graph.Index + ":" + i.Node + ":" + i.Output + ":" + i.Pin));
        if (state.Memo.TryGetValue(merged, out var known)) return known;
        var result = MergeItemsOnce(state, items);
        state.Memo[merged] = result;
        return result;
    }

    private static (string Node, int Output) MergeItemsOnce(State state, List<Item> items)
    {
        var keys = items.Select(KeyOf).ToList();
        if (keys.Distinct().Count() == 1)
        {
            var first = items[0];
            return first.Node == null ? (DefaultPin(state, first.Pin), 0) : (Copy(state, first.Graph, first.Node), first.Output);
        }

        if (items.All(i => i.Node != null && i.Graph.Types[i.Node] == "MaterialExpressionSetMaterialAttributes"))
            return (MergeAttributes(state, items), 0);

        if (items.All(i => i.Node != null) && items.Select(i => i.Output).Distinct().Count() == 1
            && items.Select(i => Shape(i.Graph, i.Node!)).Distinct().Count() == 1)
        {
            var first = items[0];
            var inputs = items.Select(i => Inputs(i.Graph.Nodes[i.Node!]["Properties"]!).ToList()).ToList();
            var swapped = Commutative.Contains(first.Graph.Types[first.Node!]) ? AlignOperands(items, inputs) : new bool[items.Count];
            var properties = (JObject) first.Graph.Nodes[first.Node!]["Properties"]!.DeepClone();
            properties.Remove(EditorX);
            properties.Remove(EditorY);
            ApplyBaseParameter(state, first.Graph.Types[first.Node!], properties);
            var childKeys = new List<string>();
            foreach (var (path, _) in inputs[0])
            {
                var childItems = items.Select((item, n) =>
                {
                    var lookup = swapped[n] ? path switch { ".A" => ".B", ".B" => ".A", _ => path } : path;
                    var input = inputs[n].First(x => x.Path == lookup).Input;
                    return NodeOf(input) is { } child && item.Graph.Nodes.ContainsKey(child)
                        ? new Item(item.Graph, child, input.Value<int?>("OutputIndex") ?? 0, item.Pin)
                        : new Item(item.Graph, null, 0, item.Pin);
                }).ToList();
                var (node, output) = MergeItems(state, childItems);
                var target = (JObject) properties.SelectToken(path.TrimStart('.'))!;
                target["Expression"] = Placeholder(node);
                target["OutputIndex"] = output;
                childKeys.Add(node + ":" + output);
            }
            var key = "shape:" + Shape(first.Graph, first.Node!) + "|" + string.Join(",", childKeys);
            if (state.Memo.TryGetValue(key, out var existing)) return (existing.Node, first.Output);
            var built = Add(state, first.Graph.Types[first.Node!], properties);
            state.Memo[key] = (built.Name, 0);
            return (built.Name, first.Output);
        }

        return Split(state, items, keys);
    }

    /* A permutation that leaves an attribute unset has one input fewer, so attributes are lined up by
     * name, and one a permutation leaves out is the attribute's default there */
    private static string MergeAttributes(State state, List<Item> items)
    {
        JObject? InputOf(Item item, string attribute) => ((JArray) item.Graph.Nodes[item.Node!]["Properties"]!["Inputs"]!)
            .OfType<JObject>().FirstOrDefault(i => (string?) i["InputName"] == attribute);
        var names = items.SelectMany(i => ((JArray) i.Graph.Nodes[i.Node!]["Properties"]!["AttributeSetNames"]!).Values<string>().OfType<string>())
            .Distinct().ToList();

        var inputs = new JArray { new JObject() };
        var childKeys = new List<string>();
        foreach (var attribute in names)
        {
            var childItems = items.Select(item => InputOf(item, attribute) is { } input && NodeOf(input) is { } child && item.Graph.Nodes.ContainsKey(child)
                ? new Item(item.Graph, child, input.Value<int?>("OutputIndex") ?? 0, attribute)
                : new Item(item.Graph, null, 0, attribute)).ToList();
            var (node, output) = MergeItems(state, childItems);
            inputs.Add(new JObject { ["Expression"] = Placeholder(node), ["OutputIndex"] = output, ["InputName"] = attribute });
            childKeys.Add(attribute + "=" + node + ":" + output);
        }

        var key = "attributes:" + string.Join(",", childKeys);
        if (state.Memo.TryGetValue(key, out var existing)) return existing.Node;
        var built = Add(state, "MaterialExpressionSetMaterialAttributes", new JObject { ["Inputs"] = inputs, ["AttributeSetNames"] = new JArray(names) });
        state.Memo[key] = (built.Name, 0);
        return built.Name;
    }

    private static readonly HashSet<string> Commutative =
    [
        "MaterialExpressionAdd", "MaterialExpressionMultiply", "MaterialExpressionMin", "MaterialExpressionMax"
    ];

    /* A + B and B + A are one node to the material and two to a comparison, and permutations compiled
     * apart don't keep the operands in one order. Each is turned to match the first wherever turning it
     * lines more of its operands up. Only nodes whose operands are both wired are turned. */
    private static bool[] AlignOperands(List<Item> items, List<List<(string Path, JObject Input)>> inputs)
    {
        var swapped = new bool[items.Count];
        (string? A, string? B) Keys(int n, Func<Graph, string, string> describe)
        {
            string? Of(string path)
            {
                var input = inputs[n].FirstOrDefault(x => x.Path == path).Input;
                return input != null && NodeOf(input) is { } child && items[n].Graph.Nodes.ContainsKey(child)
                    ? describe(items[n].Graph, child) + "#" + (input.Value<int?>("OutputIndex") ?? 0) : null;
            }
            return (Of(".A"), Of(".B"));
        }

        var first = Keys(0, Canonical);
        var firstShape = Keys(0, Shape);
        if (first.A == null || first.B == null) return swapped;
        for (var n = 1; n < items.Count; n++)
        {
            var mine = Keys(n, Canonical);
            var mineShape = Keys(n, Shape);
            if (mine.A == null || mine.B == null) continue;
            double Score(bool turn)
            {
                var (a, b) = turn ? (mine.B, mine.A) : (mine.A, mine.B);
                var (sa, sb) = turn ? (mineShape.B, mineShape.A) : (mineShape.A, mineShape.B);
                return (a == first.A ? 1 : sa == firstShape.A ? 0.5 : 0) + (b == first.B ? 1 : sb == firstShape.B ? 0.5 : 0);
            }
            swapped[n] = Score(true) > Score(false);
        }
        return swapped;
    }

    private static (string Node, int Output) Split(State state, List<Item> items, List<string> keys)
    {
        var candidates = state.Defaults.Keys
            .Concat(items.SelectMany(i => i.Graph.Permutation.Switches.Keys))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(s => items.Select(i => Value(state, i.Graph, s)).Distinct().Count() > 1)
            .ToList();

        if (candidates.Count == 0)
        {
            var sources = string.Join(", ", items.Select(i => i.Graph.Permutation.Source).Distinct());
            state.Warnings.Add($"{items[0].Pin}: {sources} differ with the same static switches (another static parameter or a quality level decides); the first one was kept");
            var first = items[0];
            return first.Node == null ? (DefaultPin(state, first.Pin), 0) : (Copy(state, first.Graph, first.Node), first.Output);
        }

        /* The switch that leaves each side most alike: fewest different kinds of node at the top first,
         * since a side whose permutations share their top node merges below it, then fewest different
         * results */
        string ShapeOf(Item i) => i.Node == null ? "default:" + i.Pin : Shape(i.Graph, i.Node) + "#" + i.Output;
        (int Shapes, int Results) Score(string s)
        {
            var sides = items.Select((i, n) => (i, n)).GroupBy(x => Value(state, x.i.Graph, s)).ToList();
            return (sides.Sum(g => g.Select(x => ShapeOf(x.i)).Distinct().Count()), sides.Sum(g => g.Select(x => keys[x.n]).Distinct().Count()));
        }
        string Partition(string s) => string.Concat(items.Select(i => Value(state, i.Graph, s) ? '1' : '0'));

        var best = candidates.Select(Score).Min();
        var tied = candidates.Where(s => Score(s) == best).ToList();
        var chosen = tied[0];
        if (tied.Count > 1)
        {
            HashSet<string> Side(string s, bool value) => items.Where(i => i.Node != null && Value(state, i.Graph, s) == value)
                .SelectMany(i => ParameterNames(i.Graph, i.Node!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            (int Wired, int Grouped) Evidence(string s)
            {
                if (!state.Wiring.TryGetValue(s, out var w)) return (0, 0);
                var (whenOn, whenOff) = (Side(s, true), Side(s, false));
                var wired = w.True.Count(p => whenOn.Contains(p) && !whenOff.Contains(p)) + w.False.Count(p => whenOff.Contains(p) && !whenOn.Contains(p));
                var grouped = w.Group.Count(p => whenOn.Contains(p) != whenOff.Contains(p));
                return (wired, grouped);
            }
            var evidence = tied.Select(s => (Switch: s, Score: Evidence(s))).OrderByDescending(x => x.Score.Wired).ThenByDescending(x => x.Score.Grouped).ToList();
            if (evidence[0].Score != evidence[1].Score)
            {
                tied = [evidence[0].Switch, ..tied.Where(t => t != evidence[0].Switch)];
                chosen = tied[0];
                var reason = evidence[0].Score.Wired > evidence[1].Score.Wired ? "the cooked material wires it to the parameters that differ" : "the parameters that differ are in its group";
                state.Warnings.Add($"{items[0].Pin}: {string.Join(", ", tied)} split the permutations alike; {chosen} was chosen because {reason}");
                goto Build;
            }
            var context = Tokens(items[0].Pin).Concat(items.Where(i => i.Node != null)
                .SelectMany(i => ParameterNames(i.Graph, i.Node!)).SelectMany(Tokens)).ToHashSet();
            var ranked = tied.Select(s => (Switch: s, Match: Tokens(s).Count(t => context.Any(c => c.StartsWith(t) || t.StartsWith(c))))).OrderByDescending(x => x.Match).ToList();
            chosen = ranked[0].Switch;
            var how = ranked[0].Match > ranked[1].Match ? "by its name, which matches the pin or the parameters it gates" : "arbitrarily, nothing tells them apart";
            var same = tied.Select(Partition).Distinct().Count() == 1 || tied.Select(Partition).Select(p => p.Replace('0', 'x').Replace('1', '0').Replace('x', '1')).Concat([Partition(tied[0])]).Distinct().Count() <= 2 && tied.All(t => Partition(t) == Partition(tied[0]) || Partition(t) == new string(Partition(tied[0]).Select(c => c == '0' ? '1' : '0').ToArray()));
            state.Warnings.Add(same
                ? $"{items[0].Pin}: every instance sets {string.Join(", ", tied)} together, so the shaders can't tell which one gates this; {chosen} was chosen {how}"
                : $"{items[0].Pin}: {string.Join(", ", tied)} explain the difference equally well; {chosen} was chosen {how}");
        }

        Build:
        state.UsedSwitches.Add(chosen);
        var onItems = items.Where(i => Value(state, i.Graph, chosen)).ToList();
        var offItems = items.Where(i => !Value(state, i.Graph, chosen)).ToList();
        var a = MergeItems(state, onItems);
        var b = MergeItems(state, offItems);
        var key = $"switch:{chosen}|{a.Node}:{a.Output}|{b.Node}:{b.Output}";
        if (state.Memo.TryGetValue(key, out var existing)) return existing;

        var properties = new JObject
        {
            ["ParameterName"] = chosen,
            ["DefaultValue"] = state.Defaults.TryGetValue(chosen, out var d) && d,
            ["A"] = new JObject { ["Expression"] = Placeholder(a.Node), ["OutputIndex"] = a.Output },
            ["B"] = new JObject { ["Expression"] = Placeholder(b.Node), ["OutputIndex"] = b.Output }
        };
        if (state.BaseParameters.TryGetValue(chosen, out var baseSwitch))
            foreach (var field in SwitchIdentity)
                if (baseSwitch["Properties"]?[field] is { } value)
                    properties[field] = value.DeepClone();
        var built = Add(state, "MaterialExpressionStaticSwitchParameter", properties);
        state.Memo[key] = (built.Name, 0);
        return (built.Name, 0);
    }

    private static readonly string[] SwitchIdentity = ["ExpressionGUID", "Group", "SortPriority", "Desc"];

    private static bool Value(State state, Graph graph, string name)
        => graph.Permutation.Switches.TryGetValue(name, out var v) ? v : state.Defaults.TryGetValue(name, out var d) && d;

    private static IEnumerable<string> ParameterNames(Graph graph, string node)
    {
        foreach (var name in Reachable(graph, [node]))
            if (graph.Nodes[name]["Properties"]?["ParameterName"] is JValue { Type: JTokenType.String } parameter)
                yield return (string) parameter!;
    }

    private static readonly HashSet<string> NoiseTokens = ["use", "is", "enable", "enabled", "bool", "switch", "tex", "texture", "map", "the", "b"];

    private static readonly Dictionary<string, string[]> PinAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BaseColor"] = ["diffuse", "albedo", "colour", "color", "base"],
        ["AmbientOcclusion"] = ["ao", "occlusion"],
        ["EmissiveColor"] = ["emissive", "emis", "glow"],
        ["Metallic"] = ["metal", "metalness", "metallic"],
        ["Opacity"] = ["opacity", "alpha"],
        ["OpacityMask"] = ["opacity", "alpha", "mask"],
        ["Normal"] = ["normal", "nrm"],
        ["Roughness"] = ["roughness", "rough"],
        ["Specular"] = ["specular", "spec"]
    };

    private static IEnumerable<string> Tokens(string text)
    {
        if (PinAliases.TryGetValue(text, out var aliases)) return aliases;
        return Regex.Split(Regex.Replace(text, "(?<=[a-z0-9])(?=[A-Z])", " "), "[^A-Za-z0-9]+")
            .Select(t => t.ToLowerInvariant()).Where(t => t.Length > 1 && !NoiseTokens.Contains(t));
    }

    private static string Copy(State state, Graph graph, string node)
    {
        var key = "copy:" + Canonical(graph, node);
        if (state.Memo.TryGetValue(key, out var existing)) return existing.Node;
        if (!state.Copying.Add((graph.Index, node))) throw new InvalidOperationException($"{graph.Permutation.Source}'s graph loops back through {node}");
        var properties = (JObject) graph.Nodes[node]["Properties"]!.DeepClone();
        properties.Remove(EditorX);
        properties.Remove(EditorY);
        ApplyBaseParameter(state, graph.Types[node], properties);
        foreach (var (_, input) in Inputs(properties).ToList())
        {
            if (NodeOf(input) is not { } child || !graph.Nodes.ContainsKey(child)) continue;
            input["Expression"] = Placeholder(Copy(state, graph, child));
        }
        var built = Add(state, graph.Types[node], properties);
        state.Memo[key] = (built.Name, 0);
        state.Copying.Remove((graph.Index, node));
        return built.Name;
    }

    /* A parameter keeps the base material's default wherever the base material has it */
    private static void ApplyBaseParameter(State state, string type, JObject properties)
    {
        if (properties["ParameterName"] is not JValue { Type: JTokenType.String } name) return;
        if (!state.BaseParameters.TryGetValue((string) name!, out var baseNode)) return;
        var baseProperties = (JObject) baseNode["Properties"]!;
        foreach (var field in ParameterValueFields)
        {
            if (baseProperties[field] is { } value) properties[field] = value.DeepClone();
        }
    }

    private static string DefaultPin(State state, string pin)
    {
        var key = "default:" + pin;
        if (state.Memo.TryGetValue(key, out var existing)) return existing.Node;
        float[] value = pin switch
        {
            "Specular" or "Roughness" => [0.5f],
            "AmbientOcclusion" or "Opacity" or "OpacityMask" => [1f],
            "Metallic" => [0f],
            "Normal" => [0f, 0f, 1f],
            _ => [0f, 0f, 0f]
        };
        var built = value.Length == 1
            ? Add(state, "MaterialExpressionConstant", new JObject { ["R"] = value[0] })
            : Add(state, "MaterialExpressionConstant3Vector", new JObject { ["Constant"] = new JObject { ["R"] = value[0], ["G"] = value[1], ["B"] = value[2], ["A"] = 0f } });
        state.Memo[key] = (built.Name, 0);
        return built.Name;
    }

    private static Built Add(State state, string type, JObject properties)
    {
        var shortType = type.StartsWith("MaterialExpression") ? type["MaterialExpression".Length..] : type;
        var count = state.Counters.TryGetValue(shortType, out var c) ? c : 0;
        state.Counters[shortType] = count + 1;
        var built = new Built { Name = $"{shortType}_{count}", Type = type, Properties = properties };
        state.Nodes.Add(built);
        state.ByName[built.Name] = built;
        return built;
    }

    private static JObject Placeholder(string node) => new() { ["__node"] = node };

    private static IEnumerable<string> Children(Built node)
        => Inputs(node.Properties).Select(x => x.Input["Expression"]?["__node"]?.ToString()).OfType<string>();

    private static void Layout(State state, List<string> roots, List<Built> unconnected)
    {
        var order = new List<string>();
        var visited = new HashSet<string>();
        foreach (var root in roots)
        {
            if (!visited.Add(root)) continue;
            var stack = new Stack<(string Name, IEnumerator<string> Children)>();
            stack.Push((root, Children(state.ByName[root]).Distinct().GetEnumerator()));
            while (stack.Count > 0)
            {
                var (name, children) = stack.Peek();
                if (children.MoveNext())
                {
                    if (visited.Add(children.Current)) stack.Push((children.Current, Children(state.ByName[children.Current]).Distinct().GetEnumerator()));
                    continue;
                }
                stack.Pop();
                order.Add(name);
            }
        }

        var depth = new Dictionary<string, int>();
        foreach (var root in roots) depth[root] = 1;
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var name = order[i];
            if (!depth.TryGetValue(name, out var d)) continue;
            foreach (var child in Children(state.ByName[name]))
                if (!depth.TryGetValue(child, out var existing) || existing < Math.Min(d + 1, 201))
                    depth[child] = Math.Min(d + 1, 201);
        }

        var rows = new Dictionary<int, int>();
        var deepest = 1;
        foreach (var node in state.Nodes.Except(unconnected))
        {
            var d = depth.TryGetValue(node.Name, out var v) ? v : 1;
            deepest = Math.Max(deepest, d);
            var row = rows.TryGetValue(d, out var r) ? r : 0;
            node.Properties[EditorX] = -320 * d;
            node.Properties[EditorY] = row;
            rows[d] = row + Height(node);
        }

        var y = 0;
        foreach (var node in unconnected)
        {
            node.Properties[EditorX] = -320 * deepest - 480;
            node.Properties[EditorY] = y;
            y += Height(node);
        }
    }

    private static int Height(Built node)
        => node.Type.Contains("TextureSample") || node.Type.EndsWith("Custom") ? 260 : node.Type.EndsWith("Parameter") ? 120 : 90;

    private static JObject Serialize(State state, JObject pins, string materialName, string materialPath)
    {
        var index = state.Nodes.Select((n, i) => (n.Name, i)).ToDictionary(x => x.Name, x => x.i + 1);
        JObject Reference(string name) => new()
        {
            ["ObjectName"] = $"{state.ByName[name].Type}'{materialName}:{name}'",
            ["ObjectPath"] = $"{materialPath}.{index[name]}"
        };

        void Resolve(JToken token)
        {
            foreach (var (_, input) in Inputs(token).ToList())
                if (input["Expression"]?["__node"]?.ToString() is { } name)
                {
                    input["Expression"] = Reference(name);

                    /* An input made here for a switch carries no channels of its own, and the output it
                     * names compiles to the whole RGBA unless the input says which part it wants */
                    if (input["Mask"] == null && state.ByName.TryGetValue(name, out var target)
                        && MaterialGraphEmitter.OutputMask(target.Type["MaterialExpression".Length..], input.Value<int?>("OutputIndex") ?? 0) is { } mask)
                    {
                        input["Mask"] = 1;
                        input["MaskR"] = mask[0] ? 1 : 0;
                        input["MaskG"] = mask[1] ? 1 : 0;
                        input["MaskB"] = mask[2] ? 1 : 0;
                        input["MaskA"] = mask[3] ? 1 : 0;
                    }
                }
        }

        foreach (var node in state.Nodes) Resolve(node.Properties);
        Resolve(pins);
        pins["ExpressionCollection"] = new JObject { ["Expressions"] = new JArray(state.Nodes.Select(n => Reference(n.Name))) };

        var exports = new JArray
        {
            new JObject
            {
                ["Type"] = "MaterialEditorOnlyData",
                ["Name"] = materialName + "EditorOnlyData",
                ["Outer"] = materialName,
                ["Properties"] = pins
            }
        };
        foreach (var node in state.Nodes)
        {
            exports.Add(new JObject
            {
                ["Type"] = node.Type,
                ["Name"] = node.Name,
                ["Outer"] = materialName,
                ["Class"] = $"UScriptClass'{node.Type}'",
                ["Properties"] = node.Properties
            });
        }

        var summary = $"static switches rebuilt from {state.Graphs.Count} permutation(s) ({string.Join(", ", state.Graphs.Select(g => g.Permutation.Source))})"
                      + (state.UsedSwitches.Count > 0 ? ": " + string.Join(", ", state.UsedSwitches) : ": none of them differ");
        var warnings = state.Graphs[0].Permutation.Graph["warnings"]?.Values<string>().OfType<string>()
            .Where(w => !w.Contains("the compiled shader never reads")).ToList() ?? [];

        /* A parameter the base graph left unconnected may be one the switches just put back */
        for (var i = warnings.Count - 1; i >= 0; i--)
        {
            const string marker = "were added unconnected: ";
            var at = warnings[i].IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) continue;
            var left = warnings[i][(at + marker.Length)..].Split(", ").Where(n => !state.UsedSwitches.Contains(n)).ToList();
            if (left.Count == 0) warnings.RemoveAt(i);
            else warnings[i] = $"{left.Count} parameter(s) the cooked material keeps but the rebuilt graph does not use were added unconnected: {string.Join(", ", left)}";
        }
        warnings.Insert(0, summary);
        warnings.AddRange(state.Warnings);
        return new JObject { ["exports"] = exports, ["warnings"] = new JArray(warnings.Distinct()) };
    }
}
