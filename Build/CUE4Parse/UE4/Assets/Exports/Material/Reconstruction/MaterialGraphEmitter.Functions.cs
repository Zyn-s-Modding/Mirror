// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Shaders.Dxbc;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public sealed partial class MaterialGraphEmitter
{
    private const string PreshaderCategory = "pre";
    private const int MinimumLaneOps = 2;
    private const int MinimumCallOps = 3;

    private sealed class FunctionCall
    {
        public required FunctionPattern Pattern;
        public required FunctionBinding Binding;
        public readonly Dictionary<int, Dictionary<int, Sx>> Outputs = new();
        public Expression? Node;
    }

    private readonly List<FunctionCall> _calls = [];
    private readonly Dictionary<int, (FunctionCall Call, int Output, int Lane)> _callRoots = new();
    private readonly List<PreshaderNode> _preshaderLeaves = [];
    private readonly Dictionary<(PreshaderNode, int), Sx> _expandMemo = new();
    private readonly Dictionary<int, Sx> _expanded = new();

    public IReadOnlyList<string> MatchedFunctions => _calls.Select(c => c.Pattern.Graph.Name).ToList();

    private Dictionary<string, int> ListedFunctions()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        FStructFallback[]? infos = null;
        if (CachedData(_material) is { } cachedData) cachedData.TryGetValue(out infos, "FunctionInfos");
        /* Before 4.25 there is no cached expression data. The material itself lists every function it
         * depends on, nested ones too, once per call: the same list the cached data has later. */
        if (infos == null && BaseMaterial(_material) is { } legacy) legacy.TryGetValue(out infos, "MaterialFunctionInfos");
        if (infos == null) return counts;
        foreach (var info in infos)
        {
            if (!info.TryGetValue(out FPackageIndex function, "Function") || function.ResolvedObject?.GetPathName() is not { } path) continue;
            path = MaterialFunctionLibrary.PackagePath(path);
            counts[path] = (counts.TryGetValue(path, out var c) ? c : 0) + 1;
        }
        return counts;
    }

    private void FindFunctionCalls(IEnumerable<Sx> roots)
    {
        if (_functions == null) return;
        var listed = ListedFunctions();
        /* The engine's functions come from its own content; the game's own, which the cook stripped,
         * only when they were reversed from their callers */
        var paths = listed.Keys.Where(p => _functions.Covers(p) || _gameFunctions?.ContainsKey(p) == true).ToList();
        if (paths.Count == 0) return;

        var nodes = new List<Sx>();
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>(roots);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (n.Kind is SxKind.Op or SxKind.Sample || n.IsLeaf(MaterialShaderBinder.MaterialCategory)) nodes.Add(n);
            foreach (var a in n.Args) stack.Push(a);
        }

        var interior = NativeInterior();
        var candidates = new List<(FunctionPattern Pattern, int Output, int Lane, Sx Root, FunctionBinding Binding, int Ops)>();
        lock (_functions.Sync)
        {
            var matcher = new MaterialFunctionMatcher(_functions.Factory, Expand, Semantic);
            foreach (var path in paths)
            {
                var patterns = _gameFunctions != null && _gameFunctions.TryGetValue(path, out var reversed)
                    ? _functions.PatternsFor(reversed)
                    : _functions.Patterns(path);
                foreach (var pattern in patterns)
                {
                    for (var o = 0; o < pattern.Outputs.Length; o++)
                    {
                        if (pattern.Outputs[o] is not { } lanes) continue;
                        for (var l = 0; l < lanes.Length; l++)
                        {
                            var p = lanes[l];
                            if (p.Kind is not (SxKind.Op or SxKind.Sample) || pattern.LaneOps[o][l] < MinimumOps(path, MinimumLaneOps)) continue;
                            foreach (var t in nodes)
                            {
                                var e = Expand(t);
                                if (p.Kind == SxKind.Op && e.Kind == SxKind.Op && e.Op != p.Op && !(p.Op == "div" && e.Op == "mul")) continue;
                                if (p.Kind == SxKind.Sample && e.Kind != SxKind.Sample) continue;
                                matcher.Reset();
                                if (!matcher.Match(p, t)) continue;
                                var binding = matcher.Binding();
                                if (binding.Textures.Values.Any(IsVirtualSample) || SplitsNative(t, binding, interior)) continue;
                                candidates.Add((pattern, o, l, t, binding, pattern.LaneOps[o][l]));
                            }
                        }
                    }
                }
            }
        }

        /* A function that works lane by lane matches each lane of its result with any of its own, so
         * every candidate as good as a root's best is kept, and the root takes the one that joins a call
         * already holding the other lanes */
        var best = candidates.GroupBy(c => c.Root.Id).Select(g =>
        {
            var top = g.Max(c => c.Ops);
            return g.Where(c => c.Ops == top).OrderBy(c => c.Pattern.Variant).ThenBy(c => c.Lane).ToList();
        });
        foreach (var tied in best.OrderByDescending(t => t[0].Ops).ThenBy(t => t[0].Root.Id))
        {
            FunctionCall? Joinable((FunctionPattern Pattern, int Output, int Lane, Sx Root, FunctionBinding Binding, int Ops) c)
                /* A lane that reads the same in two variants of one function (one with an input held at its
                 * default, one without) belongs to the same call whichever of them it was found with */
                => _calls.FirstOrDefault(k => SameLane(k.Pattern, c.Pattern, c.Output, c.Lane) && k.Binding.CompatibleWith(c.Binding)
                    && (!k.Outputs.TryGetValue(c.Output, out var used) || !used.ContainsKey(c.Lane) || used[c.Lane] == c.Root)
                    && !Feeds(k.Binding.Values.Values, [c.Root]) && !Feeds(c.Binding.Values.Values, k.Outputs.Values.SelectMany(o => o.Values))
                    && !Loops(k, k.Binding.Values.Values.Concat(c.Binding.Values.Values), k.Outputs.Values.SelectMany(o => o.Values).Append(c.Root)));
            var c = tied[0];
            var call = Joinable(c);
            foreach (var other in tied)
            {
                if (call != null) break;
                if (Joinable(other) is { } found)
                {
                    c = other;
                    call = found;
                }
            }
            if (call == null)
            {
                if (Loops(null, c.Binding.Values.Values, [c.Root])) continue;
                call = new FunctionCall { Pattern = c.Pattern, Binding = c.Binding.Clone() };
                _calls.Add(call);
            }
            else call.Binding.Merge(c.Binding);
            if (!call.Outputs.TryGetValue(c.Output, out var outputLanes)) call.Outputs[c.Output] = outputLanes = new();
            outputLanes[c.Lane] = c.Root;
        }

        int Score(FunctionCall call) => call.Outputs.Sum(o => o.Value.Keys.Sum(l => call.Pattern.LaneOps[o.Key][l]));
        var kept = new List<FunctionCall>();
        foreach (var group in _calls.GroupBy(c => c.Pattern.Graph.Path, StringComparer.OrdinalIgnoreCase))
        {
            var limit = listed.TryGetValue(group.Key, out var count) ? count : 0;
            kept.AddRange(group.Where(c => Score(c) >= MinimumOps(group.Key, MinimumCallOps)).OrderByDescending(Score).Take(limit));
        }
        _calls.RemoveAll(c => !kept.Contains(c));
        foreach (var call in _calls)
            foreach (var (output, lanes) in call.Outputs)
                foreach (var (lane, root) in lanes)
                    _callRoots[root.Id] = (call, output, lane);
    }

    /* Nor can two calls each take in what comes out of the other */
    private bool Loops(FunctionCall? call, IEnumerable<Sx> inputs, IEnumerable<Sx> outputs)
    {
        var ins = inputs.ToList();
        var outs = outputs.ToList();
        return _calls.Any(other => other != call
            && Feeds(ins, other.Outputs.Values.SelectMany(o => o.Values))
            && Feeds(other.Binding.Values.Values, outs));
    }

    /* One call can't take in what comes out of it, so a lane computed from another lane's result is
     * a call of its own */
    private static bool Feeds(IEnumerable<Sx> inputs, IEnumerable<Sx> roots)
    {
        var targets = roots.Select(r => r.Id).ToHashSet();
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>(inputs);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (targets.Contains(n.Id)) return true;
            if (!seen.Add(n.Id)) continue;
            foreach (var a in n.Args) stack.Push(a);
        }
        return false;
    }

    private static bool SameLane(FunctionPattern a, FunctionPattern b, int output, int lane) => a == b
        || a.Graph == b.Graph && a.StaticValues.SequenceEqual(b.StaticValues)
        && output < a.Outputs.Length && a.Outputs[output] is { } lanes && lane < lanes.Length && lanes[lane] == b.Outputs[output]![lane];

    /* A game function reversed from its callers is one the material is known to call, and was cut out
     * of graphs like this one, so even a single multiply of it is taken. The engine's are held to more,
     * as a small one would otherwise be found in any arithmetic that happens to look like it. */
    private int MinimumOps(string path, int engine) => _gameFunctions?.ContainsKey(path) == true ? 1 : engine;

    private bool IsVirtualSample(Sx sample)
    {
        var resource = _pins.Binder.MaterialTexture(sample.A);
        return resource == null || resource.Kind == MaterialResourceKind.VirtualPhysical || sample.Op.Contains("vt");
    }

    private string? Semantic(Sx t)
    {
        if (_nativeRoots.TryGetValue(t.Id, out var native))
            return native.Kind switch
            {
                NativeKind.PixelNormal => $"pnormal.{native.Lane}",
                NativeKind.CameraVector => $"camvec.{native.Lane}",
                _ => null
            };
        switch (t.Kind)
        {
            case SxKind.Leaf when t.Op == "in":
            {
                var label = t.Label ?? "";
                var dot = label.LastIndexOf('.');
                if (dot < 0 || !label.StartsWith("TEXCOORD") || !int.TryParse(label[8..dot], out var reg)) return null;
                var c = "xyzw".IndexOf(label[dot + 1]);
                if (reg == 11 && c is >= 0 and < 3) return $"vnormal.{c}";
                /* A 4.20 post-process pass's coordinates are the viewport UV, so Screen Position reads
                 * the same register there as Texture Coordinate 0 does */
                if (reg == 0 && c is 0 or 1 && _pins.IsLegacy && IsPostProcessDomain) return $"uv0.{c}|screen.{c}";
                if (reg < 8 && c >= 0) return $"uv{reg * 2 + c / 2}.{c % 2}";
                return null;
            }
            case SxKind.Leaf when t.Op == EngineCategory && t.Label is "WorldPosition" or "TranslatedWorldPosition":
                return $"wpos{(t.Label == "WorldPosition" ? 0 : 2) + t.B}.{t.A}";
            case SxKind.Leaf when t.Op == EngineCategory && t.Label == "ViewportUV":
                return $"screen.{t.A}";
            case SxKind.Leaf when t.Op == MaterialShaderBinder.ViewCategory:
                return t.Label switch
                {
                    "View.GameTime" => "time",
                    "View.RealTime" => "realtime",
                    "View.ViewSizeAndInvSize.x" => "viewsize.0",
                    "View.ViewSizeAndInvSize.y" => "viewsize.1",
                    _ => null
                };
        }
        return null;
    }

    private bool IsPostProcessDomain => BaseMaterial(_material)?.GetOrDefault<FName>("MaterialDomain").Text.Contains("PostProcess") == true;

    private Sx Expand(Sx t)
    {
        if (!t.IsLeaf(MaterialShaderBinder.MaterialCategory) || !_buffer.TryGetValue(t.A, out var entry)) return t;
        if (_expanded.TryGetValue(t.Id, out var done)) return done;
        var result = ExpandPreshader(entry.Node, entry.Component);
        _expanded[t.Id] = result;
        return result;
    }

    private Sx PreshaderLeaf(PreshaderNode node, int component)
    {
        var index = _preshaderLeaves.IndexOf(node);
        if (index < 0)
        {
            index = _preshaderLeaves.Count;
            _preshaderLeaves.Add(node);
        }
        return _f.Leaf(PreshaderCategory, index, component);
    }

    private Sx ExpandPreshader(PreshaderNode node, int component)
    {
        if (_expandMemo.TryGetValue((node, component), out var memo)) return memo;
        var result = ExpandPreshaderNode(node, component);
        _expandMemo[(node, component)] = result;
        return result;
    }

    private Sx ExpandPreshaderNode(PreshaderNode node, int component)
    {
        switch (node)
        {
            case PreshaderConstant constant:
                return _f.Float(constant.Values.Length == 0 ? 0 : constant.Values[Math.Min(component, constant.Values.Length - 1)]);
            case PreshaderSwizzle swizzle when component < swizzle.Indices.Length:
                return ExpandPreshader(swizzle.Source, swizzle.Indices[component]);
            case PreshaderOperation op:
            {
                Sx A(int i)
                {
                    var arg = op.Arguments[i];
                    return ExpandPreshader(arg, arg.NumComponents == 1 ? 0 : component);
                }
                switch (op.Opcode)
                {
                    case EPreshaderOpcode.Add: return _f.Op("add", A(0), A(1));
                    case EPreshaderOpcode.Sub: return _f.Op("add", A(0), _f.Op("neg", A(1)));
                    case EPreshaderOpcode.Mul: return _f.Op("mul", A(0), A(1));
                    case EPreshaderOpcode.Div: return _f.Op("div", A(0), A(1));
                    case EPreshaderOpcode.Min: return _f.Op("min", A(0), A(1));
                    case EPreshaderOpcode.Max: return _f.Op("max", A(0), A(1));
                    case EPreshaderOpcode.Neg: return _f.Op("neg", A(0));
                    case EPreshaderOpcode.Abs: return _f.Op("abs", A(0));
                    case EPreshaderOpcode.Saturate: return _f.Op("saturate", A(0));
                    case EPreshaderOpcode.Frac:
                    case EPreshaderOpcode.Fractional: return _f.Op("frc", A(0));
                    case EPreshaderOpcode.Floor: return _f.Op("round_ni", A(0));
                    case EPreshaderOpcode.Ceil: return _f.Op("round_pi", A(0));
                    case EPreshaderOpcode.Sqrt: return _f.Op("sqrt", A(0));
                    case EPreshaderOpcode.Rcp: return _f.Op("rcp", A(0));
                    case EPreshaderOpcode.Sin: return _f.Op("sin", A(0));
                    case EPreshaderOpcode.Cos: return _f.Op("cos", A(0));
                    case EPreshaderOpcode.Clamp: return _f.Op("min", _f.Op("max", A(0), A(1)), A(2));
                    case EPreshaderOpcode.AppendVector:
                    {
                        var first = op.Arguments[0].NumComponents;
                        return component < first
                            ? ExpandPreshader(op.Arguments[0], component)
                            : ExpandPreshader(op.Arguments[1], op.Arguments[1].NumComponents == 1 ? 0 : component - first);
                    }
                }
                break;
            }
        }
        return PreshaderLeaf(node, component);
    }

    private Value CallLane(FunctionCall call, int output, int lane)
    {
        var value = CallOutput(call, output);
        return value.Components == 1 ? value : Mask(value, lane);
    }

    private Value CallOutput(FunctionCall call, int output)
    {
        var index = _calls.IndexOf(call);
        return Keyed($"fncall:{index}:{output}", () =>
        {
            var node = CallNode(call);
            return Out(node, output, call.Pattern.Outputs[output]!.Length);
        });
    }

    private Expression CallNode(FunctionCall call)
    {
        if (call.Node != null) return call.Node;
        var graph = call.Pattern.Graph;
        var e = Create("MaterialFunctionCall");
        call.Node = e;
        e.Properties["MaterialFunction"] = new JObject
        {
            ["ObjectName"] = $"MaterialFunction'{graph.Name}'",
            ["ObjectPath"] = graph.Path + ".0"
        };

        var inputs = new JArray();
        for (var i = 0; i < graph.Inputs.Count; i++)
        {
            var entry = new JObject { ["ExpressionInputId"] = graph.Properties[graph.Inputs[i]]["Id"]?.DeepClone() };
            if (FunctionInputValue(call, i) is { } found)
            {
                var value = Strict(found);
                entry["Input"] = InputJson(value);
                e.Inputs.Add(value.Node);
            }
            inputs.Add(entry);
        }
        e.Properties["FunctionInputs"] = inputs;

        var outputs = new JArray();
        foreach (var output in graph.Outputs)
        {
            var properties = graph.Properties[output];
            outputs.Add(new JObject
            {
                ["ExpressionOutputId"] = properties["Id"]?.DeepClone(),
                ["Output"] = new JObject { ["OutputName"] = (string?) properties["OutputName"] ?? "Result" }
            });
        }
        e.Properties["FunctionOutputs"] = outputs;
        return e;
    }

    private Value? FunctionInputValue(FunctionCall call, int input)
    {
        var pattern = call.Pattern;
        var graph = pattern.Graph;
        var properties = graph.Properties[graph.Inputs[input]];
        var lanes = pattern.InputLanes[input];

        if (lanes == MaterialFunctionLibrary.TextureInput)
            return call.Binding.Textures.TryGetValue(input, out var sample) ? TextureObjectValue(sample) : null;

        if (lanes == MaterialFunctionLibrary.StaticInput)
        {
            var value = pattern.StaticValues[input];
            var fallback = StaticDefault(graph, properties);
            if (value == fallback) return null;
            return Keyed($"staticbool:{value}", () =>
            {
                var e = Create("StaticBool");
                e.Properties["Value"] = value;
                return Out(e);
            });
        }

        if (lanes <= 0) return null;

        var parts = new object?[lanes];
        for (var l = 0; l < lanes; l++)
        {
            if (call.Binding.Values.TryGetValue((input, l), out var sx)) parts[l] = sx;
            else if (call.Binding.Constants.TryGetValue((input, l), out var constant)) parts[l] = constant;
        }
        if (parts.All(p => p == null)) return null;

        if (parts.All(p => p is not Sx))
        {
            var values = parts.Select(p => p is float v ? v : 0f).ToArray();
            if (properties["Preview"]?["Expression"] is not JObject && (bool?) properties["bUsePreviewValueAsDefault"] == true)
            {
                var preview = properties["PreviewValue"] as JObject;
                var defaults = new[] { (float?) preview?["X"] ?? 0, (float?) preview?["Y"] ?? 0, (float?) preview?["Z"] ?? 0, (float?) preview?["W"] ?? 0 };
                if (Enumerable.Range(0, lanes).All(l => parts[l] == null || MaterialFunctionMatcher.Approx(values[l], defaults[l]))) return null;
            }
            return ConstantVector(values);
        }

        if (parts.All(p => p is not float))
        {
            if (pattern.DefaultSemantics[input] is { } semantics && Enumerable.Range(0, lanes).All(l => parts[l] is not Sx s || Semantic(s) is { } label && label.Split('|').Contains(semantics[l])))
                return null;

            var bound = Enumerable.Range(0, lanes).Where(l => parts[l] is Sx).Select(l => (Lane: l, Value: Scalar((Sx) parts[l]!))).ToList();
            var source = bound[0].Value.Source;
            if (source != null && bound.All(b => b.Value.Source == source && b.Value.Component == b.Lane) && source.Components >= lanes)
                return source.Components == lanes ? source : MaskRange(source, lanes);
        }

        if (parts.All(p => p is Sx)) return Lanes(parts.Cast<Sx>().ToArray());

        return Append(parts.Select(p => p switch
        {
            Sx s => Scalar(s),
            float v => Constant(v),
            _ => Constant(0)
        }).ToArray());
    }

    private static bool StaticDefault(MaterialFunctionGraph graph, JObject input)
    {
        var name = input["Preview"]?["Expression"]?["ObjectName"]?.ToString();
        if (name != null)
        {
            var colon = name.LastIndexOf(':');
            var node = colon < 0 ? null : name[(colon + 1)..].TrimEnd('\'');
            if (node != null && graph.Types.TryGetValue(node, out var type) && type == "StaticBool")
                return (bool?) graph.Properties[node]["Value"] ?? false;
        }
        return ((float?) input["PreviewValue"]?["X"] ?? 0) != 0;
    }

    private Value TextureObjectValue(Sx sample) => Keyed($"texobj:{sample.A}", () =>
    {
        var resource = _pins.Binder.MaterialTexture(sample.A)!;
        var parameter = resource.Parameter;
        var textureIndex = parameter?.TextureIndex ?? -1;
        var parameterName = parameter?.ParameterInfo.Name.Text ?? "None";
        var named = parameterName != "None";
        var e = Create(named ? "TextureObjectParameter" : "TextureObject");
        if (named) e.Properties["ParameterName"] = parameterName;
        if (Texture(textureIndex) is { } texture)
            e.Properties["Texture"] = new JObject { ["ObjectName"] = $"{texture.Type}'{texture.Name}'", ["ObjectPath"] = texture.Path + ".0" };
        e.Properties["SamplerType"] = "EMaterialSamplerType::SAMPLERTYPE_" + SamplerType(textureIndex, false);
        if (parameter != null && parameter.SamplerSource.ToString() != "SSM_FromTextureAsset")
            e.Properties["SamplerSource"] = "ESamplerSourceMode::" + parameter.SamplerSource;
        return Out(e, 0, 0);
    });

    private Value? FunctionLanes(Sx[] lanes)
    {
        if (_callRoots.Count == 0 || !lanes.Any(l => _callRoots.ContainsKey(l.Id))) return null;
        if (_callRoots.TryGetValue(lanes[0].Id, out var first))
        {
            var same = lanes.Select((l, i) => _callRoots.TryGetValue(l.Id, out var r) && r.Call == first.Call && r.Output == first.Output && r.Lane == i).All(b => b);
            if (same)
            {
                var output = CallOutput(first.Call, first.Output);
                return output.Components == lanes.Length ? output : MaskRange(output, lanes.Length);
            }
        }
        return Append(lanes.Select(Scalar).ToArray());
    }
}
