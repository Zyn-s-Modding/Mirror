// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Shaders.Dxbc;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public sealed partial class MaterialGraphEmitter
{
    private sealed class Value
    {
        public required string Node;
        public int Output;
        public int Components = 1;
        public Value? Source;
        public int Component = -1;
        /* Set on a value standing for the RGB of a wider output it is wired from as it is. A material pin and arithmetic with a scalar take the
         * wider value and drop the rest, as the editor does; anywhere else gets this, the mask. */
        public Func<Value>? Exact;
    }

    private static Value Strict(Value v) => v.Exact != null ? v.Exact() : v;

    private sealed class Expression
    {
        public required string Name;
        public required string Type;
        public readonly JObject Properties = new();
        public readonly List<string> Inputs = [];
    }

    private readonly MaterialPinSet _pins;
    private readonly UMaterialInterface _material;
    private readonly IFileProvider _provider;
    private readonly SxFactory _f;
    private readonly Dictionary<int, (PreshaderNode Node, int Component)> _buffer;
    private readonly string _materialName;
    private readonly string _materialPath;
    private readonly List<Expression> _expressions = [];
    private readonly Dictionary<string, Expression> _byName = new();
    private readonly Dictionary<string, int> _typeCounters = new();
    private readonly Dictionary<int, Value> _scalarMemo = new();
    private readonly Dictionary<PreshaderNode, Value> _preshaderMemo = new();
    private readonly Dictionary<string, Value> _keyedMemo = new();
    private readonly Dictionary<string, Value> _laneMemo = new();
    private readonly Dictionary<int, Sx> _cleanMemo = new();
    private readonly FPackageIndex[] _referencedTextures;
    private readonly Dictionary<int, (string Type, string Path, string Name)?> _textureInfo = new();
    private readonly Dictionary<int, string> _samplerTypes = new();
    public readonly List<string> Warnings = [];

    private readonly MaterialFunctionLibrary? _functions;
    private readonly IReadOnlyDictionary<string, MaterialFunctionGraph>? _gameFunctions;

    public MaterialGraphEmitter(MaterialPinSet pins, UMaterialInterface material, IFileProvider provider, MaterialFunctionLibrary? functions = null,
        IReadOnlyDictionary<string, MaterialFunctionGraph>? gameFunctions = null)
    {
        _functions = functions;
        _gameFunctions = gameFunctions;
        _pins = pins;
        _material = material;
        _provider = provider;
        _f = pins.Factory;
        _buffer = pins.BufferMap ?? new MaterialPreshaderDecoder(pins.ExpressionSet).BuildBufferMap();
        _materialName = material.Name;
        _materialPath = material.GetPathName().Split('.')[0];
        _referencedTextures = pins.ReferencedTextures ?? ReadReferencedTextures(material);
    }

    private static FPackageIndex[] ReadReferencedTextures(UMaterialInterface material)
    {
        if (CachedData(material) is { } cached && cached.TryGetValue(out FPackageIndex[] textures, "ReferencedTextures"))
            return textures;
        return [];
    }

    /* An instance with a static permutation of its own is cooked with the cached data that permutation
     * was compiled from: its own texture list, functions and parameters. Anything else reads its base
     * material's. */
    private static FStructFallback? CachedData(UMaterialInterface material)
        => material.CachedExpressionData ?? BaseMaterial(material)?.CachedExpressionData;

    public static UMaterial? BaseMaterial(UMaterialInterface? material)
    {
        for (var depth = 0; material != null && depth < 32; depth++)
        {
            if (material is UMaterial m) return m;
            material = (material as UMaterialInstance)?.Parent?.Load<UMaterialInterface>();
        }
        return null;
    }

    public JObject Build()
    {
        var properties = new JObject();
        var roots = new List<string>();
        var isDecal = BaseMaterial(_material) is { } domainMaterial && domainMaterial.GetOrDefault<FName>("MaterialDomain").Text.Contains("Decal");

        void Pin(string pin, string name, int lanes)
        {
            if (!_pins.Pins.TryGetValue(pin, out var values) || values.Length == 0) return;
            if (!IsPinActive(name)) return;
            var cleaned = values.Take(lanes).Select(Clean).ToArray();
            if (name == "Normal" && Normalized(cleaned) is { } inner) cleaned = inner;
            /* A decal writes only what is wired, so a constant there is never the same as nothing */
            if (IsDefaultPin(name, cleaned) && !(isDecal && name is "BaseColor" or "Roughness")) return;
            var value = cleaned.Length == 1 ? Scalar(cleaned[0]) : Lanes(cleaned);
            properties[name] = InputJson(value);
            roots.Add(value.Node);
        }

        var pinLanes = new (string Pin, int Lanes)[] { ("BaseColor", 3), ("Metallic", 1), ("Specular", 1), ("Roughness", 1), ("EmissiveColor", 3), ("Opacity", 1), ("Normal", 3), ("AmbientOcclusion", 1), ("WorldPositionOffset", 3), ("SubsurfaceColor", 3), ("ClearCoat", 1), ("ClearCoatRoughness", 1), ("DualBlendTransmittance", 3), ("Refraction", 1) };
        var matchRoots = pinLanes.Where(p => _pins.Pins.ContainsKey(p.Pin)).SelectMany(p => _pins.Pins[p.Pin].Take(p.Lanes).Select(Clean)).ToList();
        if (_pins.OpacityMaskCondition is { } condition && OpacityMaskFrom(Clean(condition)) is { } maskRoot) matchRoots.Add(maskRoot);
        FindNoise(matchRoots);
        FindNativeExpressions(matchRoots);
        FindFunctionCalls(matchRoots);

        Pin("BaseColor", "BaseColor", 3);
        Pin("Metallic", "Metallic", 1);
        Pin("Specular", "Specular", 1);
        Pin("Roughness", "Roughness", 1);
        Pin("EmissiveColor", "EmissiveColor", 3);
        Pin("Opacity", "Opacity", 1);
        Pin("Normal", "Normal", 3);
        Pin("AmbientOcclusion", "AmbientOcclusion", 1);
        Pin("WorldPositionOffset", "WorldPositionOffset", 3);
        Pin("SubsurfaceColor", "SubsurfaceColor", 3);
        Pin("ClearCoat", "ClearCoat", 1);
        Pin("ClearCoatRoughness", "ClearCoatRoughness", 1);
        Pin("Refraction", "Refraction", 1);

        if (_pins.OpacityMaskCondition is { } discard && OpacityMaskFrom(Clean(discard)) is { } mask)
        {
            var value = Scalar(mask);
            properties["OpacityMask"] = InputJson(value);
            roots.Add(value.Node);
        }

        if (BaseMaterial(_material) is { } attributeMaterial && attributeMaterial.GetOrDefault("bUseMaterialAttributes", false))
        {
            var set = Create("SetMaterialAttributes");
            var inputs = new JArray { new JObject() };
            var names = new JArray();
            foreach (var pin in properties.Properties().ToList())
            {
                var input = (JObject) pin.Value.DeepClone();
                input["InputName"] = pin.Name;
                inputs.Add(input);
                names.Add(pin.Name);
                var node = (string) pin.Value["Expression"]!["ObjectName"]!;
                set.Inputs.Add(node[(node.IndexOf(':') + 1)..].TrimEnd('\''));
                properties.Remove(pin.Name);
            }
            set.Properties["Inputs"] = inputs;
            set.Properties["AttributeSetNames"] = names;
            roots.Clear();
            roots.Add(set.Name);
            properties["MaterialAttributes"] = InputJson(Out(set));
        }

        var inherited = _pins.Warnings.ToList();
        if (_pins.Pins.TryGetValue("DualBlendTransmittance", out var transmittance) && transmittance.Length >= 3)
        {
            var lanes = transmittance.Take(3).Select(Clean).ToArray();
            if (!lanes.All(l => l.IsFloat(1)))
            {
                var output = Create("ThinTranslucentMaterialOutput");
                Connect(output, "TransmittanceColor", Lanes(lanes));
                roots.Add(output.Name);
                var opacity = _pins.Pins.TryGetValue("Opacity", out var o) && o.Length > 0 ? Clean(o[0]) : null;
                if (opacity == null || opacity.IsFloat(0))
                    inherited.RemoveAll(w => w.StartsWith("thin translucent: Opacity and TransmittanceColor"));
                else
                    Warnings.Add("thin translucent: TransmittanceColor includes the (1 - Opacity) factor folded by the compiler");
                inherited.RemoveAll(w => w.StartsWith("thin translucent: Opacity and TransmittanceColor"));
            }
        }

        SplitSharedSamples(properties);
        RestoreUtilityFunctions(properties, roots);
        Prune(roots, properties);
        AddUnreferencedParameters();
        AddCookedParameters();
        Layout(roots);
        PlaceUnreferencedParameters();
        CarryCookedParameters();

        properties["ExpressionCollection"] = new JObject
        {
            ["Expressions"] = new JArray(_expressions.Select(e => Reference(e)))
        };

        var exports = new JArray
        {
            new JObject
            {
                ["Type"] = "MaterialEditorOnlyData",
                ["Name"] = _materialName + "EditorOnlyData",
                ["Outer"] = _materialName,
                ["Properties"] = properties
            }
        };

        foreach (var e in _expressions)
        {
            exports.Add(new JObject
            {
                ["Type"] = e.Type,
                ["Name"] = e.Name,
                ["Outer"] = _materialName,
                ["Class"] = $"UScriptClass'{e.Type}'",
                ["Properties"] = e.Properties
            });
        }

        return new JObject
        {
            ["exports"] = exports,
            ["warnings"] = new JArray(inherited.Concat(Warnings).Distinct())
        };
    }

    /* Whether the editor reads a pin at all for this material, after UMaterial::IsPropertyActive. An
     * unlit shader still fills the GBuffer slots of the lit inputs with constants of its own, and wiring
     * those up leaves nodes hanging off pins the editor greys out. */
    private bool IsPinActive(string name)
    {
        if (BaseMaterial(_material) is not { } material) return true;
        var domain = material.GetOrDefault<FName>("MaterialDomain").Text;
        if (domain.Contains("Decal") || domain.Contains("UI")) return true;
        if (domain.Contains("PostProcess") || domain.Contains("LightFunction"))
            return name is "EmissiveColor" || (domain.Contains("PostProcess") && name is "Opacity");
        var shading = material.GetOrDefault<FName>("ShadingModel").Text;
        var blend = material.GetOrDefault<FName>("BlendMode").Text;
        var translucent = blend.Contains("Translucent") || blend.Contains("Additive") || blend.Contains("Modulate") || blend.Contains("AlphaComposite") || blend.Contains("AlphaHoldout");
        var unlit = shading.Contains("Unlit");
        var subsurface = shading.Contains("Subsurface") || shading.Contains("PreintegratedSkin") || shading.Contains("TwoSidedFoliage") || shading.Contains("Cloth") || shading.Contains("Eye");
        return name switch
        {
            "EmissiveColor" or "WorldPositionOffset" => true,
            "Opacity" => translucent || (!unlit && subsurface) || shading.Contains("SingleLayerWater") || shading.Contains("ThinTranslucent"),
            "Refraction" => translucent,
            "BaseColor" or "Metallic" or "Specular" or "Roughness" or "Normal" or "AmbientOcclusion" => !unlit,
            "SubsurfaceColor" => !unlit && subsurface,
            "ClearCoat" or "ClearCoatRoughness" => !unlit && (shading.Contains("ClearCoat") || shading.Contains("Hair") || shading.Contains("Cloth") || shading.Contains("Eye")),
            _ => true
        };
    }

    private static bool IsDefaultPin(string name, Sx[] lanes)
    {
        if (!lanes.All(l => l.IsConst)) return false;
        var v = lanes.Select(l => l.Float).ToArray();
        return name switch
        {
            "BaseColor" => v.All(x => x == 0f),
            "SubsurfaceColor" => v.All(x => x == 1f),
            "Metallic" or "ClearCoat" or "ClearCoatRoughness" => v[0] == 0f,
            "Specular" or "Roughness" => MathF.Abs(v[0] - 0.5f) < 1e-6f,
            "Opacity" or "AmbientOcclusion" or "Refraction" => v[0] == 1f,
            "EmissiveColor" or "WorldPositionOffset" or "DualBlendTransmittance" => v.All(x => x == 0f),
            "Normal" => v.Length == 3 && v[0] == 0f && v[1] == 0f && v[2] == 1f,
            _ => false
        };
    }

    private Sx? OpacityMaskFrom(Sx discard)
    {
        if (!discard.Is("lt") || discard.Args.Length != 2) return null;
        var a = discard.Args[0];
        var b = discard.Args[1];
        if (b.IsConst && b.Float == 0f)
        {
            if (a.Is("add") && a.Args.FirstOrDefault(x => x.IsConst) is { } clip)
            {
                _clipValue = -clip.Float;
                return a.Args.First(x => x != clip);
            }
            return a;
        }
        if (b.IsConst)
        {
            _clipValue = b.Float;
            return a;
        }
        return null;
    }

    private float? _clipValue;
    public float? OpacityMaskClipValue => _clipValue;

    internal const string EngineCategory = "eng";
    private readonly Dictionary<int, Sx> _positionMemo = new();

    private Sx Clean(Sx x)
    {
        var first = _f.Rewrite(x, n =>
        {
            if (n.IsLeaf(MaterialShaderBinder.MaterialCategory) && _buffer.TryGetValue(n.A, out var e) && IsSelectionColor(e.Node))
                return _f.Float(0);
            if (n.IsLeaf(MaterialShaderBinder.ViewCategory) && n.Label is { } view)
            {
                if (view.StartsWith("View.ViewTilePosition.")) return _f.Float(0);
                if (view.StartsWith("View.RelativePreViewTranslationTO.")) return _f.Leaf(EngineCategory, "xyz".IndexOf(view[^1]), 0, 0, "PreViewTranslation");
                if (view.StartsWith("View.RelativeWorldCameraOriginTO.")) return _f.Leaf(EngineCategory, "xyz".IndexOf(view[^1]), 0, 0, "CameraPosition");
                /* The same two by the names UE 4.20 gives them, before large world coordinates */
                if (view.StartsWith("View.PreViewTranslation.")) return _f.Leaf(EngineCategory, "xyz".IndexOf(view[^1]), 0, 0, "PreViewTranslation");
                if (view.StartsWith("View.WorldCameraOrigin.")) return _f.Leaf(EngineCategory, "xyz".IndexOf(view[^1]), 0, 0, "CameraPosition");
            }
            if (n.IsLeaf("in") && n.Label is { Length: 11 } input && input.StartsWith("TEXCOORD9.") && "xyz".IndexOf(input[^1]) is var c and >= 0)
                return _f.Leaf(EngineCategory, c, 1, 0, "TranslatedWorldPosition");
            if (n.Is("div") && TranslatedWorldComponent(n) is { } component)
                return _f.Leaf(EngineCategory, component, 0, 0, "TranslatedWorldPosition");
            return null;
        }, _cleanMemo);
        return Hoist(_f.Rewrite(first, n =>
        {
            if (!n.Is("add") || n.Args.Length != 2) return null;
            for (var i = 0; i < 2; i++)
            {
                var t = n.Args[i];
                var o = n.Args[1 - i];
                if (t.IsLeaf(EngineCategory) && t.Label == "TranslatedWorldPosition" && o.Is("neg") && o.Args[0].IsLeaf(EngineCategory) && o.Args[0].Label == "PreViewTranslation" && o.Args[0].A == t.A)
                    return _f.Leaf(EngineCategory, t.A, t.B, 0, "WorldPosition");
            }
            return null;
        }, _positionMemo));
    }

    private readonly Dictionary<int, Sx> _hoistMemo = new();
    private readonly Dictionary<int, HashSet<int>> _leafMemo = new();

    /* The compiler moves a multiply by something the condition does not depend on into a branch whose
     * other arm is 0: k * (c ? x : 0) becomes c ? k * x : 0, and lerp(a, 1, If(...)) leaves the If
     * nowhere as a value of its own. Taking k back out puts the If, and a function call ending in one,
     * back where a graph had it. */
    private Sx Hoist(Sx x) => _f.Rewrite(x, n => n.Is("select") && n.Args.Length == 3 ? HoistSelect(n) : null, _hoistMemo);

    private Sx? HoistSelect(Sx n)
    {
        var condition = n.Args[0];
        var whenTrue = Hoist(n.Args[1]);
        var whenFalse = Hoist(n.Args[2]);
        for (var arm = 0; arm < 2; arm++)
        {
            var product = arm == 0 ? whenTrue : whenFalse;
            var other = arm == 0 ? whenFalse : whenTrue;
            if (!other.IsConst || other.Float != 0 || !product.Is("mul") || product.Args.Length != 2) continue;
            var conditionLeaves = Leaves(condition);
            for (var i = 0; i < 2; i++)
            {
                var factor = product.Args[i];
                var rest = product.Args[1 - i];
                var leaves = Leaves(factor);
                if (leaves.Count == 0 || leaves.Overlaps(conditionLeaves) || !Leaves(rest).Overlaps(conditionLeaves)) continue;
                var inner = arm == 0 ? _f.Select(condition, rest, other) : _f.Select(condition, other, rest);
                return _f.Op("mul", factor, inner);
            }
        }
        return whenTrue == n.Args[1] && whenFalse == n.Args[2] ? null : _f.Select(condition, whenTrue, whenFalse);
    }

    private HashSet<int> Leaves(Sx x)
    {
        if (_leafMemo.TryGetValue(x.Id, out var done)) return done;
        var set = new HashSet<int>();
        if (x.Kind is SxKind.Leaf or SxKind.Sample) set.Add(x.Id);
        foreach (var a in x.Args) set.UnionWith(Leaves(a));
        _leafMemo[x.Id] = set;
        return set;
    }

    private static int? TranslatedWorldComponent(Sx div)
    {
        int? Column(Sx root)
        {
            int? column = null;
            var translation = false;
            var stack = new Stack<Sx>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                switch (n.Kind)
                {
                    case SxKind.Op:
                        if (n.Op is not ("add" or "mul" or "dot")) return null;
                        foreach (var a in n.Args) stack.Push(a);
                        break;
                    case SxKind.Leaf when n.Op == "in" && n.Label?.StartsWith("SV_Position.") == true:
                        break;
                    case SxKind.Leaf when n.Op == MaterialShaderBinder.ViewCategory && n.Label is { } l && l.StartsWith("View.SVPositionToTranslatedWorld[") && l.Length == 38:
                        var col = l[36] - '0';
                        if (column != null && column != col) return null;
                        column = col;
                        translation |= l[33] == '3';
                        break;
                    default:
                        return null;
                }
            }
            return translation ? column : null;
        }

        var numerator = Column(div.Args[0]);
        var denominator = Column(div.Args[1]);
        return numerator is >= 0 and < 3 && denominator == 3 ? numerator : null;
    }

    private static bool IsSelectionColor(PreshaderNode node)
    {
        while (node is PreshaderSwizzle swizzle) node = swizzle.Source;
        return node is PreshaderParameter { Name: "SelectionColor" };
    }

    private Expression Create(string type)
    {
        var count = _typeCounters.TryGetValue(type, out var c) ? c : 0;
        _typeCounters[type] = count + 1;
        var e = new Expression { Name = $"{type}_{count}", Type = "MaterialExpression" + type };
        _expressions.Add(e);
        _byName[e.Name] = e;
        return e;
    }

    private JObject Reference(Expression e) => new()
    {
        ["ObjectName"] = $"{e.Type}'{_materialName}:{e.Name}'",
        ["ObjectPath"] = $"{_materialPath}.{_expressions.IndexOf(e) + 1}"
    };

    private JObject InputJson(Value v)
    {
        var e = _byName[v.Node];
        var json = new JObject
        {
            ["Expression"] = Reference(e),
            ["OutputIndex"] = v.Output
        };

        /* The channels an output stands for, said on the input the way the editor says it when a pin
         * is wired. A texture sample, colour or vector parameter compiles to its whole RGBA whichever
         * output is asked for, and only the input's mask narrows it: left off, the R of a sample is the
         * whole sample and its RGB is four wide, which then meets anything three wide as an error */
        if (OutputMask(e.Type["MaterialExpression".Length..], v.Output) is { } mask)
        {
            json["Mask"] = 1;
            json["MaskR"] = mask[0] ? 1 : 0;
            json["MaskG"] = mask[1] ? 1 : 0;
            json["MaskB"] = mask[2] ? 1 : 0;
            json["MaskA"] = mask[3] ? 1 : 0;
        }
        return json;
    }

    internal static bool[]? OutputMask(string type, int output)
    {
        bool[]? Channel(int i) => i is >= 0 and < 4 ? [i == 0, i == 1, i == 2, i == 3] : null;

        if (type.Contains("TextureSample") || type == "ParticleSubUV")
            return output switch { 0 => [true, true, true, false], 5 => [true, true, true, true], _ => Channel(output - 1) };

        /* Output 0 of these is taken here as everything they hold, RGBA in 4.20 where it is the one output */
        if (type is "VertexColor" or "ParticleColor")
            return output is >= 1 and <= 4 ? Channel(output - 1) : null;

        if (type is "VectorParameter" or "DoubleVectorParameter")
            return output switch
            {
                0 => [true, true, true, false],
                5 => [true, true, true, true],
                _ => Channel(output - 1)
            };

        if (type == "DynamicParameter")
            return Channel(output);

        return null;
    }

    private static readonly Dictionary<(string Type, string Pin), string> InlineConstants = new()
    {
        [("Add", "A")] = "ConstA", [("Add", "B")] = "ConstB",
        [("Subtract", "A")] = "ConstA", [("Subtract", "B")] = "ConstB",
        [("Multiply", "A")] = "ConstA", [("Multiply", "B")] = "ConstB",
        [("Divide", "A")] = "ConstA", [("Divide", "B")] = "ConstB",
        [("Min", "A")] = "ConstA", [("Min", "B")] = "ConstB",
        [("Max", "A")] = "ConstA", [("Max", "B")] = "ConstB",
        [("LinearInterpolate", "A")] = "ConstA", [("LinearInterpolate", "B")] = "ConstB", [("LinearInterpolate", "Alpha")] = "ConstAlpha",
        [("Clamp", "Min")] = "MinDefault", [("Clamp", "Max")] = "MaxDefault",
        [("Power", "Exponent")] = "ConstExponent",
        [("If", "B")] = "ConstB"
    };

    private static readonly Dictionary<string, float> InlineDefaults = new()
    {
        ["Add.ConstA"] = 0, ["Add.ConstB"] = 0,
        ["Subtract.ConstA"] = 0, ["Subtract.ConstB"] = 0,
        ["Multiply.ConstA"] = 0, ["Multiply.ConstB"] = 1,
        ["Divide.ConstA"] = 1, ["Divide.ConstB"] = 2,
        ["Min.ConstA"] = 0, ["Min.ConstB"] = 1,
        ["Max.ConstA"] = 0, ["Max.ConstB"] = 1,
        ["LinearInterpolate.ConstA"] = 0, ["LinearInterpolate.ConstB"] = 1, ["LinearInterpolate.ConstAlpha"] = 0,
        ["Clamp.MinDefault"] = 0, ["Clamp.MaxDefault"] = 1,
        ["Power.ConstExponent"] = 2,
        ["If.ConstB"] = 0
    };

    private void Connect(Expression e, string property, Value v)
    {
        v = Strict(v);
        if (v.Output == 0 && _byName[v.Node] is { Type: "MaterialExpressionConstant" } constant
            && InlineConstants.TryGetValue((e.Type["MaterialExpression".Length..], property), out var inline))
        {
            var val = (float)(double)constant.Properties["R"]!;
            var key = e.Type["MaterialExpression".Length..] + "." + inline;
            if (InlineDefaults.TryGetValue(key, out var def) && MathF.Abs(val - def) < 1e-6f) return;
            e.Properties[inline] = constant.Properties["R"]!.DeepClone();
            return;
        }
        e.Properties[property] = InputJson(v);
        e.Inputs.Add(v.Node);
    }

    private Value Out(Expression e, int output = 0, int components = 1)
    {
        _widths[(e.Name, output)] = components;
        return new Value { Node = e.Name, Output = output, Components = components };
    }

    private Value Keyed(string key, Func<Value> make)
    {
        if (_keyedMemo.TryGetValue(key, out var v)) return v;
        v = make();
        _keyedMemo[key] = v;
        return v;
    }

    private static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

    private Value Constant(float v) => Keyed("c:" + F(v), () =>
    {
        var e = Create("Constant");
        e.Properties["R"] = v;
        return Out(e);
    });

    private Value ConstantVector(float[] v)
    {
        if (v.Length == 1) return Constant(v[0]);
        return Keyed("cv:" + string.Join(",", v.Select(F)), () =>
        {
            var e = Create(v.Length switch { 2 => "Constant2Vector", 3 => "Constant3Vector", _ => "Constant4Vector" });
            if (v.Length == 2)
            {
                e.Properties["R"] = v[0];
                e.Properties["G"] = v[1];
            }
            else
            {
                e.Properties["Constant"] = new JObject { ["R"] = v[0], ["G"] = v[1], ["B"] = v[2], ["A"] = v.Length > 3 ? v[3] : 0f };
            }
            return Out(e, 0, v.Length);
        });
    }

    private Value Mask(Value v, int component)
    {
        if (v.Components == 1) return v;
        if (v.Components == 4 && v.Exact == null && v.Output == 5 && component is >= 0 and < 4
            && _byName.TryGetValue(v.Node, out var vector) && vector.Type == "MaterialExpressionVectorParameter")
            return new Value { Node = v.Node, Output = 1 + component, Components = 1, Source = v, Component = component };
        return Keyed($"m:{v.Node}:{v.Output}:{component}", () =>
        {
            var e = Create("ComponentMask");
            Connect(e, "Input", v);
            e.Properties["R"] = component == 0;
            e.Properties["G"] = component == 1;
            e.Properties["B"] = component == 2;
            e.Properties["A"] = component == 3;
            var result = Out(e);
            result.Source = v;
            result.Component = component;
            return result;
        });
    }

    private Value MaskRange(Value v, int count)
    {
        if (v.Components == count) return Strict(v);
        if (count == 1) return Mask(v, 0);
        if (count > v.Components && v.Output == 0 && v.Exact == null && Rgba(v) is { } rgba) return MaskRange(rgba, count);

        /* A vector parameter's RGB is an output of its own (RGBA is 5) */
        if (count == 3 && v.Components == 4 && v.Exact == null && v.Output == 5 && _byName.TryGetValue(v.Node, out var source) && source.Type == "MaterialExpressionVectorParameter")
            return new Value { Node = v.Node, Output = 0, Components = 3 };

        return MaskNode(v, count);
    }

    /* The RGB output of a sample or colour is three wide; the whole of it is its RGBA output where it
     * has one, and its RGB with its A put back where it has not */
    private Value? Rgba(Value v)
    {
        if (!_byName.TryGetValue(v.Node, out var e)) return null;
        var type = e.Type["MaterialExpression".Length..];
        if (type.Contains("TextureSample") || type is "ParticleSubUV" or "VectorParameter" or "DoubleVectorParameter")
            return new Value { Node = v.Node, Output = 5, Components = 4 };
        if (type is "VertexColor" or "ParticleColor")
            return Keyed($"rgba:{v.Node}", () => Append(new Value { Node = v.Node, Output = 0, Components = 3 }, new Value { Node = v.Node, Output = 4, Components = 1 }));
        return null;
    }

    private Value MaskNode(Value v, int count)
    {
        return Keyed($"mr:{v.Node}:{v.Output}:{count}", () =>
        {
            var e = Create("ComponentMask");
            Connect(e, "Input", v);
            e.Properties["R"] = true;
            e.Properties["G"] = count > 1;
            e.Properties["B"] = count > 2;
            e.Properties["A"] = count > 3;
            return Out(e, 0, count);
        });
    }

    private Value Append(params Value[] parts)
    {
        var acc = parts[0];
        for (var i = 1; i < parts.Length; i++)
        {
            var a = acc;
            var b = parts[i];
            acc = Keyed($"ap:{a.Node}:{a.Output}:{b.Node}:{b.Output}", () =>
            {
                var e = Create("AppendVector");
                Connect(e, "A", a);
                Connect(e, "B", b);
                return Out(e, 0, a.Components + b.Components);
            });
        }
        return acc;
    }

    private Value Binary(string type, Value a, Value b, string pa = "A", string pb = "B")
    {
        /* 1 - x is what a One Minus node compiles to, and the node a hand-made graph has for it */
        if (type == "Subtract" && a.Exact == null && a.Output == 0 && _byName[a.Node] is { Type: "MaterialExpressionConstant" } one
            && (float?) one.Properties["R"] == 1f)
            return Unary("OneMinus", b);

        /* A wider output only goes in as it is against a scalar, which leaves the width alone */
        if (a.Exact != null && b.Components != 1) a = Strict(a);
        if (b.Exact != null && a.Components != 1) b = Strict(b);

        /* Two vectors of different widths were truncated to the narrower by the shader compiler, where a
         * node refuses them */
        if (a.Components > 1 && b.Components > 1 && a.Components != b.Components)
        {
            if (a.Components > b.Components) a = MaskRange(a, b.Components);
            else b = MaskRange(b, a.Components);
        }
        var loose = a.Exact != null || b.Exact != null;

        return Keyed($"{type}:{a.Node}:{a.Output}:{b.Node}:{b.Output}{(loose ? ":loose" : "")}", () =>
        {
            var e = Create(type);
            if (!loose)
            {
                Connect(e, pa, a);
                Connect(e, pb, b);
                /* A dot product is a scalar and a cross product three wide, whatever goes in */
                return Out(e, 0, type switch { "DotProduct" => 1, "CrossProduct" => 3, _ => Math.Max(a.Components, b.Components) });
            }

            foreach (var (property, operand) in new[] { (pa, a), (pb, b) })
            {
                e.Properties[property] = InputJson(operand);
                e.Inputs.Add(operand.Node);
            }
            var whole = Out(e, 0, 4);
            return new Value { Node = e.Name, Output = 0, Components = 3, Exact = () => MaskRange(whole, 3) };
        });
    }

    private Value Unary(string type, Value a, string property = "Input", Action<JObject>? configure = null) => Keyed($"{type}:{a.Node}:{a.Output}", () =>
    {
        var e = Create(type);
        Connect(e, property, a);
        configure?.Invoke(e.Properties);
        return Out(e, 0, a.Components);
    });

    private Value Custom(string code, string description, int outputs, params Value[] inputs)
    {
        var key = $"cu:{code}:{string.Join(",", inputs.Select(i => i.Node + ":" + i.Output))}";
        return Keyed(key, () =>
        {
            var e = Create("Custom");
            e.Properties["Code"] = code;
            e.Properties["Description"] = description;
            e.Properties["OutputType"] = outputs switch
            {
                1 => "ECustomMaterialOutputType::CMOT_Float1",
                2 => "ECustomMaterialOutputType::CMOT_Float2",
                3 => "ECustomMaterialOutputType::CMOT_Float3",
                _ => "ECustomMaterialOutputType::CMOT_Float4"
            };
            var array = new JArray();
            for (var i = 0; i < inputs.Length; i++)
            {
                inputs[i] = Strict(inputs[i]);
                array.Add(new JObject { ["InputName"] = ((char) ('A' + i)).ToString(), ["Input"] = InputJson(inputs[i]) });
                e.Inputs.Add(inputs[i].Node);
            }
            e.Properties["Inputs"] = array;
            return Out(e, 0, outputs);
        });
    }

    private Value Scalar(Sx x)
    {
        if (_scalarMemo.TryGetValue(x.Id, out var v)) return v;
        v = _nativeRoots.TryGetValue(x.Id, out var native) ? EmitNative(native)
            : _noiseRoots.TryGetValue(x.Id, out var noise) ? EmitNoise(noise)
            : _callRoots.TryGetValue(x.Id, out var call) ? CallLane(call.Call, call.Output, call.Lane)
            : EmitScalar(x);
        _scalarMemo[x.Id] = v;
        return v;
    }

    private Value EmitScalar(Sx x)
    {
        switch (x.Kind)
        {
            case SxKind.Const:
                return Constant(x.Float);
            case SxKind.Leaf:
                return Leaf(x);
            case SxKind.Sample:
                return Sample(x);
            case SxKind.Unknown:
                Warnings.Add($"unknown value ({x.Op}) emitted as 0");
                return Constant(0);
        }

        if (NormalMapComponent(x) is { } normal) return normal;

        var a = x.Args;
        Value S(int i) => Scalar(a[i]);
        switch (x.Op)
        {
            case "add":
                if (LerpOf(x) is { } lerp) return LerpNode(Scalar(lerp.A), Scalar(lerp.B), Scalar(lerp.T));
                if (a[0].IsFloat(1) && a[1].Is("neg")) return Unary("OneMinus", Scalar(a[1].Args[0]));
                if (a[1].IsFloat(1) && a[0].Is("neg")) return Unary("OneMinus", Scalar(a[0].Args[0]));
                if (a[1].Is("neg")) return Binary("Subtract", S(0), Scalar(a[1].Args[0]));
                if (a[0].Is("neg")) return Binary("Subtract", S(1), Scalar(a[0].Args[0]));
                return Binary("Add", S(0), S(1));
            case "mul": return Binary("Multiply", S(0), S(1));
            case "div": return Binary("Divide", S(0), S(1));
            case "neg": return Binary("Multiply", S(0), Constant(-1));
            case "min": return Binary("Min", S(0), S(1));
            case "max": return Binary("Max", S(0), S(1));
            case "saturate": return Unary("Saturate", S(0));
            case "abs": return Unary("Abs", S(0));
            case "frc": return Unary("Frac", S(0));
            case "round_ni": return Unary("Floor", S(0));
            case "round_pi": return Unary("Ceil", S(0));
            case "round_ne": return Unary("Round", S(0));
            case "round_z": return Unary("Truncate", S(0));
            case "sqrt": return Unary("SquareRoot", S(0));
            case "rsq": return Binary("Divide", Constant(1), Unary("SquareRoot", S(0)));
            case "rcp": return Binary("Divide", Constant(1), S(0));
            case "exp": return Exp2(S(0));
            case "log": return Unary("Logarithm2", S(0), "X");
            case "deriv_x" or "deriv_rtx" or "deriv_rtx_coarse" or "deriv_rtx_fine": return Unary("DDX", S(0), "Value");
            case "deriv_y" or "deriv_rty" or "deriv_rty_coarse" or "deriv_rty_fine": return Unary("DDY", S(0), "Value");
            case "sin": return Unary("Sine", S(0), "Input", p => p["Period"] = 6.2831853f);
            case "cos": return Unary("Cosine", S(0), "Input", p => p["Period"] = 6.2831853f);
            case "dot": return Dot(a);
            case "select": return Select(a[0], a[1], a[2]);
            case "loop":
                Warnings.Add("data-dependent loop emitted as a placeholder Custom node");
                return Custom("return 0;", $"loop {a[0].Int} slot {a[1].Int}", 1);
            case "itof":
                return Custom("return (float) asint(A);", "itof", 1, S(0));
            case "utof":
                return Custom("return (float) asuint(A);", "utof", 1, S(0));
            case "ftoi":
                return Custom("return asfloat((int) A);", "ftoi", 1, S(0));
            case "ftou":
                return Custom("return asfloat((uint) A);", "ftou", 1, S(0));
        }

        if (IntegerCode(x.Op, a.Length) is { } code)
            return Custom(code, x.Op, 1, a.Select(Scalar).ToArray());
        if (Comparison(x.Op) != null)
            return Select(x, _f.Int(-1), _f.Int(0));

        Warnings.Add($"unmapped op {x.Op} emitted as 0");
        return Constant(0);
    }

    private static string? IntegerCode(string op, int arity) => op switch
    {
        "and" => "return asfloat(asuint(A) & asuint(B));",
        "or" => "return asfloat(asuint(A) | asuint(B));",
        "xor" => "return asfloat(asuint(A) ^ asuint(B));",
        "not" => "return asfloat(~asuint(A));",
        "iadd" => "return asfloat(asint(A) + asint(B));",
        "imul" => "return asfloat(asint(A) * asint(B));",
        "ineg" => "return asfloat(-asint(A));",
        "ishl" => "return asfloat(asint(A) << (asuint(B) & 31));",
        "ishr" => "return asfloat(asint(A) >> (asuint(B) & 31));",
        "ushr" => "return asfloat(asuint(A) >> (asuint(B) & 31));",
        "imin" => "return asfloat(min(asint(A), asint(B)));",
        "imax" => "return asfloat(max(asint(A), asint(B)));",
        "umin" => "return asfloat(min(asuint(A), asuint(B)));",
        "umax" => "return asfloat(max(asuint(A), asuint(B)));",
        "udiv" => "return asfloat(asuint(A) / max(asuint(B), 1u));",
        "f32tof16" => "return asfloat(f32tof16(A));",
        "f16tof32" => "return f16tof32(asuint(A));",
        "bfrev" => "return asfloat(reversebits(asuint(A)));",
        "countbits" => "return asfloat(countbits(asuint(A)));",
        _ => null
    };

    private static string? Comparison(string op) => op switch
    {
        "lt" or "ge" or "eq" or "ne" => "float",
        "ilt" or "ige" or "ieq" or "ine" => "int",
        "ult" or "uge" => "uint",
        _ => null
    };

    private Value Dot(Sx[] a)
    {
        var half = a.Length / 2;
        if (half == 1) return Binary("Multiply", Scalar(a[0]), Scalar(a[1]));
        var left = Lanes(a.Take(half).ToArray());
        var right = Lanes(a.Skip(half).ToArray());
        if (left.Components == 1 && right.Components == 1)
        {
            var acc = Binary("Multiply", Scalar(a[0]), Scalar(a[half]));
            for (var i = 1; i < half; i++) acc = Binary("Add", acc, Binary("Multiply", Scalar(a[i]), Scalar(a[half + i])));
            return acc;
        }
        return Binary("DotProduct", Widen(left, half), Widen(right, half));
    }

    private Value Widen(Value v, int count) => v.Components == count ? v : v.Components == 1 ? Append(Enumerable.Repeat(v, count).ToArray()) : MaskRange(v, count);

    private Value Select(Sx cond, Sx whenTrue, Sx whenFalse) => SelectValue(cond, () => Scalar(whenTrue), () => Scalar(whenFalse), 1);

    private Value SelectValue(Sx cond, Func<Value> whenTrue, Func<Value> whenFalse, int components)
    {
        if (cond.Is("not")) return SelectValue(cond.Args[0], whenFalse, whenTrue, components);
        if (cond.Is("and"))
            return SelectValue(cond.Args[0], () => SelectValue(cond.Args[1], whenTrue, whenFalse, components), whenFalse, components);
        if (cond.Is("or"))
            return SelectValue(cond.Args[0], whenTrue, () => SelectValue(cond.Args[1], whenTrue, whenFalse, components), components);

        var kind = cond.Kind == SxKind.Op ? Comparison(cond.Op) : null;
        if (kind == "float")
        {
            var t = whenTrue();
            var fv = whenFalse();
            var a = Scalar(cond.Args[0]);
            var b = Scalar(cond.Args[1]);
            var (greater, equal, less) = cond.Op switch
            {
                "lt" => (fv, fv, t),
                "ge" => (t, t, fv),
                "eq" => (fv, t, fv),
                _ => (t, fv, t)
            };
            return Keyed($"if:{a.Node}:{a.Output}:{b.Node}:{b.Output}:{greater.Node}:{greater.Output}:{equal.Node}:{equal.Output}:{less.Node}:{less.Output}", () =>
            {
                var e = Create("If");
                Connect(e, "A", a);
                Connect(e, "B", b);
                Connect(e, "AGreaterThanB", greater);
                Connect(e, "AEqualsB", equal);
                Connect(e, "ALessThanB", less);
                return Out(e, 0, Math.Max(t.Components, fv.Components));
            });
        }

        var tv = whenTrue();
        var ev = whenFalse();
        var test = kind switch
        {
            "int" => cond.Op switch { "ilt" => "asint(A) < asint(B)", "ige" => "asint(A) >= asint(B)", "ieq" => "asint(A) == asint(B)", _ => "asint(A) != asint(B)" },
            "uint" => cond.Op == "ult" ? "asuint(A) < asuint(B)" : "asuint(A) >= asuint(B)",
            _ => null
        };
        var outputs = Math.Max(tv.Components, ev.Components);
        var type = outputs == 1 ? "float" : $"float{outputs}";
        if (test != null)
            return Custom($"return ({test}) ? ({type}) C : ({type}) D;", cond.Op, outputs, Scalar(cond.Args[0]), Scalar(cond.Args[1]), tv, ev);
        return Custom($"return asuint(A) != 0 ? ({type}) B : ({type}) C;", "select", outputs, Scalar(cond), tv, ev);
    }

    private Value Leaf(Sx x)
    {
        switch (x.Op)
        {
            case MaterialShaderBinder.MaterialCategory:
                if (_buffer.TryGetValue(x.A, out var entry))
                    return PreshaderLane(entry.Node, entry.Component);
                Warnings.Add($"material buffer offset {x.A} has no preshader slot");
                return Constant(0);
            case "in":
                return Input(x);
            case MaterialShaderBinder.CustomDataCategory:
            {
                var index = x.A;
                var defaultValue = x.Args.Length > 0 ? Scalar(x.Args[0]) : null;
                return Keyed($"pcd:{index}:{defaultValue?.Node}:{defaultValue?.Output}", () =>
                {
                    var e = Create("PerInstanceCustomData");
                    e.Properties["DataIndex"] = index;
                    if (defaultValue != null) Connect(e, "DefaultValue", defaultValue);
                    return Out(e);
                });
            }
            case MaterialShaderBinder.ViewCategory:
                return View(x);
            case PreshaderCategory:
                return Mask(Preshader(_preshaderLeaves[x.A]), x.B);
            case MaterialShaderBinder.PrimitiveCategory:
                return Primitive(x);
            case EngineCategory:
                return Engine(x);
            case MaterialShaderBinder.UniformCategory:
                if (x.Label?.StartsWith("MaterialCollection") == true && Collection(x) is { } collection) return collection;
                if (LocalToWorldEntry(x.Label) is { } matrixEntry) return matrixEntry;
                if (IsPassInfrastructure(x.Label)) return Constant(0);
                break;
        }

        return EngineCustom(x.Label ?? x.Op, x);
    }

    private Value Engine(Sx x)
    {
        var c = x.A;
        switch (x.Label)
        {
            case "TranslatedWorldPosition":
            case "WorldPosition":
            {
                var mode = (x.Label == "WorldPosition" ? 0 : 2) + x.B;
                var node = Keyed($"wpos:{mode}", () =>
                {
                    var e = Create("WorldPosition");
                    if (mode != 0)
                        e.Properties["WorldPositionShaderOffset"] = "EWorldPositionIncludedOffsets::" + mode switch
                        {
                            1 => "WPT_ExcludeAllShaderOffsets",
                            2 => "WPT_CameraRelative",
                            _ => "WPT_CameraRelativeNoOffsets"
                        };
                    return Out(e, 0, 3);
                });
                return Mask(node, c);
            }
            case "ViewportUV":
                return Mask(Keyed("screenpos", () => Out(Create("ScreenPosition"), 0, 2)), c);
            case "CameraPosition":
                return Mask(Keyed("campos", () => Out(Create("CameraPositionWS"), 0, 3)), c);            case "PreViewTranslation":
                return Binary("Multiply", Mask(Keyed("campos", () => Out(Create("CameraPositionWS"), 0, 3)), c), Constant(-1));
        }
        return EngineCustom(x.Label ?? "", x);
    }

    private Value EngineCustom(string label, Sx x)
    {
        var code = label.Replace("PerInstanceCustomData", "0");
        return Custom($"return {code};", label, 1);
    }

    private Value Input(Sx x)
    {
        var label = x.Label ?? "";
        var dot = label.LastIndexOf('.');
        var semantic = dot > 0 ? label[..dot] : label;
        var c = dot > 0 ? "xyzw".IndexOf(label[dot + 1]) : 0;

        if (MaterialShaderAnalyzer.SpriteFactories.Contains(_pins.VertexFactory) && SpriteInput(semantic, c) is { } particle) return particle;

        if (semantic.StartsWith("TEXCOORD") && int.TryParse(semantic[8..], out var reg) && !MaterialShaderAnalyzer.SpriteFactories.Contains(_pins.VertexFactory))
        {
            if (reg == 11 && c < 3) return Mask(Keyed("vnws", () => Out(Create("VertexNormalWS"), 0, 3)), c);
            if (reg == 11 && c == 3) return Custom("return Parameters.UnMirrored;", "TangentSign", 1);
            if (reg == 10 && c < 3) return Mask(Keyed("vtws", () => Out(Create("VertexTangentWS"), 0, 3)), c);
            if (reg < 4)
            {
                var uv = reg * 2 + c / 2;
                var coordinate = Keyed($"uv:{uv}", () =>
                {
                    var e = Create("TextureCoordinate");
                    e.Properties["CoordinateIndex"] = uv;
                    return Out(e, 0, 2);
                });
                return Mask(coordinate, c % 2);
            }
        }

        if (semantic == "COLOR")
        {
            var color = Keyed("vcolor", () => Out(Create("VertexColor"), 0, 3));
            return new Value { Node = color.Node, Output = 1 + c, Source = color, Component = c };
        }

        if (semantic == "SV_Position") return Mask(Custom("return Parameters.SvPosition;", "SV_Position", 4), c);
        if (semantic == "SV_IsFrontFace") return Custom("return asfloat(Parameters.TwoSidedSign > 0 ? 0xFFFFFFFFu : 0u);", "IsFrontFace", 1);
        if (semantic == "PER_INSTANCE_RANDOM") return Keyed("pir", () => Out(Create("PerInstanceRandom")));

        Warnings.Add($"interpolant {label} emitted as 0");
        return Constant(0);
    }

    private Value TexCoord(int uv, int c) => Mask(Keyed($"uv:{uv}", () =>
    {
        var e = Create("TextureCoordinate");
        e.Properties["CoordinateIndex"] = uv;
        return Out(e, 0, 2);
    }), c % 2);

    private Value Particle(string type, int output = 0, int components = 1)
    {
        var node = Keyed("particle:" + type, () => Out(Create(type)));
        return Keyed($"particle:{type}:{output}", () => new Value { Node = node.Node, Output = output, Components = components });
    }

    private Value ParticleColor(int c)
    {
        var color = Keyed("pcolor", () => Out(Create("ParticleColor"), 0, 3));
        return new Value { Node = color.Node, Output = 1 + c, Source = color, Component = c };
    }

    private Value DynamicParameter(int index, int c)
    {
        var node = Keyed($"dynparam:{index}", () =>
        {
            var e = Create("DynamicParameter");
            if (index > 0) e.Properties["ParameterIndex"] = index;
            return Out(e, 4, 4);
        });
        return new Value { Node = node.Node, Output = c, Source = node, Component = c };
    }

    /* 4.20 has no Exponential2 node: 2^x is a Power with a constant base there */
    private Value Exp2(Value x) => _pins.IsLegacy ? Pow(2, x) : Unary("Exponential2", x);

    /* Power takes its width from Base, so the constant base is as wide as the exponent */
    private Value Pow(float b, Value x)
    {
        x = Strict(x);
        return Binary("Power", ConstantVector(Enumerable.Repeat(b, Math.Max(1, x.Components)).ToArray()), x, "Base", "Exponent");
    }

    private Value SubUV(int output, int c)
    {
        if (!_pins.IsLegacy)
            return Mask(Particle("ParticleSubUVProperties", output, output < 2 ? 2 : 1), output < 2 ? c % 2 : 0);

        /* Before ParticleSubUVProperties the coordinates were only reachable through the material's
         * particle parameters, which a shader declares only once a ParticleSubUV node is compiled
         * (USE_PARTICLE_SUBUVS). A Custom node reads them and takes that node as an input it never
         * uses, which is enough to make the translator declare them. */
        var enabler = Keyed("particle:SubUVEnabler", () =>
        {
            var e = Create("ParticleSubUV");
            e.Properties["Texture"] = new JObject { ["ObjectName"] = "Texture2D'DefaultTexture'", ["ObjectPath"] = "/Engine/EngineResources/DefaultTexture.0" };
            return Out(e, 0, 4);
        });
        var read = output < 2
            ? Custom($"return Parameters.Particle.SubUVCoords[{output}];", $"SubUV coordinates {output}", 2, enabler)
            : Custom("return Parameters.Particle.SubUVLerp;", "SubUV blend", 1, enabler);
        return output < 2 ? Mask(read, c % 2) : read;
    }

    /* What a sprite vertex factory's interpolants carry (NiagaraSpriteVertexFactory.ush,
     * ParticleSpriteVertexFactory.ush, ParticleGPUSpriteVertexFactory.ush). The base pass's own
     * interpolants start at TEXCOORD7 in every one of them. */
    private Value? SpriteInput(string semantic, int c)
    {
        var factory = _pins.VertexFactory;
        var reg = semantic.StartsWith("TEXCOORD") && int.TryParse(semantic[8..], out var r) ? r : -1;

        switch (semantic)
        {
            case "PARTICLE_SUBUVS": return SubUV(c < 2 ? 0 : 1, c);
            case "PARTICLE_TIME": return Particle("ParticleRelativeTime");
            case "PARTICLE_POSITION":
                return c < 3 ? Mask(Particle("ParticlePositionWS", 0, 3), c) : Particle("ParticleRadius");
            case "PARTICLE_VELOCITY":
                return c < 3 ? Mask(Particle("ParticleDirection", 0, 3), c) : Particle("ParticleSpeed");
            case "PARTICLE_SIZE": return Mask(Particle("ParticleSize", 0, 2), c);
            case "PARTICLE_SPRITE_ROTATION": return Particle("ParticleSpriteRotation");
            /* TANGENTTOWORLD0 and 2 compile to TEXCOORD10 and 11 (Common.ush); the first row's w is the
             * sub-image blend in the sprite factories that keep it there */
            case "TANGENTX" or "TANGENTTOWORLD0" or "TEXCOORD10" when c < 3: return Mask(Keyed("vtws", () => Out(Create("VertexTangentWS"), 0, 3)), c);
            case "TANGENTZ" or "TANGENTTOWORLD2" or "TEXCOORD11" when c < 3: return Mask(Keyed("vnws", () => Out(Create("VertexNormalWS"), 0, 3)), c);
            case "TANGENTTOWORLD0" or "TEXCOORD10" when c == 3 && factory != "FGPUSpriteVertexFactory": return SubUV(2, 0);
        }

        if (semantic.StartsWith("PARTICLE_DYNAMIC_PARAM"))
        {
            var suffix = semantic["PARTICLE_DYNAMIC_PARAM".Length..];
            if (suffix.Length == 0) return DynamicParameter(0, c);
            if (int.TryParse(suffix, out var dynamic)) return DynamicParameter(dynamic, c);
        }

        if (reg < 0 || reg >= 7) return null;
        switch (factory)
        {
            case "FNiagaraSpriteVertexFactory":
                if (reg == 0) return ParticleColor(c);
                return TexCoord((reg - 1) * 2 + c / 2, c);
            case "FParticleSpriteVertexFactory":
                if (reg == 0) return SubUV(2, 0);
                if (reg == 1) return DynamicParameter(0, c);
                if (reg == 2) return ParticleColor(c);
                return TexCoord((reg - 3) * 2 + c / 2, c);
            case "FGPUSpriteVertexFactory":
                if (reg == 4) return c switch
                {
                    0 => SubUV(2, 0),
                    1 => Particle("ParticleRelativeTime"),
                    2 => Particle("ParticleMotionBlurFade"),
                    _ => Particle("ParticleRandom")
                };
                if (reg == 5) return ParticleColor(c);
                if (reg < 4) return TexCoord(reg * 2 + c / 2, c);
                return null;
        }
        return null;
    }

    private Value View(Sx x)
    {
        var label = x.Label ?? "";
        if (label == "View.GameTime") return Keyed("time", () => Out(Create("Time")));
        if (label == "View.RealTime") return Keyed("realtime", () =>
        {
            var e = Create("Time");
            e.Properties["bIgnorePause"] = true;
            return Out(e);
        });
        if (label is "View.ViewSizeAndInvSize.x" or "View.ViewSizeAndInvSize.y")
            return Mask(Keyed("viewsize", () => Out(Create("ViewSize"), 0, 2)), label[^1] - 'x');
        if (label is "View.ViewSizeAndInvSize.z" or "View.ViewSizeAndInvSize.w")
            return Binary("Divide", Constant(1), Mask(Keyed("viewsize", () => Out(Create("ViewSize"), 0, 2)), label[^1] == 'z' ? 0 : 1));
        var atmosphere = System.Text.RegularExpressions.Regex.Match(label, @"^View\.AtmosphereLightDirection\[(\d)\]\.([xyz])$");
        if (atmosphere.Success)
        {
            var light = int.Parse(atmosphere.Groups[1].Value);
            return Mask(Keyed($"atmolight:{light}", () =>
            {
                var e = Create("SkyAtmosphereLightDirection");
                e.Properties["LightIndex"] = light;
                return Out(e, 0, 3);
            }), "xyz".IndexOf(atmosphere.Groups[2].Value[0]));
        }
        var name = label.StartsWith("View.") ? label[5..].Split('.', '[')[0] : "";
        if (IsViewInfrastructure(name))
            return Constant(0);
        /* Integer members travel as their bits, the way the integer operations read them */
        if (_pins.Profile.IsIntegerViewMember(name))
            return Custom($"return asfloat({label});", label, 1);
        return Custom($"return {label};", label, 1);
    }

    private static bool IsEngineTexture(string label) =>
        label.Contains("SceneDepthTexture") || label.Contains("SceneColorTexture") ||
        label.Contains("VolumetricFog") || label.Contains("IndirectLighting") ||
        label.Contains("ReflectionCubemap") || label.Contains("PreIntegratedGF") ||
        label.Contains("ShadowDepth") || label.Contains("LightAttenuation") ||
        label.Contains("SSProfilesTexture") || label.Contains("TransmissionProfile") ||
        label.Contains("VolumetricLightmap") || label.Contains("SkyIrradiance") ||
        label.Contains("HairScatteringLUT") || label.Contains("GBufferATexture") ||
        label.Contains("GBufferBTexture") || label.Contains("ScreenSpaceAO") ||
        label.Contains("CustomDepth");

    private static bool IsPassInfrastructure(string? label)
    {
        if (label == null) return false;
        var sep = label.IndexOfAny(['.', '[']);
        var prefix = sep > 0 ? label[..sep] : label;
        if (prefix.StartsWith("ub", StringComparison.Ordinal) && prefix.Length <= 5) return true;
        if (prefix is "TranslucentBasePass" or "TranslucentDepthPass" or "OpaqueBasePass"
            or "MobileBasePass" or "ReflectionCapture" or "VelocityPass") return true;
        if (prefix == "Primitive")
        {
            var dot = label.IndexOf('.');
            if (dot > 0)
            {
                var member = label[(dot + 1)..].Split('.', '[')[0];
                if (member is "WorldToLocal" or "LocalToWorld" or "PreviousLocalToWorld") return true;
            }
        }
        return false;
    }

    private static bool IsViewInfrastructure(string member) => member is
        "TranslatedWorldToClip" or "WorldToClip" or "ClipToWorld" or
        "TranslatedWorldToView" or "ViewToTranslatedWorld" or
        "TranslatedWorldToCamera" or "CameraToTranslatedWorld" or
        "WorldToView" or "ViewToWorld" or
        "TranslatedWorldToCameraView" or "CameraViewToTranslatedWorld" or
        "ViewToPrevClip" or "PrevProjection" or
        "ScreenToWorld" or "ScreenToTranslatedWorld" or
        "MobileMultiviewShadowTransform" or
        "VolumetricFogInvGridSize" or "VolumetricFogGridZParams" or
        "VolumetricLightmapWorldToUVScale" or "VolumetricLightmapWorldToUVAdd" or
        "VolumetricLightmapIndirectionTextureSize" or "VolumetricLightmapBrickSize" or
        "SharedBilinearClampedSampler" or "SharedBilinearWrappedSampler" or
        "SharedTrilinearClampedSampler" or "SharedTrilinearWrappedSampler" or
        "SVPositionToTranslatedWorld" or "ScreenPositionScaleBias" or
        "PrevScreenPositionScaleBias" or "ViewRectMin" or
        "IndirectLightingCacheShowFlag" or
        "ReflectionCubemapMaxMip" or
        "SkyBoxMul";

    private Value Primitive(Sx x)
    {
        var label = x.Label ?? "";
        var dot = label.LastIndexOf('.');
        var c = dot > 0 && label.Length - dot == 2 ? "xyz".IndexOf(label[dot + 1]) : -1;
        if (label.StartsWith("Primitive.ObjectWorldPositionHigh") && c >= 0) return Mask(Keyed("objpos", () => Out(Create("ObjectPositionWS"), 0, 3)), c);
        if (label.StartsWith("Primitive.ActorWorldPositionHigh") && c >= 0) return Mask(Keyed("actorpos", () => Out(Create("ActorPositionWS"), 0, 3)), c);
        if (label.StartsWith("Primitive.ObjectWorldPositionLow") || label.StartsWith("Primitive.ActorWorldPositionLow")) return Constant(0);
        if (label == "Primitive.ObjectRadius") return Keyed("objradius", () => Out(Create("ObjectRadius")));
        if (label.StartsWith("Primitive.ObjectBounds.") && c >= 0) return Mask(Keyed("objbounds", () => Out(Create("ObjectBounds"), 0, 3)), c);
        if (label.StartsWith("Primitive.ObjectOrientation.") && c >= 0) return Mask(Keyed("objorientation", () => Out(Create("ObjectOrientation"), 0, 3)), c);
        /* Where the primitive's local origin lands in the world */
        if (label.StartsWith("Primitive.LocalOrigin") && c >= 0)
            return Mask(Keyed("localorigin", () =>
            {
                var e = Create("TransformPosition");
                e.Properties["TransformSourceType"] = "EMaterialPositionTransformSource::TRANSFORMPOSSOURCE_Local";
                e.Properties["TransformType"] = "EMaterialPositionTransformSource::TRANSFORMPOSSOURCE_World";
                Connect(e, "Input", ConstantVector([0, 0, 0]));
                return Out(e, 0, 3);
            }), c);
        if (LocalToWorldEntry(label) is { } entry) return entry;
        var member = label.StartsWith("Primitive.") ? label["Primitive.".Length..] : label;
        var memberRoot = member.Split('.', '[')[0];
        if (memberRoot is "WorldToLocal" or "LocalToWorld" or "PreviousLocalToWorld" or "PreviousWorldToLocal" or "CustomPrimitiveData")
            return Constant(0);
        if (_pins.IsLegacy)
        {
            /* UE4 keys the primitive's data by its id and keeps the determinant sign beside the scale */
            if (member.StartsWith("InvNonUniformScale.")) member = "InvNonUniformScaleAndDeterminantSign" + member["InvNonUniformScale".Length..];
            return Custom($"return GetPrimitiveData(Parameters.PrimitiveId).{member};", label, 1);
        }
        return Custom($"return GetPrimitiveData(Parameters).{member};", label, 1);
    }

    /* One entry of the primitive's local to world matrix, said as the nodes that read it.
     *
     * The shader a graph is read back from is the one built for a lone mesh, where the matrix is the
     * primitive's own. Instanced meshes put each instance's matrix there instead, which a node asks
     * for and a matrix read written out as code never gets: foliage left reading the component's
     * would turn every instance about the component's origin. The last row is where the local origin
     * lands, and each of the others is where a local axis points. */
    private Value? LocalToWorldEntry(string? label)
    {
        if (label == null) return null;
        var match = System.Text.RegularExpressions.Regex.Match(label, @"^(?:Primitive\.)?LocalToWorld(?:\[(\d)\]\[(\d)\]|\.M\[(\d)\]\.([xyzw]))$");
        if (!match.Success) return null;
        var row = match.Groups[1].Success ? match.Groups[1].Value[0] - '0' : match.Groups[3].Value[0] - '0';
        var column = match.Groups[2].Success ? match.Groups[2].Value[0] - '0' : "xyzw".IndexOf(match.Groups[4].Value[0]);
        if (row is < 0 or > 3) return null;
        if (column == 3) return Constant(row == 3 ? 1 : 0);
        if (column is < 0 or > 2) return null;
        if (row == 3)
            return Mask(Keyed("localorigin", () =>
            {
                var e = Create("TransformPosition");
                e.Properties["TransformSourceType"] = "EMaterialPositionTransformSource::TRANSFORMPOSSOURCE_Local";
                e.Properties["TransformType"] = "EMaterialPositionTransformSource::TRANSFORMPOSSOURCE_World";
                Connect(e, "Input", ConstantVector([0, 0, 0]));
                return Out(e, 0, 3);
            }), column);
        return Mask(Keyed($"localaxis:{row}", () =>
        {
            var e = Create("Transform");
            e.Properties["TransformSourceType"] = "EMaterialVectorCoordTransformSource::TRANSFORMSOURCE_Local";
            e.Properties["TransformType"] = "EMaterialVectorCoordTransform::TRANSFORM_World";
            Connect(e, "Input", ConstantVector(row switch { 0 => [1, 0, 0], 1 => [0, 1, 0], _ => [0, 0, 1] }));
            return Out(e, 0, 3);
        }), column);
    }

    private Value? Collection(Sx x)
    {
        var label = x.Label!;
        var open = label.IndexOf('[');
        var close = label.IndexOf(']');
        if (open < 0 || close < 0 || !int.TryParse(label["MaterialCollection".Length..open], out var slot)) return null;
        if (!int.TryParse(label[(open + 1)..close], out var row)) return null;
        var c = "xyzw".IndexOf(label[^1]);

        if (CachedData(_material) is not { } cachedData) return null;
        if (!cachedData.TryGetValue(out FStructFallback[] infos, "ParameterCollectionInfos") || slot >= infos.Length) return null;
        if (!infos[slot].TryGetValue(out FPackageIndex collectionIndex, "ParameterCollection")) return null;
        var collection = collectionIndex.Load<UObject>();
        if (collection == null) return null;

        var scalars = collection.GetOrDefault<FStructFallback[]>("ScalarParameters") ?? [];
        var vectors = collection.GetOrDefault<FStructFallback[]>("VectorParameters") ?? [];
        var flat = row * 4 + c;
        var scalarRows = (scalars.Length + 3) / 4;
        FStructFallback? parameter;
        var component = -1;
        if (flat < scalars.Length) parameter = scalars[flat];
        else if (row >= scalarRows && row - scalarRows < vectors.Length)
        {
            parameter = vectors[row - scalarRows];
            component = c;
        }
        else return Constant(0);

        var name = parameter.GetOrDefault<FName>("ParameterName").Text;
        var id = parameter.GetOrDefault<FGuid>("Id");
        var path = collection.GetPathName();
        var node = Keyed($"mpc:{path}:{name}", () =>
        {
            var e = Create("CollectionParameter");
            e.Properties["Collection"] = new JObject { ["ObjectName"] = $"MaterialParameterCollection'{collection.Name}'", ["ObjectPath"] = path.Split('.')[0] + ".0" };
            e.Properties["ParameterName"] = name;
            e.Properties["ParameterId"] = id.ToString(EGuidFormats.UniqueObjectGuid);
            return Out(e, 0, component >= 0 ? 4 : 1);
        });
        return component >= 0 ? Mask(node, component) : node;
    }

    /* One lane of a preshader value, followed through swizzles and appends to the lane it comes from,
     * so a read of it is that channel of what was swizzled rather than a lane of the whole vector */
    private Value PreshaderLane(PreshaderNode node, int component)
    {
        switch (node)
        {
            case PreshaderSwizzle swizzle when swizzle.Indices.Length > 0:
                return PreshaderLane(swizzle.Source, swizzle.Indices[Math.Clamp(component, 0, swizzle.Indices.Length - 1)]);
            case PreshaderOperation { Opcode: EPreshaderOpcode.AppendVector } append when append.Arguments.Length == 2 && _pins.IsLegacy:
            {
                var first = append.Arguments[0];
                return component < first.NumComponents ? PreshaderLane(first, component) : PreshaderLane(append.Arguments[1], component - first.NumComponents);
            }
            default:
                return Mask(Preshader(node), component);
        }
    }

    private Value Preshader(PreshaderNode node)
    {
        if (_preshaderMemo.TryGetValue(node, out var v)) return v;
        v = EmitPreshader(node);
        _preshaderMemo[node] = v;
        return v;
    }

    private Value EmitPreshader(PreshaderNode node)
    {
        switch (node)
        {
            case PreshaderConstant constant:
                return ConstantVector(constant.Values);
            case PreshaderParameter parameter:
                return Keyed("param:" + parameter.Name, () =>
                {
                    if (parameter.Type == EMaterialParameterType.Scalar)
                    {
                        var e = Create("ScalarParameter");
                        e.Properties["ParameterName"] = parameter.Name;
                        e.Properties["DefaultValue"] = parameter.DefaultValue.Length > 0 ? parameter.DefaultValue[0] : 0f;
                        return Out(e);
                    }
                    var d = parameter.DefaultValue;
                    var vector = Create(parameter.Type == EMaterialParameterType.DoubleVector ? "DoubleVectorParameter" : "VectorParameter");
                    vector.Properties["ParameterName"] = parameter.Name;
                    vector.Properties["DefaultValue"] = new JObject
                    {
                        ["R"] = d.Length > 0 ? d[0] : 0f, ["G"] = d.Length > 1 ? d[1] : 0f,
                        ["B"] = d.Length > 2 ? d[2] : 0f, ["A"] = d.Length > 3 ? d[3] : 0f
                    };
                    return new Value { Node = vector.Name, Output = 5, Components = 4 };
                });
            case PreshaderSwizzle swizzle:
            {
                var source = Preshader(swizzle.Source);
                var indices = swizzle.Indices;
                if (indices.Length == 1) return Mask(source, indices[0]);
                if (indices.SequenceEqual(Enumerable.Range(0, indices.Length).Select(i => (byte) i))) return MaskRange(source, indices.Length);
                return Append(indices.Select(i => Mask(source, i)).ToArray());
            }
            case PreshaderOperation op:
                return PreshaderOp(op);
            case PreshaderViewValue view:
                return View(_pins.Factory.Leaf(MaterialShaderBinder.ViewCategory, 0, 0, 0, view.Label));
            case PreshaderTextureProperty texture:
            {
                var e = Create("TextureProperty");
                e.Properties["Property"] = texture.Opcode == EPreshaderOpcode.TexelSize ? "EMaterialExposedTextureProperty::TMTM_TexelSize" : "EMaterialExposedTextureProperty::TMTM_TextureSize";
                if (TextureObject(texture.TextureIndex) is { } tex) Connect(_byName[tex.Node], "TextureObject", tex);
                Warnings.Add($"texture property of {texture.ParameterName} needs a texture object");
                return Out(e, 0, 2);
            }
        }
        return Constant(0);
    }

    private Value? TextureObject(int textureIndex) => null;

    private Value PreshaderOp(PreshaderOperation op)
    {
        var args = op.Arguments.Select(Preshader).ToArray();
        /* A legacy swizzle of one channel is that channel four times over, of which the operation reads
         * only as many lanes as it is wide */
        var width = op.NumComponents;
        if (width > 0 && op.Opcode is not (EPreshaderOpcode.Dot or EPreshaderOpcode.Cross or EPreshaderOpcode.Length or EPreshaderOpcode.Normalize or EPreshaderOpcode.AppendVector))
            for (var i = 0; i < args.Length; i++)
                if (args[i].Components > width && args[i].Components > 1) args[i] = MaskRange(args[i], width);
        Value A(int i) => args[i];
        switch (op.Opcode)
        {
            case EPreshaderOpcode.Add: return Binary("Add", A(0), A(1));
            case EPreshaderOpcode.Sub: return Binary("Subtract", A(0), A(1));
            case EPreshaderOpcode.Mul: return Binary("Multiply", A(0), A(1));
            case EPreshaderOpcode.Div: return Binary("Divide", A(0), A(1));
            case EPreshaderOpcode.Fmod: return Binary("Fmod", A(0), A(1));
            case EPreshaderOpcode.Modulo: return Binary("Fmod", A(0), A(1));
            case EPreshaderOpcode.Min: return Binary("Min", A(0), A(1));
            case EPreshaderOpcode.Max: return Binary("Max", A(0), A(1));
            case EPreshaderOpcode.Clamp:
                return Keyed($"clamp:{A(0).Node}:{A(1).Node}:{A(2).Node}", () =>
                {
                    var e = Create("Clamp");
                    Connect(e, "Input", A(0));
                    Connect(e, "Min", A(1));
                    Connect(e, "Max", A(2));
                    return Out(e, 0, A(0).Components);
                });
            case EPreshaderOpcode.Sin: return Unary("Sine", A(0), "Input", p => p["Period"] = 6.2831853f);
            case EPreshaderOpcode.Cos: return Unary("Cosine", A(0), "Input", p => p["Period"] = 6.2831853f);
            case EPreshaderOpcode.Tan: return Unary("Tangent", A(0), "Input", p => p["Period"] = 6.2831853f);
            case EPreshaderOpcode.Asin: return Unary("Arcsine", A(0));
            case EPreshaderOpcode.Acos: return Unary("Arccosine", A(0));
            case EPreshaderOpcode.Atan: return Unary("Arctangent", A(0));
            case EPreshaderOpcode.Atan2: return Binary("Arctangent2", A(0), A(1), "Y", "X");
            case EPreshaderOpcode.Dot: return Binary("DotProduct", A(0), A(1));
            case EPreshaderOpcode.Cross: return Binary("CrossProduct", A(0), A(1));
            case EPreshaderOpcode.Sqrt: return Unary("SquareRoot", A(0));
            case EPreshaderOpcode.Rcp: return Binary("Divide", Constant(1), A(0));
            case EPreshaderOpcode.Length: return Unary("Length", A(0));
            case EPreshaderOpcode.Normalize: return Unary("Normalize", A(0), "VectorInput");
            case EPreshaderOpcode.Saturate: return Unary("Saturate", A(0));
            case EPreshaderOpcode.Abs: return Unary("Abs", A(0));
            case EPreshaderOpcode.Floor: return Unary("Floor", A(0));
            case EPreshaderOpcode.Ceil: return Unary("Ceil", A(0));
            case EPreshaderOpcode.Round: return Unary("Round", A(0));
            case EPreshaderOpcode.Trunc: return Unary("Truncate", A(0));
            case EPreshaderOpcode.Sign: return Unary("Sign", A(0));
            case EPreshaderOpcode.Frac:
            case EPreshaderOpcode.Fractional: return Unary("Frac", A(0));
            case EPreshaderOpcode.Log2: return Unary("Logarithm2", A(0), "X");
            case EPreshaderOpcode.Log10: return Unary("Logarithm10", A(0), "X");
            case EPreshaderOpcode.Log: return _pins.IsLegacy ? Binary("Multiply", Unary("Logarithm2", A(0), "X"), Constant(0.6931472f)) : Unary("Logarithm", A(0));
            case EPreshaderOpcode.Exp: return _pins.IsLegacy ? Pow(2.7182818f, A(0)) : Unary("Exponential", A(0));
            case EPreshaderOpcode.Exp2: return Exp2(A(0));
            case EPreshaderOpcode.Neg: return Binary("Multiply", A(0), Constant(-1));
            case EPreshaderOpcode.AppendVector:
            {
                var total = Math.Clamp(width > 0 ? width : 4, A(0).Components + 1, 4);
                return A(0).Components + A(1).Components > total ? Append(A(0), MaskRange(A(1), total - A(0).Components)) : Append(A(0), A(1));
            }
        }
        Warnings.Add($"preshader opcode {op.Opcode} emitted as 0");
        return ConstantVector(new float[Math.Max(1, op.NumComponents)]);
    }

    private (string Type, string Path, string Name)? Texture(int textureIndex)
    {
        if (_textureInfo.TryGetValue(textureIndex, out var info)) return info;
        info = null;
        if (textureIndex >= 0 && textureIndex < _referencedTextures.Length && _referencedTextures[textureIndex] is { IsNull: false } index)
        {
            var resolved = index.ResolvedObject;
            if (resolved != null)
            {
                /* A font's page sits inside the font, so it is named through it, Font:Page */
                var name = resolved.Outer is { Outer: not null } owner ? $"{owner.Name.Text}:{resolved.Name.Text}" : resolved.Name.Text;
                info = (resolved.Class?.Name.Text ?? "Texture2D", resolved.GetPathName().Split('.')[0], name);
            }
        }
        _textureInfo[textureIndex] = info;
        return info;
    }

    private string SamplerType(int textureIndex, bool isVirtual)
    {
        if (_samplerTypes.TryGetValue(textureIndex, out var cached)) return cached;
        var type = "Color";
        try
        {
            if (textureIndex >= 0 && textureIndex < _referencedTextures.Length && _referencedTextures[textureIndex].TryLoad(out UTexture texture))
            {
                _samplerTypes[textureIndex] = SamplerTypeOf(texture, isVirtual);
                return _samplerTypes[textureIndex];
            }
        }
        catch (Exception e)
        {
            Warnings.Add($"texture {textureIndex}: {e.Message}");
        }
        if (isVirtual) type = "Virtual" + type;
        _samplerTypes[textureIndex] = type;
        return type;
    }

    private static string SamplerTypeOf(UTexture texture, bool isVirtual)
    {
        var compression = texture.GetOrDefault<FName>("CompressionSettings").Text;
        var srgb = texture.GetOrDefault("SRGB", true);
        isVirtual |= texture.GetOrDefault("VirtualTextureStreaming", false);
        var type = compression switch
        {
            var s when s.EndsWith("TC_Normalmap") => "Normal",
            var s when s.EndsWith("TC_Masks") => "Masks",
            var s when s.EndsWith("TC_Grayscale") || s.EndsWith("TC_Alpha") || s.EndsWith("TC_SingleFloat") || s.EndsWith("TC_HalfFloat") => srgb ? "Grayscale" : "LinearGrayscale",
            var s when s.EndsWith("TC_HDR") || s.EndsWith("TC_HDR_Compressed") || s.EndsWith("TC_VectorDisplacementmap") || s.EndsWith("TC_HDR_F32") => "LinearColor",
            var s when s.EndsWith("TC_DistanceFieldFont") => "DistanceFieldFont",
            _ => srgb ? "Color" : "LinearColor"
        };
        return isVirtual ? "Virtual" + type : type;
    }

    private bool IsNormalTexture(Sx sample)
    {
        var resource = _pins.Binder.MaterialTexture(sample.A);
        if (resource?.Parameter == null) return false;
        return SamplerType(resource.Parameter.TextureIndex, resource.Kind == MaterialResourceKind.VirtualPhysical).EndsWith("Normal");
    }

    private Value? NormalMapComponent(Sx x)
    {
        if (x.Is("add") && x.Args.Any(a => a.IsFloat(-1)))
        {
            var mul = x.Args.FirstOrDefault(a => a.Is("mul") && a.Args.Any(b => b.IsFloat(2)));
            var sample = mul?.Args.FirstOrDefault(b => b.Kind == SxKind.Sample);
            if (sample != null && sample.C < 2 && IsNormalTexture(sample))
                return Mask(SampleNode(sample), sample.C);
        }
        if (x.Is("sqrt"))
        {
            var inner = x.Args[0];
            if (inner.Is("max") || inner.Is("saturate")) inner = inner.Args.First(a => !a.IsConst);
            if (inner.Is("add") && inner.Args.Any(a => a.IsFloat(1)) && inner.Args.FirstOrDefault(a => a.Is("neg")) is { } neg && neg.Args[0].Is("dot"))
            {
                var dot = neg.Args[0];
                var sample = FindSample(dot);
                if (sample != null && IsNormalTexture(sample))
                    return Mask(SampleNode(sample), 2);
            }
        }
        return null;
    }

    private static Sx? FindSample(Sx root)
    {
        var stack = new Stack<Sx>();
        var seen = new HashSet<int>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (n.Kind == SxKind.Sample) return n;
            foreach (var a in n.Args) stack.Push(a);
        }
        return null;
    }

    private Value Sample(Sx x)
    {
        var resource = _pins.Binder.MaterialTexture(x.A);
        if (resource == null) return EngineSample(x);
        var node = SampleNode(x);
        var result = new Value { Node = node.Node, Output = 1 + (x.C & 3), Source = node, Component = x.C & 3 };
        return result;
    }

    private Value SampleNode(Sx x)
    {
        var resource = _pins.Binder.MaterialTexture(x.A)!;
        var parameter = resource.Parameter;
        var isVirtual = resource.Kind == MaterialResourceKind.VirtualPhysical || x.Op == "sample_vt";
        var textureIndex = parameter?.TextureIndex ?? -1;
        var parameterName = parameter?.ParameterInfo.Name.Text ?? "None";
        var coordCount = resource.ParameterType switch { 1 or 2 or 4 => 3, 3 => 4, _ => 2 };
        coordCount = Math.Min(coordCount, x.Args.Length);
        var key = $"tex:{x.A}:{x.Op}:{string.Join(",", x.Args.Select(a => a.Id))}";

        return Keyed(key, () =>
        {
            var named = parameterName != "None";
            if (named && FontParameter(parameterName) is { } font)
            {
                var f = Create("FontSampleParameter");
                f.Properties["ParameterName"] = parameterName;
                if (font.Font != null) f.Properties["Font"] = font.Font;
                f.Properties["FontTexturePage"] = font.Page;
                /* A font sample always reads the first UV channel and has no input to say otherwise */
                if (!IsDefaultUv(x.Args.Take(coordCount).ToArray()))
                    Warnings.Add($"font parameter {parameterName} is read at other coordinates, which a font sample cannot take");
                return Out(f, 0, 3);
            }
            var type = resource.ParameterType switch
            {
                1 => named ? "TextureSampleParameterCube" : "TextureSample",
                2 => named ? "TextureSampleParameter2DArray" : "TextureSample",
                4 => named ? "TextureSampleParameterVolume" : "TextureSample",
                _ => named ? "TextureSampleParameter2D" : "TextureSample"
            };
            var coords = Lanes(x.Args.Take(coordCount).ToArray());
            var e = Create(type);
            if (named) e.Properties["ParameterName"] = parameterName;
            if (Texture(textureIndex) is { } texture)
                e.Properties["Texture"] = new JObject { ["ObjectName"] = $"{texture.Type}'{texture.Name}'", ["ObjectPath"] = texture.Path + ".0" };
            e.Properties["SamplerType"] = "EMaterialSamplerType::SAMPLERTYPE_" + SamplerType(textureIndex, isVirtual);
            if (parameter != null && parameter.SamplerSource.ToString() != "SSM_FromTextureAsset")
                e.Properties["SamplerSource"] = "ESamplerSourceMode::" + parameter.SamplerSource;
            if (!IsDefaultUv(x.Args.Take(coordCount).ToArray())) Connect(e, "Coordinates", coords);

            var op = x.Op.Split("_o")[0];
            if ((op == "sample_l" || op == "sample_b") && x.Args.Length > coordCount)
            {
                e.Properties["MipValueMode"] = op == "sample_l" ? "ETextureMipValueMode::TMVM_MipLevel" : "ETextureMipValueMode::TMVM_MipBias";
                var mip = x.Args[coordCount];
                if (!(op == "sample_b" && mip.IsFloat(0))) Connect(e, "MipValue", Scalar(mip));
                else e.Properties.Remove("MipValueMode");
            }
            else if (op == "sample_d" && x.Args.Length >= coordCount * 3)
            {
                e.Properties["MipValueMode"] = "ETextureMipValueMode::TMVM_Derivative";
                Connect(e, "CoordinatesDX", Lanes(x.Args.Skip(coordCount).Take(coordCount).ToArray()));
                Connect(e, "CoordinatesDY", Lanes(x.Args.Skip(coordCount * 2).Take(coordCount).ToArray()));
            }
            return Out(e, 0, 3);
        });
    }

    private static bool IsNegationOf(Sx negated, Sx a) =>
        (negated.Is("neg") && negated.Args.Length == 1 && negated.Args[0] == a)
        || (negated.Is("mul") && negated.Args.Length == 2 && ((negated.Args[0] == a && negated.Args[1].IsConst && negated.Args[1].Float == -1f) || (negated.Args[1] == a && negated.Args[0].IsConst && negated.Args[0].Float == -1f)));

    private (Sx A, Sx B, Sx T)? LerpOf(Sx x)
    {
        if (!x.Is("add") || x.Args.Length != 2) return null;
        for (var i = 0; i < 2; i++)
        {
            var a = x.Args[i];
            var product = x.Args[1 - i];
            if (!product.Is("mul") || product.Args.Length != 2) continue;
            for (var j = 0; j < 2; j++)
            {
                var t = product.Args[j];
                var difference = product.Args[1 - j];
                /* lerp(a, 0, t) leaves no b to take a away from: a + t * -a */
                if (!a.IsConst && !t.IsConst && IsNegationOf(difference, a))
                    return (a, _f.Float(0), t);
                if (!difference.Is("add") || difference.Args.Length != 2) continue;
                for (var k = 0; k < 2; k++)
                {
                    var b = difference.Args[k];
                    var negated = difference.Args[1 - k];
                    if (negated.Is("neg") && negated.Args[0] == a && b != a && !b.Is("neg"))
                        return (a, b, t);
                    if (a.IsConst && negated.IsConst && negated.Float == -a.Float && !b.IsConst)
                        return (a, b, t);
                }
            }
        }
        return null;
    }

    private Value LerpNode(Value a, Value b, Value t) => Keyed($"lerp:{a.Node}:{a.Output}:{b.Node}:{b.Output}:{t.Node}:{t.Output}", () =>
    {
        var e = Create("LinearInterpolate");
        Connect(e, "A", a);
        Connect(e, "B", b);
        Connect(e, "Alpha", t);
        return Out(e, 0, Math.Max(a.Components, Math.Max(b.Components, t.Components)));
    });

    private static void Terms(Sx x, float sign, List<(float Sign, Sx Term)> terms)
    {
        if (x.Is("add"))
        {
            foreach (var a in x.Args) Terms(a, sign, terms);
            return;
        }
        if (x.Is("neg"))
        {
            Terms(x.Args[0], -sign, terms);
            return;
        }
        terms.Add((sign, x));
    }

    private static List<(float Sign, Sx Term)> Terms(Sx x)
    {
        var terms = new List<(float, Sx)>();
        Terms(x, 1, terms);
        return terms;
    }

    private static (Sx Remainder, float Offset)? SplitOffset(Sx x)
    {
        var terms = Terms(x);
        var offset = terms.Where(t => t.Term.IsConst).Sum(t => t.Sign * t.Term.Float);
        var rest = terms.Where(t => !t.Term.IsConst).ToList();
        if (rest.Count != 1 || rest[0].Sign < 0) return null;
        return (rest[0].Term, offset);
    }

    private static (Sx Factor, Sx Angle, bool Cosine)? TrigProduct(Sx term)
    {
        if (!term.Is("mul") || term.Args.Length != 2) return null;
        for (var i = 0; i < 2; i++)
        {
            var t = term.Args[i];
            if (t.Is("sin") || t.Is("cos")) return (term.Args[1 - i], t.Args[0], t.Is("cos"));
        }
        return null;
    }

    private Value? Rotation(Sx x, Sx y)
    {
        (float Center, Sx? Cos, Sx? Sin, float CosSign, float SinSign, Sx? Angle)? Read(Sx lane)
        {
            var terms = Terms(lane);
            var center = terms.Where(t => t.Term.IsConst).Sum(t => t.Sign * t.Term.Float);
            var rest = terms.Where(t => !t.Term.IsConst).ToList();
            if (rest.Count != 2) return null;
            Sx? cos = null, sin = null, angle = null;
            float cosSign = 0, sinSign = 0;
            foreach (var (sign, term) in rest)
            {
                if (TrigProduct(term) is not { } trig) return null;
                if (angle != null && trig.Angle != angle) return null;
                angle = trig.Angle;
                if (trig.Cosine) { if (cos != null) return null; cos = trig.Factor; cosSign = sign; }
                else { if (sin != null) return null; sin = trig.Factor; sinSign = sign; }
            }
            return cos == null || sin == null ? null : (center, cos, sin, cosSign, sinSign, angle);
        }

        if (Read(x) is not { } rx || Read(y) is not { } ry || rx.Angle != ry.Angle) return null;
        if (rx.CosSign != 1 || rx.SinSign != -1 || ry.CosSign != 1 || ry.SinSign != 1) return null;
        if (rx.Cos != ry.Sin || rx.Sin != ry.Cos) return null;
        if (SplitOffset(rx.Cos!) is not { } u || SplitOffset(rx.Sin!) is not { } v) return null;
        if (MathF.Abs(u.Offset + rx.Center) > 1e-5f || MathF.Abs(v.Offset + ry.Center) > 1e-5f) return null;

        var angle = rx.Angle!;
        float speed = 1;
        Sx? time = angle;
        var angleTerms = angle.Is("mul") && angle.Args.Length == 2 ? angle.Args : null;
        if (angleTerms != null && angleTerms.FirstOrDefault(a => a.IsConst) is { } k && angleTerms.First(a => a != k) is var t && t.IsLeaf(MaterialShaderBinder.ViewCategory) && t.Label == "View.GameTime")
        {
            speed = k.Float;
            time = null;
        }
        else if (angle.IsLeaf(MaterialShaderBinder.ViewCategory) && angle.Label == "View.GameTime")
            time = null;

        var coordinates = new[] { u.Remainder, v.Remainder };
        var key = $"rot:{u.Remainder.Id}:{v.Remainder.Id}:{angle.Id}:{F(rx.Center)}:{F(ry.Center)}";
        return Keyed(key, () =>
        {
            var e = Create("Rotator");
            e.Properties["CenterX"] = rx.Center;
            e.Properties["CenterY"] = ry.Center;
            e.Properties["Speed"] = speed;
            if (!IsDefaultUv(coordinates)) Connect(e, "Coordinate", Lanes(coordinates));
            if (time != null) Connect(e, "Time", Scalar(time));
            return Out(e, 0, 2);
        });
    }

    private Value? Panning(Sx[] lanes)
    {
        var bases = new Sx[lanes.Length];
        var speeds = new float[lanes.Length];
        var moving = false;
        for (var i = 0; i < lanes.Length; i++)
        {
            var terms = Terms(lanes[i]);
            var timed = terms.Where(t => t.Term.Is("mul") && t.Term.Args.Length == 2 && t.Term.Args.Any(a => a.IsConst) && t.Term.Args.Any(a => a.IsLeaf(MaterialShaderBinder.ViewCategory) && a.Label == "View.GameTime")).ToList();
            if (timed.Count > 1) return null;
            if (timed.Count == 1)
            {
                speeds[i] = timed[0].Sign * timed[0].Term.Args.First(a => a.IsConst).Float;
                moving = true;
            }
            var rest = terms.Where(t => timed.Count == 0 || t != timed[0]).ToList();
            if (rest.Count == 0) return null;
            Sx acc = rest[0].Sign < 0 ? _f.Op("neg", rest[0].Term) : rest[0].Term;
            for (var r = 1; r < rest.Count; r++) acc = _f.Op("add", acc, rest[r].Sign < 0 ? _f.Op("neg", rest[r].Term) : rest[r].Term);
            bases[i] = acc;
        }
        if (!moving || bases.Any(b => ContainsGameTime(b))) return null;

        var key = $"pan:{string.Join(",", bases.Select(b => b.Id))}:{string.Join(",", speeds.Select(F))}";
        return Keyed(key, () =>
        {
            var e = Create("Panner");
            e.Properties["SpeedX"] = speeds[0];
            e.Properties["SpeedY"] = speeds[1];
            if (!IsDefaultUv(bases)) Connect(e, "Coordinate", Lanes(bases));
            return Out(e, 0, 2);
        });
    }

    private static bool ContainsGameTime(Sx root)
    {
        var stack = new Stack<Sx>();
        var seen = new HashSet<int>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (n.IsLeaf(MaterialShaderBinder.ViewCategory) && n.Label == "View.GameTime") return true;
            foreach (var a in n.Args) stack.Push(a);
        }
        return false;
    }

    private static bool IsDefaultUv(Sx[] coords) =>
        coords.Length == 2 && coords[0].Kind == SxKind.Leaf && coords[0].Label == "TEXCOORD0.x" && coords[1].Kind == SxKind.Leaf && coords[1].Label == "TEXCOORD0.y";

    /* A Scene Texture node read at a buffer UV: the node takes a viewport UV and moves it into the buffer
     * itself, so the buffer UV is moved back first. Its first channel is the value. */
    private Value SceneTextureAt(string id, Value bufferUv)
    {
        var viewportUv = Custom("return (A * View.BufferSizeAndInvSize.xy - View.ViewRectMin.xy) * View.ViewSizeAndInvSize.zw;", "Buffer to Viewport UV", 2, bufferUv);
        var e = Create("SceneTexture");
        e.Properties["SceneTextureId"] = $"ESceneTextureId::{id}";
        Connect(e, "Coordinates", viewportUv);
        return Mask(Out(e, 0, 4), 0);
    }

    private SortedSet<int>? _depthRegisters;

    /* Every unnamed scene texture the shader samples at level 0 */
    private SortedSet<int> DepthRegisters()
    {
        if (_depthRegisters != null) return _depthRegisters;
        _depthRegisters = [];
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>((_pins.Raw?.Outputs.Values ?? Enumerable.Empty<Sx>()));
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (n.Kind == SxKind.Sample && n.Op.StartsWith("sample_l") && n.Label is { } l
                && System.Text.RegularExpressions.Regex.Match(l, @"^SceneTexturesStruct\.r(\d+)$") is { Success: true } m)
                _depthRegisters.Add(int.Parse(m.Groups[1].Value));
            foreach (var a in n.Args) stack.Push(a);
        }
        if (_depthRegisters.Count == 0) _depthRegisters.Add(0);
        return _depthRegisters;
    }

    /* The scene textures the material's shaders read (ESceneTextureId bits), from its compiled output */
    private uint UsedSceneTextures => (MaterialShaderAnalyzer.FindResource(_material)?.LoadedShaderMap?.Content as FMaterialShaderMapContent)?.MaterialCompilationOutput?.UsedSceneTextures ?? 0;

    private Value EngineSample(Sx x)
    {
        var label = x.Label ?? $"t{x.A}";
        var channel = "xyzw"[x.C & 3];
        var op = x.Op.Split("_o")[0];

        /* EyeAdaptationLookup(): the exposure, element 0's x, of whichever pass buffer carries it.
         * The buffer itself only exists in some passes, so the node is used rather than the read. */
        if (op == "ld_structured" && label.EndsWith(".EyeAdaptationBuffer") && channel == 'x' && x.Args is [{ IsConst: true, Bits: 0 }, ..])
            return Keyed("eyeadaptation", () => Out(Create("EyeAdaptation")));

        /* Typed buffers (Buffer<float4>) load by a single index; the instruction repeats it */
        if (op == "ld" && label is "View.WaterData" or "View.WaterIndirection" && x.Args.Length > 0)
            return Custom($"return {label}.Load(asint(A)).{channel};", label, 1, [Scalar(x.Args[0])]);

        /* A post-process pass's scene colour input: Scene Texture: PostProcessInput0, its Color output */
        if (label == MaterialLegacy.PostProcessInput0 && op == "sample" && x.Args.Length >= 2)
        {
            var coordinates = x.Args.Take(2).ToArray();
            var node = Keyed($"scenetex:14:{string.Join(",", coordinates.Select(a => a.Id))}", () =>
            {
                var e = Create("SceneTexture");
                e.Properties["SceneTextureId"] = "ESceneTextureId::PPI_PostProcessInput0";
                if (!IsDefaultUv(coordinates)) Connect(e, "Coordinates", Lanes(coordinates));
                return Out(e, 0, 4);
            });
            return Mask(node, x.C & 3);
        }

        /* A post-process pass's scene textures whose names the shader doesn't keep (SceneTexturesStruct.rN),
         * told apart by the scene textures the material is compiled to use: a uint load of the green
         * channel is the custom stencil (STENCIL_COMPONENT_SWIZZLE), and a level-0 sample a depth, the
         * scene's or the custom one. With both depths used, the scene's is declared, and bound, first. */
        if (IsPostProcessDomain && System.Text.RegularExpressions.Regex.IsMatch(label, @"^SceneTexturesStruct\.r\d+$") && x.Args.Length >= 2)
        {
            var coords = x.Args.Select(Scalar).ToArray();
            var used = UsedSceneTextures;
            if (op == "ld" && channel == 'y')
            {
                /* Load(int3(x, y, mip)) of the stencil: the pixel's centre, as a buffer UV */
                var pixelUv = Custom("return (float2(asint(A), asint(B)) + 0.5) * View.BufferSizeAndInvSize.zw;", "Pixel to Buffer UV", 2, coords[0], coords[1]);
                var stencil = SceneTextureAt("PPI_CustomStencil", pixelUv);
                /* the shader converts the loaded uint itself (utof), so its bits are handed on */
                return Custom("return asfloat((uint) A);", "Stencil bits", 1, stencil);
            }
            if (op == "sample_l")
            {
                var scene = (used & (1u << 1)) != 0;
                var custom = (used & (1u << 13)) != 0;
                if (scene && custom)
                    custom = int.Parse(label[(label.LastIndexOf('r') + 1)..]) > DepthRegisters().Min();
                var bufferUv = Custom("return float2(A, B);", "Buffer UV", 2, coords[0], coords[1]);
                var depth = SceneTextureAt(custom || !scene ? "PPI_CustomDepth" : "PPI_SceneDepth", bufferUv);
                /* the node gives the linear depth; the shader read the device depth and converts it itself */
                return Custom("return ConvertToDeviceZ(A);", "ConvertToDeviceZ", 1, depth);
            }
        }

        if (IsEngineTexture(label)) return Constant(0);

        var samplerLabel = _pins.Binder.SamplerLabel(x.B);
        var args = x.Args.Select(Scalar).ToArray();
        string code = op switch
        {
            "sample" when args.Length >= 2 && samplerLabel != null => $"return {label}.Sample({samplerLabel}, {Vec(args.Length)}).{channel};",
            "sample_l" when samplerLabel != null => $"return {label}.SampleLevel({samplerLabel}, {Vec(args.Length - 1)}, {(char) ('A' + args.Length - 1)}).{channel};",
            "sample_b" when samplerLabel != null => $"return {label}.SampleBias({samplerLabel}, {Vec(args.Length - 1)}, {(char) ('A' + args.Length - 1)}).{channel};",
            "ld" => $"return asfloat(asuint({label}.Load({IntVec(args.Length)}).{channel}));",
            "ld_structured" => $"return {label}[asuint(A)].{channel};",
            _ => "return 0;"
        };
        if (code == "return 0;") Warnings.Add($"engine resource {label} ({x.Op}) emitted as 0");
        return Custom(code, label, 1, args);
    }

    private static string Vec(int count) => count switch
    {
        1 => "A",
        2 => "float2(A, B)",
        3 => "float3(A, B, C)",
        _ => "float4(A, B, C, D)"
    };

    private static string IntVec(int count) => count switch
    {
        1 => "asint(A)",
        2 => "int2(asint(A), asint(B))",
        3 => "int3(asint(A), asint(B), asint(C))",
        _ => "int4(asint(A), asint(B), asint(C), asint(D))"
    };

    private static Sx[]? Normalized(Sx[] lanes)
    {
        if (lanes.Length < 2 || !lanes.All(l => l.Is("mul") && l.Args.Length == 2)) return null;
        var result = new Sx[lanes.Length];
        Sx? scale = null;
        for (var i = 0; i < lanes.Length; i++)
        {
            var r = lanes[i].Args.FirstOrDefault(a => a.Is("rsq") && a.Args[0].Is("dot"));
            if (r == null || (scale != null && r != scale)) return null;
            scale = r;
            result[i] = lanes[i].Args[0] == r ? lanes[i].Args[1] : lanes[i].Args[0];
        }
        var dot = scale!.Args[0].Args;
        if (dot.Length != lanes.Length * 2) return null;
        for (var i = 0; i < lanes.Length; i++)
            if (dot[i] != result[i] || dot[lanes.Length + i] != result[i]) return null;
        return result;
    }

    private Value Lanes(Sx[] lanes)
    {
        if (lanes.Length == 1) return Scalar(lanes[0]);
        var key = string.Join(",", lanes.Select(l => l.Id));
        if (_laneMemo.TryGetValue(key, out var v)) return v;
        v = FunctionLanes(lanes) ?? EmitLanes(lanes);
        _laneMemo[key] = v;
        return v;
    }

    private static readonly HashSet<string> ElementWise =
        ["add", "mul", "div", "min", "max", "saturate", "abs", "frc", "round_ni", "round_pi", "round_ne", "round_z", "sqrt", "rsq", "rcp", "exp", "log", "sin", "cos", "neg"];

    private Value EmitLanes(Sx[] lanes)
    {
        var n = lanes.Length;
        if (lanes.All(l => l.IsConst)) return ConstantVector(lanes.Select(l => l.Float).ToArray());
        if (lanes.All(l => l == lanes[0])) return Scalar(lanes[0]);
        if (lanes.Any(l => _nativeRoots.ContainsKey(l.Id))) return NativeLanes(lanes) ?? Append(lanes.Select(Scalar).ToArray());
        if (Normalized(lanes) is { } normalized) return Unary("Normalize", Lanes(normalized), "VectorInput");
        if (n == 2 && Rotation(lanes[0], lanes[1]) is { } rotator) return rotator;
        if (n == 2 && Panning(lanes) is { } panner) return panner;
        if (lanes.All(l => l.IsLeaf(EngineCategory) && l.Label == lanes[0].Label && l.B == lanes[0].B) && lanes.Select((l, i) => l.A == i).All(b => b) && lanes[0].Label is "WorldPosition" or "TranslatedWorldPosition" or "CameraPosition")
            return MaskRange(Scalar(lanes[0]).Source!, n);

        var scalars = lanes.Select(l => NormalMapComponent(l) ?? (l.Kind is SxKind.Leaf or SxKind.Sample ? Scalar(l) : null)).ToArray();
        if (scalars.All(s => s?.Source != null) && scalars.All(s => s!.Source == scalars[0]!.Source))
        {
            var source = scalars[0]!.Source!;
            if (scalars.Select((s, i) => s!.Component == i).All(b => b))
                return source.Components == n ? source : MaskRange(source, n);
        }

        if (lanes.Select(LerpOf).ToArray() is var lerps && lerps.All(l => l != null))
            return LerpNode(Lanes(lerps.Select(l => l!.Value.A).ToArray()), Lanes(lerps.Select(l => l!.Value.B).ToArray()), Lanes(lerps.Select(l => l!.Value.T).ToArray()));

        if (lanes.All(l => l.Kind == SxKind.Op && l.Op == lanes[0].Op && l.Args.Length == lanes[0].Args.Length) && ElementWise.Contains(lanes[0].Op))
        {
            var arity = lanes[0].Args.Length;
            var aligned = lanes.Select(l => l.Args.ToArray()).ToArray();
            if (arity == 2 && SxFactory.Commutative.Contains(lanes[0].Op))
                for (var i = 1; i < n; i++)
                    if (Signature(aligned[i][0]) != Signature(aligned[0][0]) && Signature(aligned[i][1]) == Signature(aligned[0][0]))
                        (aligned[i][0], aligned[i][1]) = (aligned[i][1], aligned[i][0]);

            var argValues = Enumerable.Range(0, arity).Select(a => Lanes(aligned.Select(l => l[a]).ToArray())).ToArray();
            if (argValues.All(a => a.Components == 1 || a.Components == n))
            {
                var op = lanes[0].Op;
                var first = argValues[0];
                switch (op)
                {
                    case "add":
                        if (aligned.All(l => l[1].Is("neg")))
                            return Binary("Subtract", first, Lanes(aligned.Select(l => l[1].Args[0]).ToArray()));
                        return Binary("Add", first, argValues[1]);
                    case "mul": return Binary("Multiply", first, argValues[1]);
                    case "div": return Binary("Divide", first, argValues[1]);
                    case "min": return Binary("Min", first, argValues[1]);
                    case "max": return Binary("Max", first, argValues[1]);
                    case "neg": return Binary("Multiply", first, Constant(-1));
                    case "saturate": return Unary("Saturate", first);
                    case "abs": return Unary("Abs", first);
                    case "frc": return Unary("Frac", first);
                    case "round_ni": return Unary("Floor", first);
                    case "round_pi": return Unary("Ceil", first);
                    case "round_ne": return Unary("Round", first);
                    case "round_z": return Unary("Truncate", first);
                    case "sqrt": return Unary("SquareRoot", first);
                    case "rsq": return Binary("Divide", Constant(1), Unary("SquareRoot", first));
                    case "rcp": return Binary("Divide", Constant(1), first);
                    case "exp": return Exp2(first);
                    case "log": return Unary("Logarithm2", first, "X");
                    case "sin": return Unary("Sine", first, "Input", p => p["Period"] = 6.2831853f);
                    case "cos": return Unary("Cosine", first, "Input", p => p["Period"] = 6.2831853f);
                }
            }
        }

        if (lanes.All(l => l.Is("select") && l.Args[0] == lanes[0].Args[0]))
        {
            var t = Lanes(lanes.Select(l => l.Args[1]).ToArray());
            var e = Lanes(lanes.Select(l => l.Args[2]).ToArray());
            return SelectValue(lanes[0].Args[0], () => t, () => e, n);
        }

        return AppendGrouped(lanes.Select(Scalar).ToArray());
    }

    /* Lanes picked one at a time out of the same vector, in channel order, are one mask of all of
     * them: (P.x, P.y, t) is Append(Mask RG, t) in the graph it came from, not Append(Append(Mask R,
     * Mask G), t). A mask always hands its channels back in RGBA order, so only rising runs qualify. */
    private Value AppendGrouped(Value[] parts)
    {
        static bool SameSource(Value a, Value b) => a.Source != null && b.Source != null && a.Source.Node == b.Source.Node && a.Source.Output == b.Source.Output;

        var groups = new List<Value>();
        for (var i = 0; i < parts.Length;)
        {
            var part = parts[i];
            if (part.Source != null && part.Component >= 0)
            {
                var channels = new List<int> { part.Component };
                var j = i + 1;
                while (j < parts.Length && SameSource(parts[j], part) && parts[j].Component > channels[^1])
                    channels.Add(parts[j++].Component);
                if (channels.Count > 1)
                {
                    groups.Add(MaskChannels(part.Source, channels));
                    i = j;
                    continue;
                }
            }
            groups.Add(part);
            i++;
        }
        return groups.Count == 1 ? groups[0] : Append(groups.ToArray());
    }

    private Value MaskChannels(Value v, IReadOnlyList<int> channels)
    {
        if (channels.Select((c, i) => c == i).All(b => b)) return MaskRange(v, channels.Count);
        return Keyed($"mc:{v.Node}:{v.Output}:{string.Join(",", channels)}", () =>
        {
            var e = Create("ComponentMask");
            Connect(e, "Input", v);
            e.Properties["R"] = channels.Contains(0);
            e.Properties["G"] = channels.Contains(1);
            e.Properties["B"] = channels.Contains(2);
            e.Properties["A"] = channels.Contains(3);
            return Out(e, 0, channels.Count);
        });
    }

    private string Signature(Sx x) => x.Kind switch
    {
        SxKind.Const => "const",
        SxKind.Leaf => "leaf:" + x.Op + ":" + (x.Op == MaterialShaderBinder.MaterialCategory && _buffer.TryGetValue(x.A, out var e) ? e.Node.GetHashCode().ToString() : (x.Label ?? "").Split('.')[0]),
        SxKind.Sample => $"sample:{x.A}:{string.Join(",", x.Args.Select(a => a.Id))}",
        _ => x.Kind + ":" + x.Op
    };

    private void Prune(List<string> roots, JObject pins)
    {
        var reachable = new HashSet<string>();
        var stack = new Stack<string>(roots);
        while (stack.Count > 0)
        {
            var name = stack.Pop();
            if (!reachable.Add(name)) continue;
            foreach (var input in _byName[name].Inputs) stack.Push(input);
        }
        _expressions.RemoveAll(e => !reachable.Contains(e.Name));
        foreach (var name in _byName.Keys.Where(n => !reachable.Contains(n)).ToList()) _byName.Remove(name);

        var index = _expressions.Select((e, i) => (e.Name, i)).ToDictionary(x => x.Name, x => x.i + 1);
        var prefix = $"'{_materialName}:";
        void Renumber(JToken token)
        {
            if (token is JObject o)
            {
                if (o["ObjectName"] is JValue { Type: JTokenType.String } on && o.ContainsKey("ObjectPath"))
                {
                    var text = (string) on!;
                    var at = text.IndexOf(prefix, StringComparison.Ordinal);
                    if (at >= 0 && index.TryGetValue(text[(at + prefix.Length)..].TrimEnd('\''), out var n))
                        o["ObjectPath"] = $"{_materialPath}.{n}";
                }
                foreach (var child in o.Properties()) Renumber(child.Value);
            }
            else if (token is JArray a)
                foreach (var child in a) Renumber(child);
        }
        foreach (var e in _expressions) Renumber(e.Properties);
        Renumber(pins);
    }

    private void Layout(List<string> roots)
    {
        var depth = new Dictionary<string, int>();
        var queue = new Queue<(string, int)>();
        foreach (var r in roots) queue.Enqueue((r, 1));
        while (queue.Count > 0)
        {
            var (name, d) = queue.Dequeue();
            if (depth.TryGetValue(name, out var existing) && existing >= d) continue;
            depth[name] = d;
            if (d > 200) continue;
            foreach (var input in _byName[name].Inputs.Distinct()) queue.Enqueue((input, d + 1));
        }

        /* Columns right to left, each as wide as its widest node plus a gap, so a column of
         * Multiplies sits as close to the next as it would in a hand-made graph */
        var columns = _expressions.GroupBy(e => depth.TryGetValue(e.Name, out var v) ? v : 1).OrderBy(g => g.Key).ToList();
        var consumers = new Dictionary<string, List<Expression>>();
        foreach (var e in _expressions)
            foreach (var input in e.Inputs.Distinct())
                (consumers.TryGetValue(input, out var list) ? list : consumers[input] = []).Add(e);

        var x = 0;
        foreach (var column in columns)
        {
            x -= NodeWidth(column) + 40;

            /* Each node wants to sit level with what it feeds; then they are pushed apart, in that
             * order, until none overlap. The first column has nothing placed to the right of it and
             * keeps the order its pins have on the material. */
            var wanted = column.Select((e, i) => (Node: e, Y: consumers.TryGetValue(e.Name, out var users) && users.Any(u => u.Properties["MaterialExpressionEditorY"] != null)
                    ? (int) users.Where(u => u.Properties["MaterialExpressionEditorY"] != null).Average(u => (int) u.Properties["MaterialExpressionEditorY"]!)
                    : i * 100))
                .OrderBy(w => w.Y).ToList();

            var bottom = int.MinValue;
            foreach (var (node, y) in wanted)
            {
                var top = bottom == int.MinValue ? y : Math.Max(y, bottom + 24);
                node.Properties["MaterialExpressionEditorX"] = x;
                node.Properties["MaterialExpressionEditorY"] = top;
                bottom = top + NodeHeight(node);
            }
        }
    }

    /* Roughly what the 4.x and 5.x material editors draw: a title sized to its text, a row per
     * input, and a preview square on the kinds that show one unasked */
    private static readonly HashSet<string> Previewed =
        ["Noise", "VertexNormalWS", "PixelNormalWS", "Constant3Vector", "Constant4Vector", "VectorParameter"];

    private static int NodeHeight(Expression e)
    {
        if (e.Type.Contains("TextureSample") || e.Type.Contains("TextureObject")) return 240;
        if (Previewed.Contains(e.Type)) return 140;
        if (e.Type.EndsWith("Parameter") || e.Type.StartsWith("Constant")) return 50;
        return 40 + 22 * Math.Max(1, e.Inputs.Distinct().Count());
    }

    private static int NodeWidth(IEnumerable<Expression> column) => column.Max(e =>
    {
        if (e.Type.Contains("TextureSample") || e.Type.Contains("TextureObject")) return 200;
        if (e.Type.EndsWith("Custom")) return 220;
        if (Previewed.Contains(e.Type)) return 140;
        var title = e.Properties["ParameterName"] is JValue { Type: JTokenType.String } name ? (string) name! : e.Type;
        return Math.Max(90, 7 * title.Length + 30);
    });
}
