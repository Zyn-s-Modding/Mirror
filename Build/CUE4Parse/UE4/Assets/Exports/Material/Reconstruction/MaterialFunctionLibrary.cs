// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Shaders.Dxbc;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public sealed class MaterialFunctionGraph
{
    public required string Path;
    public required string Name;
    public readonly Dictionary<string, JObject> Properties = new();
    public readonly Dictionary<string, string> Types = new();
    public readonly List<string> Inputs = [];
    public readonly List<string> Outputs = [];

    public string InputType(int index) => (string?) Properties[Inputs[index]]["InputType"] ?? "FunctionInput_Vector3";
}

public sealed class FunctionPattern
{
    public required MaterialFunctionGraph Graph;
    public required int[] InputLanes;
    public required bool[] StaticValues;
    public required Sx[]?[] Outputs;
    public required int[] OutputOps;
    public required int[][] LaneOps;
    public required string?[]?[] DefaultSemantics;
    public int Variant;
}

public sealed class MaterialFunctionLibrary
{
    public const string WildcardCategory = "fnin";
    public const string SemanticCategory = "sem";
    public const int TextureInput = 0;
    public const int StaticInput = -1;
    public const int UnsupportedInput = -2;
    public const int FixedTextureKey = 1 << 16;

    private sealed record Mount(string Prefix, IFileProvider Provider, string Root, int Engine);

    private readonly List<Mount> _mounts;
    private readonly Dictionary<string, MaterialFunctionGraph?> _graphs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<FunctionPattern>> _patterns = new(StringComparer.OrdinalIgnoreCase);

    public readonly SxFactory Factory = new();
    public readonly object Sync = new();

    private MaterialFunctionLibrary(List<Mount> mounts)
    {
        _mounts = mounts;
    }

    private static readonly (string Prefix, string[] Folder)[] EngineMounts =
    [
        ("/Engine/Functions/", ["Engine", "Content", "Functions"]),
        ("/Water/", ["Engine", "Plugins", "Experimental", "Water", "Content"]),
        ("/InterchangeAssets/", ["Engine", "Plugins", "Interchange", "Assets", "Content"])
    ];

    public static MaterialFunctionLibrary? ForEngine(string engineDirectory, VersionContainer versions) => ForEngines([(engineDirectory, versions)]);

