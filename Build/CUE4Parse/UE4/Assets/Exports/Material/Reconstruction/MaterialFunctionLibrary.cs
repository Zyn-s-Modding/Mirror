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

    private sealed record Mount(string Prefix, IFileProvider Provider, string Root);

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

    public static MaterialFunctionLibrary? ForEngine(string engineDirectory, VersionContainer versions)
    {
        var mounts = new List<Mount>();
        foreach (var (prefix, folder) in EngineMounts)
        {
            var directory = System.IO.Path.Combine([engineDirectory, ..folder]);
            if (!Directory.Exists(directory)) continue;
            var provider = new DefaultFileProvider(directory, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase);
            provider.Initialize();
            provider.Mount();
            mounts.Add(new Mount(prefix, provider, folder[^1]));
        }
        return mounts.Count == 0 ? null : new MaterialFunctionLibrary(mounts);
    }

    private Mount? MountFor(string path) => _mounts.FirstOrDefault(m => path.StartsWith(m.Prefix, StringComparison.OrdinalIgnoreCase));

    public bool Covers(string path) => MountFor(path) != null;

    public static string PackagePath(string path)
    {
        var dot = path.LastIndexOf('.');
        var slash = path.LastIndexOf('/');
        return dot > slash ? path[..dot] : path;
    }

    public MaterialFunctionGraph? Graph(string path)
    {
        path = PackagePath(path);
        lock (Sync)
        {
            if (_graphs.TryGetValue(path, out var cached)) return cached;
            MaterialFunctionGraph? graph = null;
            try { graph = Load(path); }
            catch { graph = null; }
            _graphs[path] = graph;
            return graph;
        }
    }

    private MaterialFunctionGraph? Load(string path)
    {
        if (MountFor(path) is not { } mount) return null;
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
            var list = new List<FunctionPattern>();
            if (Graph(path) is { } graph)
            {
                var lanes = graph.Inputs.Select((_, i) => Lanes(graph.InputType(i))).ToArray();
                var statics = Enumerable.Range(0, lanes.Length).Where(i => lanes[i] == StaticInput).ToArray();
                if (statics.Length <= 3)
                {
                    for (var variant = 0; variant < 1 << statics.Length; variant++)
                    {
                        var values = new bool[lanes.Length];
                        for (var s = 0; s < statics.Length; s++) values[statics[s]] = (variant >> s & 1) != 0;
                        list.Add(Build(graph, lanes, values, variant));
                    }
                }
            }
            _patterns[path] = list;
            return list;
        }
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

    private FunctionPattern Build(MaterialFunctionGraph graph, int[] lanes, bool[] statics, int variant)
    {
        var top = new Frame(graph, null);
        for (var i = 0; i < graph.Inputs.Count; i++)
        {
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
        if (((int?) input["Mask"] ?? 0) != 0 && value.Lanes.Length > 0)
        {
            var selected = new List<Sx>();
            var flags = new[] { "MaskR", "MaskG", "MaskB", "MaskA" };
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
            case "VertexNormalWS":
                return new PValue(Enumerable.Range(0, 3).Select(c => f.Leaf(SemanticCategory, 0, 0, 0, $"vnormal.{c}")).ToArray());
            case "Time":
                if ((bool?) p["bOverride_Period"] == true) throw new UnsupportedNode("time period");
                return new PValue([f.Leaf(SemanticCategory, 0, 0, 0, (bool?) p["bIgnorePause"] == true ? "realtime" : "time")]);
            case "TextureSample":
            {
                var texture = Input(frame, p, "TextureObject");
                if (texture == null || texture.Texture < 0 || frame.Parent != null && !IsTopLevelTexture(frame, texture)) throw new UnsupportedNode("texture");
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
