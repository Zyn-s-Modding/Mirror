// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Shaders.Dxbc;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* Expressions the material compiler expands into engine code rather than a call: CameraVectorWS,
 * PixelNormalWS, PixelDepth, SceneDepth, DepthFade and Fresnel. Each one leaves the same few dozen
 * nodes behind in every material that uses it, written against view uniforms and interpolants.
 *
 * A node is folded back only when it equals the engine's formula for the expression (MaterialTemplate.ush,
 * Common.ush, SceneTexturesCommon.ush, and the expressions' own Compile) on every one of a set of random
 * draws of the leaves underneath it. Nothing is taken from the shape of the code alone. */
public sealed partial class MaterialGraphEmitter
{
    private enum NativeKind
    {
        CameraVector,
        PixelNormal,
        PixelDepth,
        SceneDepth,
        SceneColor,
        CustomDepth,
        CustomStencil,
        SceneTexture,
        ParticleMacroUV,
        DepthFade,
        Fresnel
    }

    private sealed class NativeRoot
    {
        public required NativeKind Kind;
        public int Lane;
        public Sx? First;
        public Sx? Second;
        public Sx[]? Normal;
        public Sx[]? Coordinates;
        public bool Negate;
        public string? Texture;
        public double Bias;
    }

    private const int NativeDraws = 24;
    private const double DepthFadeDelta = 0.00001;
    private const double FresnelSmallNumber = 0.0001;

    private readonly Dictionary<int, NativeRoot> _nativeRoots = new();
    private readonly Dictionary<int, Sx> _nativeNodes = new();

    private void FindNativeExpressions(IReadOnlyList<Sx> roots)
    {
        var nodes = new List<Sx>();
        var parents = new Dictionary<int, List<Sx>>();
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>(roots);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            nodes.Add(n);
            foreach (var a in n.Args)
            {
                if (!parents.TryGetValue(a.Id, out var list)) parents[a.Id] = list = [];
                if (!list.Contains(n)) list.Add(n);
                stack.Push(a);
            }
        }

        var leaves = new Dictionary<string, Sx>();
        foreach (var n in nodes.Where(n => n.Kind == SxKind.Leaf && n.Label != null))
        {
            var key = n.Op switch
            {
                "in" => n.Label,
                MaterialShaderBinder.ViewCategory => n.Label,
                MaterialShaderBinder.UniformCategory => n.Label,
                EngineCategory => $"{n.Label}:{n.B}:{n.A}",
                _ => null
            };
            if (key != null) leaves.TryAdd(key, n);
        }

        var values = Enumerable.Range(0, NativeDraws).Select(_ => new Dictionary<int, double>()).ToArray();
        double Of(Sx n, int d) => Evaluate(n, d, values[d], Expand);
        double? Leaf(string key, int d) => leaves.TryGetValue(key, out var leaf) ? Of(leaf, d) : null;

        bool Matches(Sx n, Func<int, double?> expected)
        {
            for (var d = 0; d < NativeDraws; d++)
            {
                if (expected(d) is not { } e || !double.IsFinite(e)) return false;
                var v = Of(n, d);
                if (!double.IsFinite(v) || !Close(v, e)) return false;
            }
            return true;
        }

        var reach = new Dictionary<int, HashSet<int>>();
        HashSet<int> Reach(Sx n)
        {
            if (reach.TryGetValue(n.Id, out var set)) return set;
            set = [n.Id];
            foreach (var a in Expand(n).Args) set.UnionWith(Reach(a));
            reach[n.Id] = set;
            return set;
        }
        bool Uses(Sx n, params string[] keys) => keys.All(k => leaves.TryGetValue(k, out var leaf) && Reach(n).Contains(leaf.Id));

        bool? Ortho(int d) => Leaf("View.ViewToClip[3][3]", d) is { } m ? m >= 1 : null;
        bool BothProjections() => Enumerable.Range(0, NativeDraws).Select(Ortho).Distinct().Count() == 2;

        double? FromDeviceZ(double z, int d)
        {
            if (Leaf("View.InvDeviceZToWorldZTransform.x", d) is not { } x || Leaf("View.InvDeviceZToWorldZTransform.y", d) is not { } y ||
                Leaf("View.InvDeviceZToWorldZTransform.z", d) is not { } zz || Leaf("View.InvDeviceZToWorldZTransform.w", d) is not { } w) return null;
            return z * x + y + 1.0 / (z * zz - w);
        }