    /* The engines are tried in order. A game's engine functions are not always the stock ones of its
     * version, so every engine's copy of a function is matched against the shaders, the first one's
     * taken when more than one fits */
    public static MaterialFunctionLibrary? ForEngines(IEnumerable<(string Directory, VersionContainer Versions)> engines)
    {
        var mounts = new List<Mount>();
        var index = 0;
        foreach (var (engineDirectory, versions) in engines)
        {
            foreach (var (prefix, folder) in EngineMounts)
            {
                var directory = System.IO.Path.Combine([engineDirectory, ..folder]);
                if (!Directory.Exists(directory)) continue;
                var provider = new DefaultFileProvider(directory, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
                provider.Initialize();
                provider.Mount();
                mounts.Add(new Mount(prefix, provider, folder[^1], index));
            }
            index++;
        }
        return mounts.Count == 0 ? null : new MaterialFunctionLibrary(mounts);
    }

    private Mount? MountFor(string path) => _mounts.FirstOrDefault(m => path.StartsWith(m.Prefix, StringComparison.OrdinalIgnoreCase));

    public bool Covers(string path) => MountFor(path) != null;

    public static string PackagePath(string path)
    {
        var dot = path.LastIndexOf('.');
        var slash = path.LastIndexOf('/');
        path = dot > slash ? path[..dot] : path;
        return MountedPath(path);
    }

    /* A legacy package resolves an import to the file it lives in (Engine/Content/Functions/...,
     * Engine/Plugins/.../Water/Content/...) rather than to the mount point the engine names it by
     * (/Engine/Functions/..., /Water/...). The library and the emitted references use the mount. */
    public static string MountedPath(string path)
    {
        if (path.StartsWith('/')) return path;
        var content = path.IndexOf("/Content/", StringComparison.OrdinalIgnoreCase);
        if (content < 0) return path;
        var root = path[..content];
        var rest = path[(content + "/Content/".Length)..];
        /* The project's own content is /Game, a plugin's is named for the plugin */
        var mount = root.Equals("Engine", StringComparison.OrdinalIgnoreCase) ? "Engine"
            : !root.Contains('/') ? "Game"
            : root[(root.LastIndexOf('/') + 1)..];
        return "/" + mount + "/" + rest;
    }

    public MaterialFunctionGraph? Graph(string path)
    {
        path = PackagePath(path);
        lock (Sync)
        {
            if (_graphs.TryGetValue(path, out var cached)) return cached;
            var graph = Graphs(path).FirstOrDefault();
            _graphs[path] = graph;
            return graph;
        }
    }

    private readonly Dictionary<string, List<MaterialFunctionGraph>> _allGraphs = new(StringComparer.OrdinalIgnoreCase);

    private List<MaterialFunctionGraph> Graphs(string path)
    {
        if (_allGraphs.TryGetValue(path, out var cached)) return cached;
        var graphs = new List<MaterialFunctionGraph>();
        foreach (var mount in _mounts.Where(m => path.StartsWith(m.Prefix, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (Load(path, mount) is { } graph) graphs.Add(graph);
            }
            catch
            {
                /* A copy that does not read is one the other engines stand in for */
            }
        }
        _allGraphs[path] = graphs;
        return graphs;
    }

    private MaterialFunctionGraph? Load(string path, Mount mount)
    {
        var relative = mount.Root + "/" + path[mount.Prefix.Length..] + ".uasset";
        if (!mount.Provider.TryLoadPackage(relative, out var package)) return null;
        var graph = new MaterialFunctionGraph { Path = path, Name = path[(path.LastIndexOf('/') + 1)..] };
        foreach (var export in package.GetExports())
        {
            if (!export.ExportType.StartsWith("MaterialExpression")) continue;
            var json = JObject.Parse(JsonConvert.SerializeObject(export));
            graph.Properties[export.Name] = json["Properties"] as JObject ?? new JObject();
            graph.Types[export.Name] = export.ExportType["MaterialExpression".Length..];
        }

        float Priority(string name) => (float?) graph.Properties[name]["SortPriority"] ?? 0;
        float EditorY(string name) => (float?) graph.Properties[name]["MaterialExpressionEditorY"] ?? 0;
        graph.Inputs.AddRange(graph.Types.Where(t => t.Value == "FunctionInput").Select(t => t.Key).OrderBy(Priority).ThenBy(EditorY));
        graph.Outputs.AddRange(graph.Types.Where(t => t.Value == "FunctionOutput").Select(t => t.Key).OrderBy(Priority).ThenBy(EditorY));
        return graph;
    }

    public IReadOnlyList<FunctionPattern> Patterns(string path)
    {
        path = PackagePath(path);
        lock (Sync)
        {
            if (_patterns.TryGetValue(path, out var cached)) return cached;
            var list = Graphs(path).SelectMany(BuildPatterns).ToList();
            _patterns[path] = list;
            return list;
        }
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MaterialFunctionGraph, List<FunctionPattern>> _graphPatterns = new();

    /* For a graph the library did not load itself: a game function reversed from its callers */
    public IReadOnlyList<FunctionPattern> PatternsFor(MaterialFunctionGraph graph)
    {
        lock (Sync)
        {
            if (_graphPatterns.TryGetValue(graph, out var cached)) return cached;
            var list = BuildPatterns(graph);
            _graphPatterns.Add(graph, list);
            return list;
        }
    }

    private List<FunctionPattern> BuildPatterns(MaterialFunctionGraph graph)
    {
        var list = new List<FunctionPattern>();
        var lanes = graph.Inputs.Select((_, i) => Lanes(graph.InputType(i))).ToArray();
        var statics = Enumerable.Range(0, lanes.Length).Where(i => lanes[i] == StaticInput).ToArray();
        if (statics.Length > 3) return list;
        for (var variant = 0; variant < 1 << statics.Length; variant++)
        {
            var values = new bool[lanes.Length];
            for (var s = 0; s < statics.Length; s++) values[statics[s]] = (variant >> s & 1) != 0;
            list.Add(Build(graph, lanes, values, variant, false));
        }

        /* A call that leaves an input at its default has that value folded in by the shader compiler,
         * so 512 / 512 is gone from the code and the wildcard standing for it has nothing to match.
         * Each variant is tried again with such inputs held at their defaults; a call found that way
         * leaves them unconnected. Ranked after the open ones, which bind more. */
        if (Enumerable.Range(0, lanes.Length).Any(i => FoldedDefault(graph, i, lanes[i]) != null))
            for (var variant = 0; variant < 1 << statics.Length; variant++)
                list.Add(Build(graph, lanes, list[variant].StaticValues, (1 << statics.Length) + variant, true));

        /* What an If computes, arithmetic on its result with constants is spread by the compiler over
         * its branches, where it folds: 1 - (c ? x : 1) is compiled as c ? 1 - x : 0, and a negation
         * goes onto the operand it modifies. A pattern whose outputs read differently in that form is
         * tried in it as well. */
        var built = list.Count;
        for (var i = 0; i < built; i++)
            if (Distributed(list[i], built + i) is { } spread)
                list.Add(spread);
        return list;
    }

    public static int Lanes(string inputType) => inputType switch
    {
        "FunctionInput_Scalar" => 1,
        "FunctionInput_Vector2" => 2,
        "FunctionInput_Vector3" => 3,
        "FunctionInput_Vector4" => 4,
        "FunctionInput_Texture2D" => TextureInput,
        "FunctionInput_StaticBool" => StaticInput,
        _ => UnsupportedInput
    };

    /* The constant an input takes when nothing is connected to it, where that is a plain value */
    private Sx[]? FoldedDefault(MaterialFunctionGraph graph, int input, int lanes)
    {
        var properties = graph.Properties[graph.Inputs[input]];
        if (lanes <= 0 || (bool?) properties["bUsePreviewValueAsDefault"] != true || properties["Preview"]?["Expression"] is JObject) return null;
        var preview = properties["PreviewValue"] as JObject;
        var values = new[] { (float?) preview?["X"] ?? 0, (float?) preview?["Y"] ?? 0, (float?) preview?["Z"] ?? 0, (float?) preview?["W"] ?? 0 };
        return values.Take(lanes).Select(Factory.Float).ToArray();
    }

    private FunctionPattern Build(MaterialFunctionGraph graph, int[] lanes, bool[] statics, int variant, bool folded)
    {
        var top = new Frame(graph, null);
        for (var i = 0; i < graph.Inputs.Count; i++)
        {
            if (folded && FoldedDefault(graph, i, lanes[i]) is { } constant)
            {
                top.Inputs[graph.Inputs[i]] = new PValue(constant);
                continue;
            }
            var value = lanes[i] switch
            {
                > 0 => new PValue(Enumerable.Range(0, lanes[i]).Select(l => Factory.Leaf(WildcardCategory, i, l)).ToArray()),
                TextureInput => new PValue([]) { Texture = i },
                StaticInput => new PValue([]) { Static = statics[i] },
                _ => null
            };
            if (value != null) top.Inputs[graph.Inputs[i]] = value;
        }

        var outputs = new Sx[]?[graph.Outputs.Count];
        var ops = new int[graph.Outputs.Count];
        var laneOps = new int[graph.Outputs.Count][];
        for (var o = 0; o < outputs.Length; o++)
        {
            try
            {
                var value = Input(top, graph.Properties[graph.Outputs[o]], "A");
                if (value == null || value.Texture >= 0 || value.Static != null || value.Lanes.Length == 0) continue;
                outputs[o] = value.Lanes;
                laneOps[o] = value.Lanes.Select(CountOps).ToArray();
                ops[o] = laneOps[o].Max();
            }
            catch (UnsupportedNode)
            {
            }
        }

        var defaults = new string?[]?[graph.Inputs.Count];
        for (var i = 0; i < defaults.Length; i++)
        {
            var properties = graph.Properties[graph.Inputs[i]];
            if (lanes[i] <= 0 || (bool?) properties["bUsePreviewValueAsDefault"] != true) continue;
            try
            {
                var preview = Input(new Frame(graph, null), properties, "Preview");
                if (preview != null && preview.Lanes.Length > 0)
                    defaults[i] = Broadcast(preview.Lanes, lanes[i]).Select(l => l.IsLeaf(SemanticCategory) ? l.Label : null).ToArray();
            }
            catch (UnsupportedNode)
            {
            }
        }

        for (var o = 0; o < laneOps.Length; o++) laneOps[o] ??= [];
        return new FunctionPattern { Graph = graph, InputLanes = lanes, StaticValues = statics, Outputs = outputs, OutputOps = ops, LaneOps = laneOps, DefaultSemantics = defaults, Variant = variant };
    }

    private FunctionPattern? Distributed(FunctionPattern pattern, int variant)
    {
        var memo = new Dictionary<int, Sx>();
        var changed = false;
        var outputs = pattern.Outputs.Select(lanes => lanes?.Select(l =>
        {
            var spread = Factory.Rewrite(l, Spread, memo);
            changed |= spread != l;
            return spread;
        }).ToArray()).ToArray();
        if (!changed) return null;
        var laneOps = outputs.Select(lanes => lanes?.Select(CountOps).ToArray() ?? []).ToArray();
        return new FunctionPattern
        {
            Graph = pattern.Graph, InputLanes = pattern.InputLanes, StaticValues = pattern.StaticValues, Outputs = outputs,
            OutputOps = laneOps.Select(o => o.Length == 0 ? 0 : o.Max()).ToArray(), LaneOps = laneOps,
            DefaultSemantics = pattern.DefaultSemantics, Variant = variant
        };
    }

    /* neg, and add or mul with a constant, taken into a select that has a constant arm; and a negation
     * of a quotient or of a product with a constant put on its variable operand, where the compiler
     * keeps it as a source modifier: -(x / r) is compiled as (1 / r) * -x */
    private Sx? Spread(Sx n)
    {
        if (n.Kind != SxKind.Op) return null;
        if (n.Op == "neg" && n.Args[0].Is("div") && !n.Args[0].Args[0].IsConst)
            return Factory.Op("div", Factory.Op("neg", n.Args[0].Args[0]), n.Args[0].Args[1]);
        if (n.Op == "neg" && n.Args[0].Is("mul") && n.Args[0].Args.Length == 2)
            for (var i = 0; i < 2; i++)
                if (n.Args[0].Args[1 - i].IsConst && !n.Args[0].Args[i].IsConst)
                    return Factory.Op("mul", Factory.Op("neg", n.Args[0].Args[i]), n.Args[0].Args[1 - i]);
        if (n.Op == "neg" && Spreadable(n.Args[0]) is { } s0)
            return Factory.Select(s0.Args[0], Factory.Op("neg", s0.Args[1]), Factory.Op("neg", s0.Args[2]));
        if (n.Op is "add" or "mul" && n.Args.Length == 2)
            for (var i = 0; i < 2; i++)
                if (n.Args[1 - i].IsConst && Spreadable(n.Args[i]) is { } select)
                {
                    var k = n.Args[1 - i];
                    return Factory.Select(select.Args[0], Factory.Op(n.Op, select.Args[1], k), Factory.Op(n.Op, select.Args[2], k));
                }
        return null;
    }

    private Sx? Spreadable(Sx x)
    {
        /* Spread the inner ones first so a nested If folds at every level */
        var spread = Factory.Rewrite(x, Spread);
        return spread.Is("select") && spread.Args.Length == 3 && (spread.Args[1].IsConst || spread.Args[2].IsConst || Spreadable(spread.Args[1]) != null || Spreadable(spread.Args[2]) != null) ? spread : null;
    }

    private static int CountOps(Sx root)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>();
        stack.Push(root);
        var count = 0;
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (n.Kind == SxKind.Sample) count += 2;
            else if (n.Kind == SxKind.Op && n.Op != "neg") count++;
            foreach (var a in n.Args) stack.Push(a);
        }
        return count;
    }

    private sealed class UnsupportedNode(string type) : Exception(type);

    private sealed class PValue(Sx[] lanes)
    {
        public readonly Sx[] Lanes = lanes;
        public int Texture = -1;
        public bool? Static;
    }

    private sealed class Frame(MaterialFunctionGraph graph, Frame? parent)
    {
        public readonly MaterialFunctionGraph Graph = graph;
        public readonly Frame? Parent = parent;
        public readonly Dictionary<string, PValue?> Inputs = new();
        public readonly Dictionary<string, PValue> Memo = new();
        public int Depth => Parent == null ? 0 : Parent.Depth + 1;
    }

    private static string? ExpressionName(JToken? input)
    {
        if (input?["Expression"] is not JObject expression) return null;
        var name = (string?) expression["ObjectName"];
        if (name == null) return null;
        var colon = name.LastIndexOf(':');
        return colon < 0 ? null : name[(colon + 1)..].TrimEnd('\'');
    }

    private PValue? Input(Frame frame, JObject properties, string pin)
    {
        var input = properties[pin];
        var name = ExpressionName(input);
        if (name == null || !frame.Graph.Properties.ContainsKey(name)) return null;
        var output = (int?) input!["OutputIndex"] ?? 0;
        var value = Evaluate(frame, name, output);
        var flags = new[] { "MaskR", "MaskG", "MaskB", "MaskA" };
        /* Mask and its channels are 0 or 1. An editor package of an older engine can read with other
         * values there, a mask that selects nothing, which is not a mask at all */
        var channels = flags.Select(f => (int?) input[f] ?? 0).ToArray();
        if (((int?) input["Mask"] ?? 0) == 1 && channels.All(c => c is 0 or 1) && channels.Any(c => c == 1) && value.Lanes.Length > 0)
        {
            var selected = new List<Sx>();
            for (var c = 0; c < 4; c++)
                if (((int?) input[flags[c]] ?? 0) != 0)
                {
                    if (c >= value.Lanes.Length) throw new UnsupportedNode("mask");
                    selected.Add(value.Lanes[c]);
                }
            return new PValue(selected.ToArray()) { Texture = value.Texture, Static = value.Static };
        }
        return value;
    }

    private Sx[] Lanes(Frame frame, JObject properties, string pin, string constant, float fallback)
    {
        var value = Input(frame, properties, pin);
        if (value != null)
        {
            if (value.Lanes.Length == 0) throw new UnsupportedNode("non-numeric input");
            return value.Lanes;
        }
        return [Factory.Float((float?) properties[constant] ?? fallback)];
    }

    private Sx[] Required(Frame frame, JObject properties, string pin)
    {
        var value = Input(frame, properties, pin);
        if (value == null || value.Lanes.Length == 0) throw new UnsupportedNode("missing " + pin);
        return value.Lanes;
    }

    private static Sx[] Broadcast(Sx[] a, int count) => a.Length == count ? a : a.Length == 1 ? Enumerable.Repeat(a[0], count).ToArray() : a.Length > count ? a.Take(count).ToArray() : throw new UnsupportedNode("width");

    private Sx[] Zip(Sx[] a, Sx[] b, Func<Sx, Sx, Sx> op)
    {
        var count = Math.Max(a.Length, b.Length);
        if (a.Length != b.Length && a.Length != 1 && b.Length != 1) throw new UnsupportedNode("width");
        a = Broadcast(a, count);
        b = Broadcast(b, count);
        return Enumerable.Range(0, count).Select(i => op(a[i], b[i])).ToArray();
    }

    private Sx Lerp(Sx a, Sx b, Sx t) => Factory.Op("add", a, Factory.Op("mul", t, Factory.Op("add", b, Factory.Op("neg", a))));

    private PValue Evaluate(Frame frame, string name, int output)
    {
        var key = name + ":" + output;
        if (frame.Memo.TryGetValue(key, out var memo)) return memo;
        if (frame.Depth > 8) throw new UnsupportedNode("depth");
        var value = EvaluateNode(frame, name, output);
        frame.Memo[key] = value;
        return value;
    }

    private PValue EvaluateNode(Frame frame, string name, int output)
    {
        var p = frame.Graph.Properties[name];
        var type = frame.Graph.Types[name];
        var f = Factory;
        Sx[] Unary(string op) => Required(frame, p, "Input").Select(x => f.Op(op, x)).ToArray();

        switch (type)
        {
            case "FunctionInput":
            {
                if (frame.Inputs.TryGetValue(name, out var bound) && bound != null) return Cast(bound, p);
                if (frame.Parent == null && frame.Inputs.ContainsKey(name)) throw new UnsupportedNode("input type");
                var preview = Input(frame, p, "Preview");
                if (preview != null) return Cast(preview, p);
                var lanes = Lanes((string?) p["InputType"] ?? "FunctionInput_Vector3");
                if (lanes <= 0) throw new UnsupportedNode("default " + p["InputType"]);
                var v = p["PreviewValue"] as JObject;
                var values = new[] { (float?) v?["X"] ?? 0, (float?) v?["Y"] ?? 0, (float?) v?["Z"] ?? 0, (float?) v?["W"] ?? 0 };
                return new PValue(values.Take(lanes).Select(f.Float).ToArray());
            }
            case "FunctionOutput":
            case "Reroute":
                return Input(frame, p, type == "Reroute" ? "Input" : "A") ?? throw new UnsupportedNode("open " + type);
            case "Constant":
                return new PValue([f.Float((float?) p["R"] ?? 0)]);
            case "Constant2Vector":
                return new PValue([f.Float((float?) p["R"] ?? 0), f.Float((float?) p["G"] ?? 0)]);
            case "Constant3Vector":
            case "Constant4Vector":
            {
                var c = p["Constant"] as JObject;
                var values = new[] { (float?) c?["R"] ?? 0, (float?) c?["G"] ?? 0, (float?) c?["B"] ?? 0, (float?) c?["A"] ?? 0 };
                return new PValue(values.Take(type == "Constant3Vector" ? 3 : 4).Select(f.Float).ToArray());
            }
            case "Add":
                return new PValue(Zip(Lanes(frame, p, "A", "ConstA", 0), Lanes(frame, p, "B", "ConstB", 1), (a, b) => f.Op("add", a, b)));
            case "Subtract":
                return new PValue(Zip(Lanes(frame, p, "A", "ConstA", 1), Lanes(frame, p, "B", "ConstB", 1), (a, b) => f.Op("add", a, f.Op("neg", b))));
            case "Multiply":
                return new PValue(Zip(Lanes(frame, p, "A", "ConstA", 0), Lanes(frame, p, "B", "ConstB", 1), (a, b) => f.Op("mul", a, b)));
            case "Divide":
                return new PValue(Zip(Lanes(frame, p, "A", "ConstA", 1), Lanes(frame, p, "B", "ConstB", 2), (a, b) => b.IsConst ? f.Op("mul", a, f.Float(1 / b.Float)) : f.Op("div", a, b)));
            case "Min":
                return new PValue(Zip(Lanes(frame, p, "A", "ConstA", 0), Lanes(frame, p, "B", "ConstB", 1), (a, b) => f.Op("min", a, b)));
            case "Max":
                return new PValue(Zip(Lanes(frame, p, "A", "ConstA", 0), Lanes(frame, p, "B", "ConstB", 1), (a, b) => f.Op("max", a, b)));
            case "LinearInterpolate":
            {
                var a = Lanes(frame, p, "A", "ConstA", 0);
                var b = Lanes(frame, p, "B", "ConstB", 1);
                var t = Lanes(frame, p, "Alpha", "ConstAlpha", 0.5f);
                var count = Math.Max(a.Length, Math.Max(b.Length, t.Length));
                a = Broadcast(a, count);
                b = Broadcast(b, count);
                t = Broadcast(t, count);
                return new PValue(Enumerable.Range(0, count).Select(i => Lerp(a[i], b[i], t[i])).ToArray());
            }
            case "Clamp":
            {
                var x = Required(frame, p, "Input");
                var min = Lanes(frame, p, "Min", "MinDefault", 0);
                var max = Lanes(frame, p, "Max", "MaxDefault", 1);
                var mode = (string?) p["ClampMode"] ?? "CMODE_Clamp";
                if (mode.EndsWith("CMODE_Clamp") && min.Length == 1 && max.Length == 1 && min[0].IsFloat(0) && max[0].IsFloat(1))
                    return new PValue(x.Select(l => f.Op("saturate", l)).ToArray());
                var r = x;
                if (!mode.EndsWith("CMODE_ClampMax")) r = Zip(r, min, (a, b) => f.Op("max", a, b));
                if (!mode.EndsWith("CMODE_ClampMin")) r = Zip(r, max, (a, b) => f.Op("min", a, b));
                return new PValue(r);
            }
            case "Saturate": return new PValue(Unary("saturate"));
            case "Abs": return new PValue(Unary("abs"));
            case "Frac": return new PValue(Unary("frc"));
            case "Floor": return new PValue(Unary("round_ni"));
            case "Ceil": return new PValue(Unary("round_pi"));
            case "Round": return new PValue(Unary("round_ne"));
            case "Truncate": return new PValue(Unary("round_z"));
            case "SquareRoot": return new PValue(Unary("sqrt"));
            case "Logarithm2": return new PValue(Required(frame, p, "X").Select(x => f.Op("log", x)).ToArray());
            case "ConstantBiasScale":
            {
                var bias = f.Float((float?) p["Bias"] ?? 1);
                var scale = f.Float((float?) p["Scale"] ?? 0.5f);
                return new PValue(Required(frame, p, "Input").Select(x => f.Op("mul", f.Op("add", bias, x), scale)).ToArray());
            }
            case "SphereMask":
            {
                var d = Zip(Required(frame, p, "A"), Required(frame, p, "B"), (a, b) => f.Op("add", a, f.Op("neg", b)));
                var distance = f.Op("sqrt", f.Dot(d, d));
                var radius = Input(frame, p, "Radius")?.Lanes;
                var invRadius = radius is { Length: > 0 }
                    ? f.Op("div", f.Float(1), f.Op("max", f.Float(0.00001f), radius[0]))
                    : f.Float(1 / Math.Max(0.00001f, (float?) p["AttenuationRadius"] ?? 256));
                var hardness = Input(frame, p, "Hardness")?.Lanes;
                var invHardness = hardness is { Length: > 0 }
                    ? f.Op("div", f.Float(1), f.Op("max", f.Op("add", f.Float(1), f.Op("neg", hardness[0])), f.Float(0.00001f)))
                    : f.Float(1 / Math.Max(1 - ((float?) p["HardnessPercent"] ?? 100) * 0.01f, 0.00001f));
                var normalized = f.Op("mul", distance, invRadius);
                return new PValue([f.Op("saturate", f.Op("mul", f.Op("add", f.Float(1), f.Op("neg", normalized)), invHardness))]);
            }
            case "OneMinus": return new PValue(Required(frame, p, "Input").Select(x => f.Op("add", f.Float(1), f.Op("neg", x))).ToArray());
            case "Sine":
            case "Cosine":
            {
                var period = (float?) p["Period"] ?? 1;
                var x = Required(frame, p, "Input");
                if (period > 0) x = x.Select(l => f.Op("mul", l, f.Float(6.28318548f / period))).ToArray();
                return new PValue(x.Select(l => f.Op(type == "Sine" ? "sin" : "cos", l)).ToArray());
            }
            case "Power":
            {
                var b = Required(frame, p, "Base");
                var e = Lanes(frame, p, "Exponent", "ConstExponent", 2);
                return new PValue(Zip(b, e, (x, y) => f.Op("exp", f.Op("mul", f.Op("log", f.Op("max", x, f.Float(0))), y))));
            }
            case "DotProduct":
            {
                var a = Required(frame, p, "A");
                var b = Required(frame, p, "B");
                var count = Math.Max(a.Length, b.Length);
                return new PValue([f.Dot(Broadcast(a, count), Broadcast(b, count))]);
            }
            case "CrossProduct":
            {
                var a = Broadcast(Required(frame, p, "A"), 3);
                var b = Broadcast(Required(frame, p, "B"), 3);
                Sx C(int i, int j) => f.Op("add", f.Op("mul", a[i], b[j]), f.Op("neg", f.Op("mul", a[j], b[i])));
                return new PValue([C(1, 2), C(2, 0), C(0, 1)]);
            }
            case "Normalize":
            {
                var v = Required(frame, p, "VectorInput");
                var scale = f.Op("rsq", f.Dot(v, v));
                return new PValue(v.Select(l => f.Op("mul", l, scale)).ToArray());
            }
            case "Distance":
            {
                var d = Zip(Required(frame, p, "A"), Required(frame, p, "B"), (a, b) => f.Op("add", a, f.Op("neg", b)));
                return new PValue([f.Op("sqrt", f.Dot(d, d))]);
            }
            case "Length":
            {
                var v = Required(frame, p, "Input");
                return new PValue([f.Op("sqrt", f.Dot(v, v))]);
            }
            case "AppendVector":
                return new PValue(Required(frame, p, "A").Concat(Required(frame, p, "B")).ToArray());
            case "ComponentMask":
            {
                var v = Required(frame, p, "Input");
                var selected = new List<Sx>();
                var flags = new[] { "R", "G", "B", "A" };
                for (var c = 0; c < 4; c++)
                    if ((bool?) p[flags[c]] == true)
                    {
                        if (c >= v.Length) throw new UnsupportedNode("mask");
                        selected.Add(v[c]);
                    }
                return new PValue(selected.ToArray());
            }
            case "StaticBool":
                return new PValue([]) { Static = (bool?) p["Value"] ?? false };
            case "StaticSwitch":
            {
                var condition = Input(frame, p, "Value");
                var value = condition?.Static ?? (bool?) p["DefaultValue"] ?? false;
                return Input(frame, p, value ? "A" : "B") ?? throw new UnsupportedNode("open switch");
            }
            case "TextureCoordinate":
            {
                var index = (int?) p["CoordinateIndex"] ?? 0;
                var u = f.Leaf(SemanticCategory, 0, 0, 0, $"uv{index}.0");
                var v = f.Leaf(SemanticCategory, 0, 0, 0, $"uv{index}.1");
                var ut = (float?) p["UTiling"] ?? 1;
                var vt = (float?) p["VTiling"] ?? 1;
                return new PValue([f.Op("mul", u, f.Float(ut)), f.Op("mul", v, f.Float(vt))]);
            }
            case "WorldPosition":
            {
                var mode = ((string?) p["WorldPositionShaderOffset"] ?? "WPT_Default").Split(':').Last() switch
                {
                    "WPT_ExcludeAllShaderOffsets" => 1,
                    "WPT_CameraRelative" => 2,
                    "WPT_CameraRelativeNoOffsets" => 3,
                    _ => 0
                };
                return new PValue(Enumerable.Range(0, 3).Select(c => f.Leaf(SemanticCategory, 0, 0, 0, $"wpos{mode}.{c}")).ToArray());
            }
            case "If":
            {
                /* As 4.20 and later compile it: with an equals pin, abs(A - B) > threshold picks between
                 * A >= B and the equals pin; without one, only A >= B is tested */
                var a = Required(frame, p, "A");
                var b = Lanes(frame, p, "B", "ConstB", 0);
                if (a.Length != 1 || b.Length != 1) throw new UnsupportedNode("if width");
                var greater = Required(frame, p, "AGreaterThanB");
                var less = Required(frame, p, "ALessThanB");
                var equal = Input(frame, p, "AEqualsB")?.Lanes;
                if (equal is { Length: 0 }) throw new UnsupportedNode("if equals");
                var count = Math.Max(greater.Length, Math.Max(less.Length, equal?.Length ?? 1));
                greater = Broadcast(greater, count);
                less = Broadcast(less, count);
                var ge = f.Op("ge", a[0], b[0]);
                if (equal == null) return new PValue(Enumerable.Range(0, count).Select(i => f.Select(ge, greater[i], less[i])).ToArray());
                equal = Broadcast(equal, count);
                var threshold = (float?) p["EqualsThreshold"] ?? 0.00001f;
                var apart = f.Op("lt", f.Float(threshold), f.Op("abs", f.Op("add", a[0], f.Op("neg", b[0]))));
                return new PValue(Enumerable.Range(0, count).Select(i => f.Select(apart, f.Select(ge, greater[i], less[i]), equal[i])).ToArray());
            }
            case "ViewSize":
                return new PValue([f.Leaf(SemanticCategory, 0, 0, 0, "viewsize.0"), f.Leaf(SemanticCategory, 0, 0, 0, "viewsize.1")]);
            case "ScreenPosition":
                /* Its first output, the viewport UV; the pixel position after it is not taken */
                if (output != 0) throw new UnsupportedNode("pixel position");
                return new PValue([f.Leaf(SemanticCategory, 0, 0, 0, "screen.0"), f.Leaf(SemanticCategory, 0, 0, 0, "screen.1")]);
            case "PixelNormalWS":
                return new PValue(Enumerable.Range(0, 3).Select(c => f.Leaf(SemanticCategory, 0, 0, 0, $"pnormal.{c}")).ToArray());
            case "CameraVectorWS":
                return new PValue(Enumerable.Range(0, 3).Select(c => f.Leaf(SemanticCategory, 0, 0, 0, $"camvec.{c}")).ToArray());
            case "VertexNormalWS":
                return new PValue(Enumerable.Range(0, 3).Select(c => f.Leaf(SemanticCategory, 0, 0, 0, $"vnormal.{c}")).ToArray());
            case "Time":
                if ((bool?) p["bOverride_Period"] == true) throw new UnsupportedNode("time period");
                return new PValue([f.Leaf(SemanticCategory, 0, 0, 0, (bool?) p["bIgnorePause"] == true ? "realtime" : "time")]);
            case "TextureSample":
            {
                var texture = Input(frame, p, "TextureObject");
                /* A texture of the function's own: matched with whatever the shader reads it from, under
                 * a key past the inputs so it is never handed in */
                if (texture == null && p["Texture"] is JObject && frame.Parent == null)
                    texture = new PValue([]) { Texture = FixedTextureKey + frame.Graph.Types.Keys.ToList().IndexOf(name) };
                else if (texture == null || texture.Texture < 0 || frame.Parent != null && !IsTopLevelTexture(frame, texture)) throw new UnsupportedNode("texture");
                if (((string?) p["MipValueMode"] ?? "TMVM_None").Split(':').Last() != "TMVM_None") throw new UnsupportedNode("mip mode");
                var coords = Input(frame, p, "Coordinates")?.Lanes;
                if (coords == null)
                {
                    var index = (int?) p["ConstCoordinate"] ?? 0;
                    coords = [f.Leaf(SemanticCategory, 0, 0, 0, $"uv{index}.0"), f.Leaf(SemanticCategory, 0, 0, 0, $"uv{index}.1")];
                }
                if (coords.Length < 2) throw new UnsupportedNode("coords");
                coords = coords.Take(2).ToArray();
                var rgba = Enumerable.Range(0, 4).Select(c => f.Sample("tex", -1 - texture.Texture, 0, c, coords)).ToArray();
                if (output == 0) return new PValue(rgba);
                return new PValue(output switch { 1 => [rgba[0]], 2 => [rgba[1]], 3 => [rgba[2]], 4 => [rgba[3]], _ => rgba });
            }
            case "MaterialFunctionCall":
            {
                var path = (string?) p["MaterialFunction"]?["ObjectPath"];
                var callee = path == null ? null : Graph(path);
                if (callee == null || output >= callee.Outputs.Count) throw new UnsupportedNode("call " + path);
                var inner = new Frame(callee, frame);
                var inputs = p["FunctionInputs"] as JArray ?? [];
                foreach (var input in callee.Inputs)
                {
                    var id = (string?) callee.Properties[input]["Id"];
                    var entry = inputs.OfType<JObject>().FirstOrDefault(e => id != null && (string?) e["ExpressionInputId"] == id);
                    inner.Inputs[input] = entry?["Input"] is JObject connection && ExpressionName(connection) != null
                        ? Input(frame, new JObject { ["Input"] = connection }, "Input")
                        : null;
                }
                return Evaluate(inner, callee.Outputs[output], 0);
            }
        }

        throw new UnsupportedNode(type);
    }

    private static bool IsTopLevelTexture(Frame frame, PValue texture) => texture.Texture >= 0;

    private static PValue Cast(PValue value, JObject input)
    {
        var lanes = Lanes((string?) input["InputType"] ?? "FunctionInput_Vector3");
        if (lanes == TextureInput)
            return value.Texture >= 0 ? value : throw new UnsupportedNode("texture input");
        if (lanes == StaticInput)
            return value.Static != null ? value : throw new UnsupportedNode("static input");
        if (lanes <= 0 || value.Lanes.Length == 0) throw new UnsupportedNode("input type");
        if (value.Lanes.Length == lanes) return value;
        if (value.Lanes.Length == 1) return new PValue(Enumerable.Repeat(value.Lanes[0], lanes).ToArray());
        if (value.Lanes.Length > lanes) return new PValue(value.Lanes.Take(lanes).ToArray());
        throw new UnsupportedNode("narrow input");
    }
}
