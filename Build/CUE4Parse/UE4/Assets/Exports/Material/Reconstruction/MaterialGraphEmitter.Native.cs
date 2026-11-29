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
    }

    private const int NativeDraws = 24;
    private const double DepthFadeDelta = 0.00001;
    private const double FresnelSmallNumber = 0.0001;

    private readonly Dictionary<int, NativeRoot> _nativeRoots = new();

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

        foreach (var sample in nodes.Where(n => n.Kind == SxKind.Sample && n.Label == "TranslucentBasePass.SceneTextures.SceneDepthTexture" && (n.C & 3) == 0 && n.Args.Length >= 2))
        {
            double? U(int d) => Leaf("SV_Position.x", d) is { } x && Leaf("View.ViewRectMin.x", d) is { } min && Leaf("View.ViewSizeAndInvSize.z", d) is { } inv &&
                Leaf("View.ScreenPositionScaleBias.x", d) is { } scale && Leaf("View.ScreenPositionScaleBias.w", d) is { } bias
                ? ((x - min) * inv - 0.5) * 2 * scale + bias : null;
            double? V(int d) => Leaf("SV_Position.y", d) is { } y && Leaf("View.ViewRectMin.y", d) is { } min && Leaf("View.ViewSizeAndInvSize.w", d) is { } inv &&
                Leaf("View.ScreenPositionScaleBias.y", d) is { } scale && Leaf("View.ScreenPositionScaleBias.z", d) is { } bias
                ? ((y - min) * inv - 0.5) * -2 * scale + bias : null;
            if (!Matches(sample.Args[0], U) || !Matches(sample.Args[1], V)) continue;
            foreach (var n in ops.Where(n => Reach(n).Contains(sample.Id)))
                if (!_nativeRoots.ContainsKey(n.Id) && Matches(n, d => FromDeviceZ(Of(sample, d), d)))
                    _nativeRoots[n.Id] = new NativeRoot { Kind = NativeKind.SceneDepth };
        }

        var sceneDepths = _nativeRoots.Where(r => r.Value.Kind == NativeKind.SceneDepth).Select(r => r.Key).ToHashSet();
        var pixelDepths = _nativeRoots.Where(r => r.Value.Kind == NativeKind.PixelDepth).Select(r => r.Key).ToHashSet();
        if (sceneDepths.Count > 0 && pixelDepths.Count > 0)
        {
            var scene = nodes.First(n => sceneDepths.Contains(n.Id));
            var pixel = nodes.First(n => pixelDepths.Contains(n.Id));
            foreach (var n in ops.Where(n => n.Is("saturate") && Reach(n).Overlaps(sceneDepths) && Reach(n).Overlaps(pixelDepths)))
            {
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
                    break;
                }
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
    }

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
            case NativeKind.SceneDepth:
                return Keyed("native:scenedepth", () => Out(Create("SceneDepth")));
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