        double? CameraVector(int k, int d)
        {
            if (Ortho(d) is not { } ortho) return null;
            if (ortho) return Leaf($"View.ViewForward.{"xyz"[k]}", d) is { } f ? -f : null;
            var p = new double[3];
            for (var i = 0; i < 3; i++)
            {
                if (Leaf($"TranslatedWorldPosition:0:{i}", d) is not { } v) return null;
                p[i] = -v;
            }
            return p[k] / Math.Sqrt(p[0] * p[0] + p[1] * p[1] + p[2] * p[2]);
        }

        var normalPin = _pins.Pins.TryGetValue("Normal", out var pin) && pin.Length >= 3 ? pin.Take(3).Select(Clean).ToArray() : null;
        double? PixelNormal(int k, int d)
        {
            var n = normalPin?.Select(x => Of(x, d)).ToArray() ?? [0, 0, 1];
            var t = new double[3];
            var v = new double[3];
            for (var i = 0; i < 3; i++)
            {
                if (Leaf($"TEXCOORD10.{"xyz"[i]}", d) is not { } ti || Leaf($"TEXCOORD11.{"xyz"[i]}", d) is not { } ni) return null;
                t[i] = ti;
                v[i] = ni;
            }
            if (Leaf("TEXCOORD11.w", d) is not { } sign) return null;
            var b = new[] { (v[1] * t[2] - v[2] * t[1]) * sign, (v[2] * t[0] - v[0] * t[2]) * sign, (v[0] * t[1] - v[1] * t[0]) * sign };
            var w = Enumerable.Range(0, 3).Select(i => n[0] * t[i] + n[1] * b[i] + n[2] * v[i]).ToArray();
            return w[k] / Math.Sqrt(w[0] * w[0] + w[1] * w[1] + w[2] * w[2]);
        }

        double? PixelDepth(int d)
        {
            if (Ortho(d) is not { } ortho || Leaf("SV_Position.w", d) is not { } w) return null;
            if (!ortho) return w;
            return Leaf("SV_Position.z", d) is { } z ? FromDeviceZ(z * w, d) : null;
        }

        var ops = nodes.Where(n => n.Kind == SxKind.Op).ToList();

        Sx?[] cameraLanes = new Sx?[3];
        Sx?[] normalLanes = new Sx?[3];
        if (BothProjections())
        {
            for (var k = 0; k < 3; k++)
            {
                var lane = k;
                foreach (var n in ops.Where(n => Uses(n, "View.ViewToClip[3][3]", $"View.ViewForward.{"xyz"[lane]}")))
                {
                    if (!Matches(n, d => CameraVector(lane, d))) continue;
                    _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.CameraVector, Lane = lane };
                    cameraLanes[lane] ??= n;
                }
            }

            foreach (var n in ops.Where(n => Uses(n, "View.ViewToClip[3][3]", "SV_Position.w")))
                if (!_nativeRoots.ContainsKey(n.Id) && Matches(n, PixelDepth))
                    _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.PixelDepth };
        }
        else if (_pins.Profile.PixelDepthIsPositionW && leaves.TryGetValue("SV_Position.w", out var positionW))
            _nativeRoots[positionW.Id] = new NativeRoot { Kind = NativeKind.PixelDepth };

        for (var k = 0; k < 3; k++)
        {
            var lane = k;
            foreach (var n in ops.Where(n => Uses(n, $"TEXCOORD10.{"xyz"[lane]}", $"TEXCOORD11.{"xyz"[lane]}")))
            {
                if (_nativeRoots.ContainsKey(n.Id) || !Matches(n, d => PixelNormal(lane, d))) continue;
                _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.PixelNormal, Lane = lane };
                normalLanes[lane] ??= n;
            }
        }

        double? U(int d) => Leaf("SV_Position.x", d) is { } x && Leaf("View.ViewRectMin.x", d) is { } min && Leaf("View.ViewSizeAndInvSize.z", d) is { } inv &&
            Leaf("View.ScreenPositionScaleBias.x", d) is { } scale && Leaf("View.ScreenPositionScaleBias.w", d) is { } bias
            ? ((x - min) * inv - 0.5) * 2 * scale + bias : null;
        double? V(int d) => Leaf("SV_Position.y", d) is { } y && Leaf("View.ViewRectMin.y", d) is { } min && Leaf("View.ViewSizeAndInvSize.w", d) is { } inv &&
            Leaf("View.ScreenPositionScaleBias.y", d) is { } scale && Leaf("View.ScreenPositionScaleBias.z", d) is { } bias
            ? ((y - min) * inv - 0.5) * -2 * scale + bias : null;
        bool Same(Sx a, Sx b) => a.Id == b.Id || Matches(a, d => Of(b, d));
        Sx[]? Coordinates(Sx u, Sx v) => Matches(u, U) && Matches(v, V) ? null : [u, v];

        bool IsSample(Sx n, string label) => n.Kind == SxKind.Sample && n.Label == label && n.Op is "sample" or "sample_l" && n.Args.Length >= 2;

        foreach (var sample in nodes.Where(n => IsSample(n, "TranslucentBasePass.SceneTextures.SceneDepthTexture") && (n.C & 3) == 0))
        {
            var coordinates = Coordinates(sample.Args[0], sample.Args[1]);
            if (coordinates != null && !_pins.IsLegacy) continue;
            foreach (var n in ops.Where(n => Reach(n).Contains(sample.Id)))
                if (!_nativeRoots.ContainsKey(n.Id) && Matches(n, d => FromDeviceZ(Of(sample, d), d)))
                    _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.SceneDepth, Coordinates = coordinates };
        }

        if (_pins.IsLegacy)
        {
            foreach (var sample in nodes.Where(n => IsSample(n, "TranslucentBasePass.SceneTextures.CustomDepthTexture") && (n.C & 3) == 0))
            {
                var coordinates = Coordinates(sample.Args[0], sample.Args[1]);
                foreach (var n in ops.Where(n => Reach(n).Contains(sample.Id)))
                    if (!_nativeRoots.ContainsKey(n.Id) && Matches(n, d => FromDeviceZ(Of(sample, d), d)))
                        _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.CustomDepth, Coordinates = coordinates };
            }

            foreach (var n in ops.Where(n => n.Is("mul") && n.Args.Length == 2 && n.Args.Any(a => a.IsConst && Close(a.Float, 10))))
            {
                var factors = new List<Sx>();
                var negate = false;
                void Flatten(Sx x)
                {
                    if (x.Is("neg"))
                    {
                        negate = !negate;
                        Flatten(x.Args[0]);
                    }
                    else if (x.Is("mul") && x.Args.Length == 2)
                    {
                        Flatten(x.Args[0]);
                        Flatten(x.Args[1]);
                    }
                    else factors.Add(x);
                }
                Flatten(n.Args.First(a => !(a.IsConst && Close(a.Float, 10))));
                if (factors.Count != 4 || !factors.All(f => IsSample(f, "TranslucentBasePass.SceneColorCopyTexture") && (f.C & 3) == (factors[0].C & 3) && (f.C & 3) < 3)) continue;
                var first = factors[0];
                if (!factors.All(f => Same(f.Args[0], first.Args[0]) && Same(f.Args[1], first.Args[1]))) continue;
                _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.SceneColor, Lane = first.C & 3, Coordinates = Coordinates(first.Args[0], first.Args[1]), Negate = negate };
            }

            Sx? BufferUv(Sx index, string size)
            {
                if (!index.Is("ftoi") || !index.Args[0].Is("round_z") || index.Args[0].Args[0] is not { } scaled || !scaled.Is("mul") || scaled.Args.Length != 2) return null;
                var bound = scaled.Args.FirstOrDefault(a => a.IsLeaf(MaterialShaderBinder.ViewCategory) && a.Label == size);
                return bound == null ? null : scaled.Args.First(a => a != bound);
            }

            foreach (var load in nodes.Where(n => n.Kind == SxKind.Sample && n.Op == "ld" && n.Label is "TranslucentBasePass.SceneTextures.CustomStencilTexture" or "SceneTextures.SceneStencilTexture" && (n.C & 3) == 1 && n.Args.Length >= 2))
            {
                if (BufferUv(load.Args[0], "View.BufferSizeAndInvSize.x") is not { } u || BufferUv(load.Args[1], "View.BufferSizeAndInvSize.y") is not { } v) continue;
                var coordinates = Coordinates(u, v);
                foreach (var n in ops.Where(n => n.Is("utof") && n.Args[0] == load))
                    _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.CustomStencil, Coordinates = coordinates };
            }
        }

        if (_pins.IsLegacy)
        {
            Sx? GBuffer(Sx n, char texture, int lane) => IsSample(n, $"GBuffers.GBuffer{texture}Texture") && (n.C & 3) == lane ? n : null;
            void Scene(Sx n, string id, int lane, Sx sample)
            {
                if (!_nativeRoots.ContainsKey(n.Id))
                    _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.SceneTexture, Texture = id, Lane = lane, Coordinates = Coordinates(sample.Args[0], sample.Args[1]) };
            }
            bool IsConst(Sx n, double value) => n.IsConst && Close(n.Float, value);
            Sx? BaseColor(Sx n, int lane)
            {
                if (!n.Is("select") || n.Args.Length != 3 || !IsConst(n.Args[1], 1) || GBuffer(n.Args[2], 'C', lane) is not { } c) return null;
                var test = n.Args[0];
                if (!test.Is("ieq") || !test.Args.Any(a => a.IsConst) || !nodes.Any(b => GBuffer(b, 'B', 3) != null && Reach(test).Contains(b.Id))) return null;
                return c;
            }

            for (var lane = 0; lane < 3; lane++)
            {
                foreach (var n in ops.Where(n => n.Is("add") && n.Args.Length == 2))
                {
                    var scaled = n.Args.FirstOrDefault(a => a.Is("mul") && a.Args.Length == 2 && a.Args.Any(b => IsConst(b, 2)));
                    if (scaled != null && n.Args.Any(a => IsConst(a, -1)) && scaled.Args.Select(b => GBuffer(b, 'A', lane)).FirstOrDefault(b => b != null) is { } normal)
                        Scene(n, "PPI_WorldNormal", lane, normal);
                    foreach (var selected in n.Args)
                    {
                        if (BaseColor(selected, lane) is not { } color) continue;
                        var other = n.Args.First(a => a != selected);
                        if (!other.Is("mul") || other.Args.Length != 2 || !other.Args.Any(a => a.Is("neg") && a.Args[0] == selected)) continue;
                        if (other.Args.FirstOrDefault(a => GBuffer(a, 'B', 0) != null) is null) continue;
                        Scene(n, "PPI_DiffuseColor", lane, color);
                    }
                }
                foreach (var n in ops)
                    if (BaseColor(n, lane) is { } color) Scene(n, "PPI_BaseColor", lane, color);
                foreach (var n in nodes)
                    if (GBuffer(n, 'C', lane) != null) Scene(n, "PPI_StoredBaseColor", lane, n);
            }
            foreach (var n in nodes)
            {
                if (GBuffer(n, 'B', 0) != null) Scene(n, "PPI_Metallic", 0, n);
                if (GBuffer(n, 'B', 1) != null) Scene(n, "PPI_Specular", 0, n);
                if (GBuffer(n, 'B', 2) != null) Scene(n, "PPI_Roughness", 0, n);
            }
        }

        double? Screen(int k, int d)
        {
            var axis = "xy"[k];
            if (Leaf($"SV_Position.{axis}", d) is not { } p || Leaf($"View.ViewRectMin.{axis}", d) is not { } min || Leaf($"View.ViewSizeAndInvSize.{"zw"[k]}", d) is not { } inv) return null;
            return ((p - min) * inv - 0.5) * (k == 0 ? 2 : -2);
        }
        double? MacroUV(int k, int d)
        {
            if (Screen(k, d) is not { } screen || Leaf($"SpriteVF.MacroUVParameters.{"xy"[k]}", d) is not { } center || Leaf($"SpriteVF.MacroUVParameters.{"zw"[k]}", d) is not { } scale) return null;
            return (screen - center) * scale;
        }
        for (var k = 0; k < 2; k++)
        {
            if (!leaves.ContainsKey($"SpriteVF.MacroUVParameters.{"zw"[k]}")) continue;
            var lane = k;
            foreach (var core in ops.Where(n => n.Is("mul") && Uses(n, $"SpriteVF.MacroUVParameters.{"zw"[lane]}") && !_nativeRoots.ContainsKey(n.Id) && Matches(n, d => MacroUV(lane, d))))
            {
                var wrapped = false;
                foreach (var parent in parents.GetValueOrDefault(core.Id) ?? [])
                {
                    if (!parent.Is("add") || parent.Args.Length != 2) continue;
                    var other = parent.Args[0] == core ? parent.Args[1] : parent.Args[0];
                    if (other.IsConst && Close(other.Float, 0.5))
                    {
                        _nativeRoots[parent.Id] = new NativeRoot { Kind = NativeKind.ParticleMacroUV, Lane = lane };
                        wrapped = true;
                        continue;
                    }
                    foreach (var grand in parents.GetValueOrDefault(parent.Id) ?? [])
                    {
                        if (!grand.Is("add") || grand.Args.Length != 2 || !grand.Args.Contains(parent) || grand.Args.First(a => a != parent) is not { IsConst: true } half || !Close(half.Float, 0.5)) continue;
                        _nativeRoots[grand.Id] = new NativeRoot { Kind = NativeKind.ParticleMacroUV, Lane = lane, Second = other };
                        wrapped = true;
                    }
                }
                if (!wrapped) _nativeRoots[core.Id] = new NativeRoot { Kind = NativeKind.ParticleMacroUV, Lane = lane, Bias = -0.5 };
            }
        }

        var sceneDepths = _nativeRoots.Where(r => r.Value.Kind == NativeKind.SceneDepth).Select(r => r.Key).ToHashSet();
        var pixelDepths = _nativeRoots.Where(r => r.Value.Kind == NativeKind.PixelDepth).Select(r => r.Key).ToHashSet();
        if (sceneDepths.Count > 0 && pixelDepths.Count > 0)
        {
            var scene = nodes.First(n => sceneDepths.Contains(n.Id));
            var pixel = nodes.First(n => pixelDepths.Contains(n.Id));
            foreach (var n in ops.Where(n => n.Is("saturate") && Reach(n).Overlaps(sceneDepths) && Reach(n).Overlaps(pixelDepths)))
            {
                var faded = false;
                foreach (var distance in Find(n, 4, x => x.Is("max") && x.Args.Length == 2 && x.Args.Any(a => a.IsConst && Close(a.Float, DepthFadeDelta)))
                             .Select(x => x.Args.First(a => !(a.IsConst && Close(a.Float, DepthFadeDelta)))).Distinct())
                {
                    if (!Matches(n, d => Math.Clamp((Of(scene, d) - Of(pixel, d)) / Math.Max(Of(distance, d), DepthFadeDelta), 0, 1))) continue;
                    var root = n;
                    Sx? opacity = null;
                    if (parents.TryGetValue(n.Id, out var above) && above.Count == 1 && above[0].Is("mul") && above[0].Args.Length == 2 && above[0].Args.Count(a => a == n) == 1)
                    {
                        root = above[0];
                        opacity = root.Args.First(a => a != n);
                    }
                    _nativeRoots[root.Id] = new NativeRoot { Kind = NativeKind.DepthFade, First = distance, Second = opacity };
                    faded = true;
                    break;
                }
                if (faded) continue;
                if (n.Args[0] is not { } scaled || !scaled.Is("mul") || scaled.Args.Length != 2 || scaled.Args.FirstOrDefault(a => a.IsConst && a.Float > 0) is not { } reciprocal) continue;
                if (!Matches(n, d => Math.Clamp((Of(scene, d) - Of(pixel, d)) * reciprocal.Float, 0, 1))) continue;
                var fadeRoot = n;
                Sx? fadeOpacity = null;
                if (parents.TryGetValue(n.Id, out var fadeAbove) && fadeAbove.Count == 1 && fadeAbove[0].Is("mul") && fadeAbove[0].Args.Length == 2 && fadeAbove[0].Args.Count(a => a == n) == 1)
                {
                    fadeRoot = fadeAbove[0];
                    fadeOpacity = fadeRoot.Args.First(a => a != n);
                }
                _nativeRoots[fadeRoot.Id] = new NativeRoot { Kind = NativeKind.DepthFade, First = _f.Float(1 / reciprocal.Float), Second = fadeOpacity };
            }
        }

        if (cameraLanes.All(l => l != null))
        {
            foreach (var n in ops.Where(n => n.Is("exp") && n.Args.Length == 1 && n.Args[0].Is("mul") && n.Args[0].Args.Length == 2 && n.Args[0].Args.Count(a => a.Is("log")) == 1))
            {
                var exponent = n.Args[0].Args.First(a => !a.Is("log"));
                foreach (var dot in Find(n, 10, x => x.Is("dot") && x.Args.Length == 6))
                {
                    Sx[]? normal = null;
                    for (var half = 0; half < 2 && normal == null; half++)
                        if (Enumerable.Range(0, 3).All(i => dot.Args[half * 3 + i] == cameraLanes[i]))
                            normal = dot.Args.Skip((1 - half) * 3).Take(3).ToArray();
                    if (normal == null) continue;
                    var normalArgs = normal;
                    double Fresnel(int d)
                    {
                        var cosine = Enumerable.Range(0, 3).Sum(i => Of(cameraLanes[i]!, d) * Of(normalArgs[i], d));
                        return Math.Pow(Math.Max(Math.Abs(1 - Math.Max(0, cosine)), FresnelSmallNumber), Of(exponent, d));
                    }
                    if (!Matches(n, d => Fresnel(d))) continue;
                    var isPixelNormal = Enumerable.Range(0, 3).All(i => normalArgs[i] == normalLanes[i]);
                    _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.Fresnel, First = exponent, Normal = isPixelNormal ? null : normalArgs };
                    break;
                }
            }
        }

        foreach (var n in nodes)
            if (_nativeRoots.ContainsKey(n.Id)) _nativeNodes[n.Id] = n;
    }

    private HashSet<int> NativeInterior()
    {
        var interior = new HashSet<int>();
        foreach (var (id, root) in _nativeRoots)
        {
            var inputs = new HashSet<int>();
            foreach (var input in new[] { root.First, root.Second }.Concat(root.Normal ?? []).Concat(root.Coordinates ?? []))
                if (input != null) Collect(input, inputs);
            interior.Add(id);
            if (_nativeNodes.TryGetValue(id, out var node))
                foreach (var a in node.Args) Interior(a, inputs, interior);
        }
        return interior;

        static void Collect(Sx n, HashSet<int> into)
        {
            if (!into.Add(n.Id)) return;
            foreach (var a in n.Args) Collect(a, into);
        }

        static void Interior(Sx n, HashSet<int> inputs, HashSet<int> into)
        {
            if (inputs.Contains(n.Id) || !into.Add(n.Id)) return;
            foreach (var a in n.Args) Interior(a, inputs, into);
        }
    }

    private bool SplitsNative(Sx root, FunctionBinding binding, HashSet<int> interior)
    {
        if (_nativeRoots.Count == 0) return false;
        if (interior.Contains(root.Id)) return true;
        var bound = new HashSet<int>();
        void Collect(Sx n)
        {
            if (!bound.Add(n.Id)) return;
            foreach (var a in n.Args) Collect(a);
        }
        foreach (var value in binding.Values.Values) Collect(value);
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id) || bound.Contains(n.Id)) continue;
            if (n != root && n.Kind != SxKind.Leaf && _nativeRoots.ContainsKey(n.Id)) return true;
            foreach (var a in n.Args) stack.Push(a);
        }
        return false;
    }

    private Value? NativeLanes(Sx[] lanes)
    {
        var roots = lanes.Select(l => _nativeRoots.GetValueOrDefault(l.Id)).ToArray();
        if (roots.Any(r => r == null)) return null;
        var first = roots[0]!;
        if (first.Kind is not (NativeKind.SceneColor or NativeKind.CameraVector or NativeKind.PixelNormal or NativeKind.SceneTexture or NativeKind.ParticleMacroUV)) return null;
        for (var i = 0; i < roots.Length; i++)
        {
            var r = roots[i]!;
            if (r.Kind != first.Kind || r.Lane != i || r.Negate != first.Negate || r.Texture != first.Texture || r.Bias != 0 || r.Second != null || CoordinateKey(r) != CoordinateKey(first)) return null;
        }
        var source = EmitNative(new NativeRoot { Kind = first.Kind, Lane = 0, Coordinates = first.Coordinates, Texture = first.Texture }).Source;
        if (source == null) return null;
        var vector = MaskRange(source, lanes.Length);
        return first.Negate ? Binary("Multiply", vector, Constant(-1)) : vector;
    }

    private static string CoordinateKey(NativeRoot root) => root.Coordinates == null ? "default" : string.Join(",", root.Coordinates.Select(c => c.Id));

    private IEnumerable<Sx> Find(Sx root, int depth, Func<Sx, bool> predicate)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<(Sx, int)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (raw, level) = stack.Pop();
            var n = Expand(raw);
            if (!seen.Add(n.Id)) continue;
            if (predicate(n)) yield return n;
            if (level < depth)
                foreach (var a in n.Args) stack.Push((a, level + 1));
        }
    }

    private Value EmitNative(NativeRoot root)
    {
        switch (root.Kind)
        {
            case NativeKind.CameraVector:
                return Mask(Keyed("native:camvec", () => Out(Create("CameraVectorWS"), 0, 3)), root.Lane);
            case NativeKind.PixelNormal:
                return Mask(Keyed("native:pixelnormal", () => Out(Create("PixelNormalWS"), 0, 3)), root.Lane);
            case NativeKind.PixelDepth:
                return Keyed("native:pixeldepth", () => Out(Create("PixelDepth")));
            case NativeKind.SceneDepth when root.Coordinates == null:
                return Keyed("native:scenedepth", () => Out(Create("SceneDepth")));
            case NativeKind.SceneDepth:
                return Keyed($"native:scenedepth:{CoordinateKey(root)}", () =>
                {
                    var e = Create("SceneDepth");
                    e.Properties["InputMode"] = "EMaterialSceneAttributeInputMode::Coordinates";
                    Connect(e, "Input", Lanes(root.Coordinates));
                    return Out(e);
                });
            case NativeKind.SceneColor when root.Negate:
                return Binary("Multiply", EmitNative(new NativeRoot { Kind = NativeKind.SceneColor, Lane = root.Lane, Coordinates = root.Coordinates }), Constant(-1));
            case NativeKind.SceneColor:
                return Mask(Keyed($"native:scenecolor:{CoordinateKey(root)}", () =>
                {
                    var e = Create("SceneColor");
                    if (root.Coordinates != null)
                    {
                        e.Properties["InputMode"] = "EMaterialSceneAttributeInputMode::Coordinates";
                        Connect(e, "Input", Lanes(root.Coordinates));
                    }
                    return Out(e, 0, 3);
                }), root.Lane);
            case NativeKind.CustomDepth:
            case NativeKind.CustomStencil:
            case NativeKind.SceneTexture:
            {
                var id = root.Kind switch { NativeKind.CustomDepth => "PPI_CustomDepth", NativeKind.CustomStencil => "PPI_CustomStencil", _ => root.Texture! };
                return Mask(Keyed($"native:{id}:{CoordinateKey(root)}", () =>
                {
                    var e = Create("SceneTexture");
                    e.Properties["SceneTextureId"] = $"ESceneTextureId::{id}";
                    if (root.Coordinates != null) Connect(e, "Coordinates", Lanes(root.Coordinates));
                    return Out(e, 0, 4);
                }), root.Kind == NativeKind.SceneTexture ? root.Lane : 0);
            }
            case NativeKind.ParticleMacroUV:
            {
                var uv = Mask(Keyed("native:ParticleMacroUV", () => Out(Create("ParticleMacroUV"), 0, 2)), root.Lane);
                if (root.Bias != 0) uv = Binary("Add", uv, Constant((float) root.Bias));
                return root.Second != null ? Binary("Add", uv, Scalar(root.Second)) : uv;
            }
            case NativeKind.DepthFade:
            {
                var e = Create("DepthFade");
                if (root.First!.IsConst) e.Properties["FadeDistanceDefault"] = root.First.Float;
                else Connect(e, "FadeDistance", Scalar(root.First));
                if (root.Second is { IsConst: true } constantOpacity) e.Properties["OpacityDefault"] = constantOpacity.Float;
                else if (root.Second != null) Connect(e, "InOpacity", Scalar(root.Second));
                return Out(e);
            }
            case NativeKind.Fresnel:
            {
                var e = Create("Fresnel");
                if (root.First!.IsConst) e.Properties["Exponent"] = root.First.Float;
                else Connect(e, "ExponentIn", Scalar(root.First));
                e.Properties["BaseReflectFraction"] = 0f;
                if (root.Normal != null) Connect(e, "Normal", Lanes(root.Normal));
                return Out(e);
            }
        }
        throw new InvalidOperationException(root.Kind.ToString());
    }
}
