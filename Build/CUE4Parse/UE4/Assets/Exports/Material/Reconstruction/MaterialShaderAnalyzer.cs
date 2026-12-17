// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Shaders;
using CUE4Parse.UE4.Shaders.Dxbc;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public sealed class MaterialPinSet
{
    public readonly Dictionary<string, Sx[]> Pins = new();
    public int ShadingModel = -1;
    public int OutputCount;
    public bool IsDeferred;
    public bool IsLitTranslucent;
    public Sx? OpacityMaskCondition;
    public readonly List<string> Warnings = [];
    public required SxFactory Factory;
    public required MaterialShaderBinder Binder;
    public required FUniformExpressionSet ExpressionSet;
    public required DxbcShader Shader;
    public int ShaderIndex;
    public DxbcExecutionResult? Raw;

    /* The vertex factory the analysed shader was compiled for, which decides what each interpolant
     * carries; empty for a shader that belongs to no vertex factory */
    public string VertexFactory = "";

    /* A material cooked by 4.20 to 4.24 has no preshaders to lay out its uniform buffer, so its buffer map
     * and its texture list (which it does not save) come with it */
    public Dictionary<int, (PreshaderNode Node, int Component)>? BufferMap;
    public FPackageIndex[]? ReferencedTextures;
    public EngineShaderProfile Profile = EngineShaderProfile.UE57;
    public bool IsLegacy => Profile.IsLegacy;
}

public static class MaterialShaderAnalyzer
{
    public static FMaterialResource? FindResource(UMaterialInterface material, string platformTag = "SM5")
        => material.LoadedMaterialResources?.FirstOrDefault(r => r.LoadedShaderMap?.ShaderPlatform.ToString().Contains(platformTag) == true);

    public static MaterialPinSet? Analyze(IVfsFileProvider provider, UMaterialInterface material)
    {
        var resource = FindResource(material);
        var shaderMap = resource?.LoadedShaderMap;
        if (shaderMap?.Content is not FMaterialShaderMapContent content) return MaterialLegacy.Analyze(material);

        var set = content.MaterialCompilationOutput.UniformExpressionSet;
        var resolver = FShaderLibraryResolver.For(provider);
        var count = resolver.CountShaders(shaderMap);

        var factories = VertexFactories(content);
        var candidates = new List<(int Index, DxbcShader Shader, DxbcProgram Program, string Factory)>();
        for (var i = 0; i < count; i++)
        {
            if (!resolver.TryGetShader(shaderMap, i, out var blob) || blob.Frequency != EShaderFrequency.SF_Pixel) continue;
            var shader = DxbcShader.TryParse(blob.Raw);
            if (shader == null || !shader.IsPixelShader || shader.IsDxil) continue;
            if (shader.FindUniformBuffer("Material") < 0 && set.UniformPreshaderBufferSize > 0) continue;
            candidates.Add((i, shader, DxbcProgram.Decode(shader.Program), factories.TryGetValue(i, out var factory) ? factory : ""));
        }

        if (candidates.Count == 0) return null;

        /* A post-process material's own pass is FPostProcessMaterialPS, a shader of no vertex factory. The
         * mesh shaders it is also compiled with (for the local vertex factory) write the GBuffer from a
         * stub and read none of the scene textures, so they say nothing of what it draws. */
        var postProcess = MaterialGraphEmitter.BaseMaterial(material)?.GetOrDefault<FName>("MaterialDomain").Text.Contains("PostProcess") == true
            && candidates.Any(c => c.Factory.Length == 0);
        if (postProcess) candidates.RemoveAll(c => c.Factory.Length != 0);

        if (candidates.Any(c => !IsAuxiliaryPass(c.Shader)))
            candidates.RemoveAll(c => IsAuxiliaryPass(c.Shader));

        /* A material used with sprites has its particle inputs (colour, sub-UVs, dynamic parameters)
         * only in a sprite vertex factory's shaders; every other vertex factory compiles them to
         * defaults. So a sprite one is read when there is one. */
        var sprite = SpriteFactories.FirstOrDefault(f => candidates.Any(c => c.Factory == f));
        if (sprite != null) candidates.RemoveAll(c => c.Factory != sprite);

        var chosen = candidates
            .OrderByDescending(c => HasPassBuffer(c.Shader) ? 1 : 0)
            .ThenByDescending(c => c.Shader.Outputs.Count(o => o.SemanticName.Equals("SV_Target", StringComparison.OrdinalIgnoreCase)))
            .ThenBy(c => c.Program.Instructions.Count)
            .First();

        if (chosen.Shader.UniformBufferNames.Count == 0)
            InferUniformBufferNames(chosen.Shader, candidates);

        var pins = AnalyzeShader(chosen.Shader, chosen.Program, set, chosen.Index, chosen.Factory, EngineShaderProfile.For(provider.Versions.Game), postProcess: postProcess);
        if (postProcess) return pins;

        /* The vertex shader of the same vertex factory that hands the pixel shader the most (the base
         * pass's, with the tangent basis among its outputs) */
        var vertex = new List<(DxbcShader Shader, int Instructions)>();
        for (var i = 0; i < count; i++)
        {
            if (!factories.TryGetValue(i, out var factory) || factory != chosen.Factory) continue;
            if (!resolver.TryGetShader(shaderMap, i, out var blob) || blob.Frequency != EShaderFrequency.SF_Vertex) continue;
            var shader = DxbcShader.TryParse(blob.Raw);
            if (shader == null || shader.IsDxil || shader.IsPixelShader) continue;
            if (shader.FindUniformBuffer("Material") < 0 && set.UniformPreshaderBufferSize > 0) continue;
            if (!shader.Outputs.Any(o => o.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))) continue;
            vertex.Add((shader, shader.Program.Length));
        }
        if (vertex.Count > 0)
        {
            var best = vertex
                .OrderByDescending(v => v.Shader.Outputs.Any(o => o.Semantic.Equals("TEXCOORD11", StringComparison.OrdinalIgnoreCase)))
                .ThenByDescending(v => v.Shader.Outputs.Count)
                .ThenBy(v => v.Instructions)
                .First().Shader;
            AnalyzeVertexShader(pins, best, DxbcProgram.Decode(best.Program));
        }
        return pins;
    }

    /* Every shader in a material's shader map, for diagnosing which one the analysis reads */
    public static List<string> DescribeShaders(IVfsFileProvider provider, UMaterialInterface material)
    {
        var list = new List<string>();
        var shaderMap = FindResource(material)?.LoadedShaderMap;
        if (shaderMap?.Content is not FMaterialShaderMapContent content) { list.Add("no shader map content"); return list; }
        var resolver = FShaderLibraryResolver.For(provider);
        var count = resolver.CountShaders(shaderMap);
        var factories = VertexFactories(content);
        list.Add($"count {count}, mesh maps {content.OrderedMeshShaderMaps?.Length ?? 0}, shaders {content.Shaders?.Length ?? 0}");
        foreach (var s in content.Shaders ?? [])
            list.Add($"  map shader type {(HashedNamesProvider.TryGetEntry(s.Type.Hash, out var tn) ? tn : s.Type.Hash.ToString())} index {s.ResourceIndex}");
        for (var i = 0; i < count; i++)
        {
            if (!resolver.TryGetShader(shaderMap, i, out var blob)) { list.Add($"{i}: missing"); continue; }
            var shader = DxbcShader.TryParse(blob.Raw);
            if (shader == null) { list.Add($"{i}: {blob.Frequency} unparsed"); continue; }
            list.Add($"{i}: {blob.Frequency} vf={factories.GetValueOrDefault(i, "")} targets={shader.Outputs.Count(o => o.SemanticName.Equals("SV_Target", StringComparison.OrdinalIgnoreCase))} buffers={string.Join(",", AllBufferNames(shader))} instr={shader.Program.Length}");
        }
        return list;
    }

    public static readonly string[] SpriteFactories =["FNiagaraSpriteVertexFactory", "FParticleSpriteVertexFactory", "FGPUSpriteVertexFactory"];

    /* Which vertex factory each shader in the map was compiled for, by its index in the shader library */
    private static Dictionary<int, string> VertexFactories(FMaterialShaderMapContent content)
    {
        var map = new Dictionary<int, string>();
        foreach (var mesh in content.OrderedMeshShaderMaps ?? [])
        {
            var name = HashedNamesProvider.TryGetEntry(mesh.VertexFactoryTypeName.Hash, out var n) ? n : "";
            foreach (var shader in mesh.Shaders ?? [])
                map[shader.ResourceIndex] = name;
        }
        return map;
    }

    private static readonly string[] AuxiliaryPassBuffers = ["DistortionPass", "VelocityPass", "DepthPass", "CustomDepthPass"];

    private static readonly string[] BasePassBuffers = ["OpaqueBasePass", "TranslucentBasePass", "MobileBasePass"];

    private static IEnumerable<string> AllBufferNames(DxbcShader shader) =>
        shader.UniformBufferNames.Where(n => n.Length > 0).Concat(shader.RdefConstantBuffers.Select(cb => cb.Name));

    private static bool IsAuxiliaryPass(DxbcShader shader) => AllBufferNames(shader).Any(AuxiliaryPassBuffers.Contains);

    private static bool HasPassBuffer(DxbcShader shader) => AllBufferNames(shader).Any(BasePassBuffers.Contains);

    private static void InferUniformBufferNames(DxbcShader target, IEnumerable<(int Index, DxbcShader Shader, DxbcProgram Program, string Factory)> candidates)
    {
        var targetHashes = target.ResourceTableLayoutHashes;

        // Try hash matching first
        if (targetHashes.Length > 0)
        {
            var hashToName = new Dictionary<uint, string>();
            foreach (var c in candidates)
            {
                if (c.Shader.UniformBufferNames.Count == 0) continue;
                var hashes = c.Shader.ResourceTableLayoutHashes;
                var names = c.Shader.UniformBufferNames;
                for (var i = 0; i < hashes.Length && i < names.Count; i++)
                    if (hashes[i] != 0 && names[i].Length > 0)
                        hashToName.TryAdd(hashes[i], names[i]);
            }

            if (hashToName.Count > 0)
            {
                for (var i = 0; i < targetHashes.Length; i++)
                {
                    while (target.UniformBufferNames.Count <= i) target.UniformBufferNames.Add("");
                    if (targetHashes[i] != 0 && hashToName.TryGetValue(targetHashes[i], out var name))
                        target.UniformBufferNames[i] = name;
                }
                if (target.UniformBufferNames.Any(n => n.Length > 0)) return;
            }
        }

        // Fall back to consensus: find names that consistently appear at the same slot
        var slotNames = new Dictionary<int, Dictionary<string, int>>();
        foreach (var c in candidates)
        {
            var names = c.Shader.UniformBufferNames;
            if (names.Count == 0) continue;
            for (var i = 0; i < names.Count; i++)
            {
                if (names[i].Length == 0) continue;
                if (!slotNames.TryGetValue(i, out var counts))
                    slotNames[i] = counts = new Dictionary<string, int>();
                counts[names[i]] = counts.GetValueOrDefault(names[i]) + 1;
            }
        }

        // Only assign a name if it appears at that slot in every shader that has names at that slot
        foreach (var (slot, counts) in slotNames)
        {
            var best = counts.OrderByDescending(kv => kv.Value).First();
            if (best.Value < 2) continue; // need at least 2 shaders to agree
            while (target.UniformBufferNames.Count <= slot) target.UniformBufferNames.Add("");
            target.UniformBufferNames[slot] = best.Key;
        }
    }

    public static MaterialPinSet AnalyzeShader(DxbcShader shader, DxbcProgram program, FUniformExpressionSet set, int index, string vertexFactory = "", EngineShaderProfile? profile = null, bool postProcess = false, IReadOnlyDictionary<int, string>? looseTextures = null)
    {
        profile ??= EngineShaderProfile.UE57;
        var binder = new MaterialShaderBinder(shader, set, profile.ViewLayout, profile.PassLayouts);
        binder.LooseTextures = looseTextures;
        var executor = new DxbcSymbolicExecutor(shader, program, binder);
        var raw = executor.Run();
        var f = executor.F;

        var result = new MaterialPinSet { Factory = f, Binder = binder, ExpressionSet = set, Shader = shader, ShaderIndex = index, Raw = raw, VertexFactory = vertexFactory, Profile = profile };
        result.Warnings.AddRange(raw.Warnings.Distinct());

        var memo = new Dictionary<int, Sx>();
        Sx Clean(Sx x) => f.Rewrite(x, n => (postProcess ? profile.PostProcessRewrite?.Invoke(f, binder, n) : null) ?? profile.PreRewrite?.Invoke(f, n) ?? EngineIdiom(f, n) ?? VirtualSample(f, binder, n) ?? SpriteUniform(f, n, vertexFactory) ?? PrimitiveUniform(f, n) ?? profile.PostRewrite?.Invoke(f, n), memo);
        var defaultMemo = new Dictionary<int, Sx>();
        var unlitMemo = new Dictionary<int, Sx>();
        Sx Resolve(Sx x) => f.Rewrite(x, n => AnchorValue(f, n, false), defaultMemo);
        Sx ResolveUnlit(Sx x) => f.Rewrite(x, n => AnchorValue(f, n, true) ?? LightingSource(f, n) ?? profile.Lighting?.Invoke(f, n), unlitMemo);

        var anchored = raw.Outputs.ToDictionary(kv => kv.Key, kv => Clean(kv.Value));
        var outputs = anchored.ToDictionary(kv => kv.Key, kv => Resolve(kv.Value));
        Sx? O(int reg, int c) => outputs.TryGetValue((reg, c), out var v) ? v : null;
        Sx? A(int reg, int c) => anchored.TryGetValue((reg, c), out var v) ? v : null;

        var targets = shader.Outputs.Where(o => o.SemanticName.Equals("SV_Target", StringComparison.OrdinalIgnoreCase)).ToList();
        result.OutputCount = targets.Count;
        /* 4.20's base pass has no pass uniform buffer; its deferred shaders are told by writing the GBuffer */
        result.IsDeferred = profile.IsDeferred(shader, targets.Count);

        if (raw.DiscardConditions.Count > 0)
            result.OpacityMaskCondition = raw.DiscardConditions.Select(x => Resolve(Clean(x))).Aggregate((a, b) => f.Op("or", a, b));

        if (result.IsDeferred)
        {
            var tbnMemo = new Dictionary<int, Sx>();
            Sx Tangent(Sx x) => f.Rewrite(x, n => TangentBasisIdentity(f, n, vertexFactory), tbnMemo);

            result.Pins["BaseColor"] = [StripSaturate(O(3, 0)), StripSaturate(O(3, 1)), StripSaturate(O(3, 2))];
            result.Pins["Metallic"] = [StripSaturate(O(2, 0))];
            result.Pins["Specular"] = [StripSaturate(O(2, 1))];
            result.Pins["Roughness"] = [StripMinRoughness(StripSaturate(O(2, 2)))];
            result.Pins["AmbientOcclusion"] = [profile.AmbientOcclusion is { } ao ? ao(f, O(3, 3), result.Warnings) : StripSaturate(StripAoBounce(O(3, 3)))];
            Sx? Emissive(int c) => O(0, c) is { } e ? StripEmissive(f, ResolveUnlit(e)) : null;
            result.Pins["EmissiveColor"] = [Emissive(0), Emissive(1), Emissive(2)];

            var n = new[] { O(1, 0), O(1, 1), O(1, 2) };
            if (n.All(x => x != null))
            {
                var decoded = n.Select(x => DecodeUnorm(f, x!)).ToArray();
                var tangent = decoded.Select(Tangent).ToArray();
                if (profile.NormalFixup is { } fixup) tangent = tangent.Select(x => fixup(f, x)).ToArray();
                result.Pins["Normal"] = StripNormalize(tangent);
            }

            var gbufferB = O(2, 3);
            if (gbufferB is { IsConst: true })
            {
                var encoded = (int) MathF.Round(gbufferB.Float * 255f);
                result.ShadingModel = encoded & 0xF;
            }

            var gbuffer = 'D';
            for (var reg = 4; reg < targets.Count; reg++)
            {
                if (profile.SkipsVelocityTargets && Enumerable.Range(0, 4).Any(c => A(reg, c) is { } v && Reads(v, IsVelocityInput))) continue;
                result.Pins[$"GBuffer{gbuffer++}"] = Enumerable.Range(0, 4).Select(c => O(reg, c) is { } g ? ResolveUnlit(g) : f.Float(0)).ToArray();
            }

            if (result.Pins.TryGetValue("GBufferD", out var custom))
                DecodeCustomData(f, result, custom);
        }
        else
        {
            var color = new[] { A(0, 0), A(0, 1), A(0, 2) };
            var alpha = A(0, 3);
            if (FindFogInterpolant(color.Select(c => c != null ? Resolve(c) : null).ToArray()) is { } fog)
            {
                var fogMemo = new Dictionary<int, Sx>();
                Sx NoFog(Sx x) => f.Rewrite(x, n => FogIdentity(f, n, fog), fogMemo);
                color = color.Select(c => c != null ? NoFog(c) : null).ToArray();
                if (alpha != null) alpha = NoFog(alpha);
            }

            var roots = color.Concat([alpha]).Where(x => x != null).Select(x => x!).ToArray();
            var diffuse = FindAnchored(roots, "DiffuseOverrideParameter", 3);
            var specular = FindAnchored(roots, "SpecularOverrideParameter", 3);
            if (diffuse != null || specular != null)
            {
                result.IsLitTranslucent = true;
                var d = diffuse?.Select(Resolve).ToArray();
                var s = specular?.Select(Resolve).ToArray();
                if (s != null && DecomposeF0(f, s) is { } split)
                {
                    result.Pins["BaseColor"] = split.BaseColor;
                    result.Pins["Metallic"] = [split.Metallic];
                    result.Pins["Specular"] = [split.Specular];
                }
                else
                {
                    if (d != null) result.Pins["BaseColor"] = d;
                    result.Pins["Metallic"] = [f.Float(0)];
                    if (s != null) result.Pins["Specular"] = [f.Op("div", s[0], f.Float(0.08f))];
                }
                if (FindAnchored(roots, "RoughnessOverrideParameter", 1, f.Float(0)) is { } roughness) result.Pins["Roughness"] = roughness.Select(x => StripMinRoughness(Resolve(x))).ToArray();
                if (FindAnchored(roots, "AmbientOcclusionOverrideParameter", 1) is { } ao) result.Pins["AmbientOcclusion"] = ao.Select(Resolve).ToArray();
                if (FindAnchored(roots, "NormalOverrideParameter", 3) is { } normal)
                {
                    var tbnMemo = new Dictionary<int, Sx>();
                    result.Pins["Normal"] = normal.Select(x => f.Rewrite(Resolve(x), n => TangentBasisIdentity(f, n, vertexFactory), tbnMemo)).ToArray();
                }
            }
            else if (color.All(c => c != null) && color.Any(c => ReadsLighting(c!)) && RecoverLitTranslucency(f, color.Select(c => Resolve(c!)).ToArray()) is { } lit)
            {
                result.IsLitTranslucent = true;
                result.Pins["BaseColor"] = lit.BaseColor.Select(c => StripSaturate(c)!).ToArray();
                result.Pins["Metallic"] = [StripSaturate(lit.Metallic)!];
                if (lit.Specular != null) result.Pins["Specular"] = [StripSaturate(lit.Specular)!];
                if (lit.Roughness != null) result.Pins["Roughness"] = [StripMinRoughness(StripSaturate(lit.Roughness))!];
                color = lit.Emissive;
            }
            else if (color.Any(c => c != null && ReadsLighting(c)))
                result.Warnings.Add("lit translucency without material anchors: lighting removed, BaseColor not recovered");
            color = color.Select(c => c != null ? ResolveUnlit(c) : null).ToArray();
            if (alpha != null) alpha = Resolve(alpha);
            if (alpha != null && IsThinTranslucentCoverage(alpha))
                result.Warnings.Add("thin translucent: Opacity is derived from transmittance (1 - average), TransmittanceColor folded in");
            if (targets.Count >= 2)
            {
                var transmittance = Enumerable.Range(0, 3).Select(c => A(1, c)).ToArray();
                if (FindFogInterpolant(transmittance.Select(c => c != null ? Resolve(c) : null).ToArray()) is { } tfog)
                {
                    var tfogMemo = new Dictionary<int, Sx>();
                    transmittance = transmittance.Select(c => c != null ? f.Rewrite(c, n => FogIdentity(f, n, tfog), tfogMemo) : null).ToArray();
                }
                result.Pins["DualBlendTransmittance"] = transmittance.Select(c => c != null ? Resolve(c) : f.Float(1)).ToArray();
                result.Warnings.Add("thin translucent: Opacity and TransmittanceColor are folded into DualBlendTransmittance");
            }

            result.Pins["EmissiveColor"] = [StripEmissive(f, color[0]), StripEmissive(f, color[1]), StripEmissive(f, color[2])];
            /* Additive blending writes Color * Fog.a * Opacity with an alpha of 0: Opacity is already in the
             * color, and the pin is left at its default of 1 so it isn't applied a second time */
            if (alpha != null && !(targets.Count < 2 && alpha.IsFloat(0))) result.Pins["Opacity"] = [alpha];
        }

        foreach (var key in result.Pins.Keys.ToList())
            result.Pins[key] = result.Pins[key].Select(x => x ?? f.Float(0)).ToArray();

        return result;
    }

    /* 4.20 draws refraction in a pass of its own (DistortAccumulatePS.usf), which writes only a screen offset:
     *   offset = normalize(TransformTangentVectorToView(Normal)).xy * (Refraction - 1) * ViewSize * BufferInvSize
     *            * DistortionParams.zw * (0.00023, -0.00023) * FovFix * saturate(depth fade) * 4,
     * with o0.x = max(0, offset.x). A distortion material's base pass often has nothing wired at all, so this is
     * where its Normal and Refraction are. The Normal is found by its NormalOverrideParameter anchor, as for lit
     * translucency. What is left of offset.x once the view normal, the engine's own values and the depth fade are
     * taken out is Refraction - 1, with the constants of the expression folded into the engine's. */
    public static void AnalyzeDistortion(MaterialPinSet pins, DxbcShader shader, DxbcProgram program, IReadOnlyDictionary<int, string>? looseTextures = null)
    {
        var f = pins.Factory;
        var profile = pins.Profile;
        var binder = new MaterialShaderBinder(shader, pins.ExpressionSet, profile.ViewLayout, profile.PassLayouts);
        binder.LooseTextures = looseTextures;
        var raw = new DxbcSymbolicExecutor(shader, program, binder, f).Run();
        if (raw.Output(0, 0) is not { } written)
        {
            pins.Warnings.Add("the distortion pass writes no offset: Normal and Refraction not read");
            return;
        }

        var vf = pins.VertexFactory;
        var memo = new Dictionary<int, Sx>();
        Sx Clean(Sx x) => f.Rewrite(x, n => profile.PreRewrite?.Invoke(f, n) ?? EngineIdiom(f, n) ?? VirtualSample(f, binder, n) ?? SpriteUniform(f, n, vf) ?? PrimitiveUniform(f, n) ?? profile.PostRewrite?.Invoke(f, n), memo);
        var resolveMemo = new Dictionary<int, Sx>();
        Sx Resolve(Sx x) => f.Rewrite(x, n => AnchorValue(f, n, false), resolveMemo);

        /* Its samples move to registers of their own in the base pass's binder, which is the one the emitter asks */
        pins.Binder.AdoptRegisters(binder, MaterialShaderBinder.DistortionRegisterBase);
        var movedMemo = new Dictionary<int, Sx>();
        Sx Move(Sx x) => f.Rewrite(x, n => n.Kind == SxKind.Sample && n.A >= 0 && n.A < MaterialShaderBinder.VertexRegisterBase
            ? f.Sample(n.Op, n.A + MaterialShaderBinder.DistortionRegisterBase, n.B >= 0 ? n.B + MaterialShaderBinder.DistortionRegisterBase : n.B, n.C, n.Args, n.Label)
            : null, movedMemo);

        var root = Clean(written);
        if (root.Is("max") && root.Args.Length == 2 && root.Args.Any(a => a.IsFloat(0)))
            root = root.Args[0].IsFloat(0) ? root.Args[1] : root.Args[0];

        static bool IsNormalAnchor(Sx n) => MaterialShaderBinder.TryAnchor(n, out var member, out _) && member == "NormalOverrideParameter";

        /* A lit translucent base pass has the Normal already, read where it is shaded rather than bent */
        if (!pins.Pins.ContainsKey("Normal") && FindAnchored([root], "NormalOverrideParameter", 3) is { } normal)
        {
            var tbnMemo = new Dictionary<int, Sx>();
            pins.Pins["Normal"] = normal.Select(x => Move(f.Rewrite(Resolve(x), n => TangentBasisIdentity(f, n, vf), tbnMemo))).ToArray();
        }

        var factors = new List<Sx>();
        void Flatten(Sx x)
        {
            if (x.Is("mul") && x.Args.Length == 2)
            {
                Flatten(x.Args[0]);
                Flatten(x.Args[1]);
            }
            else factors.Add(x);
        }
        Flatten(root);

        var scale = 1f;
        var refraction = new List<Sx>();
        foreach (var x in factors)
        {
            if (x.IsConst) { scale *= x.Float; continue; }
            /* the depth fade, and the view normal with its length */
            if (x.Is("saturate") || Reads(x, IsNormalAnchor)) continue;
            /* the engine's own values: the view, the pass's DistortionParams */
            if (!Reads(x, n => n.IsLeaf(MaterialShaderBinder.MaterialCategory) || n.Kind == SxKind.Sample && binder.MaterialTexture(n.A) != null
                    || n.Kind == SxKind.Leaf && n.Op == "in" && n.Label?.StartsWith("SV_") != true)) continue;
            refraction.Add(x);
        }

        const float engineScale = 0.00023f * 4f;
        var folded = scale / engineScale;
        Sx less = refraction.Count == 0 ? f.Float(folded) : refraction.Aggregate((a, b) => f.Op("mul", a, b));
        if (refraction.Count > 0 && MathF.Abs(folded - 1f) > 1e-4f) less = f.Op("mul", less, f.Float(folded));
        pins.Pins["Refraction"] = [Move(Resolve(f.Op("add", less, f.Float(1))))];
        pins.Warnings.Add("read from the distortion pass as well: Refraction, and the Normal where the base pass has none");
    }

    /* World Position Offset is in the vertex shader alone: the base pass adds it to the vertex's translated
     * world position before projecting it, SV_Position = (TranslatedWorldPosition + WPO) * TranslatedWorldToClip.
     * The shader is run in the pixel shader's factory, so what the two share is the same node; the position
     * fed to the projection is read back from SV_Position.x by its TranslatedWorldToClip[i][0] coefficients,
     * and the vertex's own position taken out of each, leaving the offset.
     *
     * Inside the offset the engine's inputs are named for the emitter: the vertex's translated world position
     * (the material's world position is that less PreViewTranslation, which the emitter already folds), and
     * whatever the shader also hands the pixel shader, as the input it arrives as there. */
    public static void AnalyzeVertexShader(MaterialPinSet pins, DxbcShader shader, DxbcProgram program)
    {
        /* A sprite's vertex is the particle's position plus its camera facing corner, which reads the same
         * as an offset would; there is no telling the two apart */
        if (SpriteFactories.Contains(pins.VertexFactory)) return;

        var f = pins.Factory;
        var profile = pins.Profile;
        var binder = new MaterialShaderBinder(shader, pins.ExpressionSet, profile.ViewLayout, profile.PassLayouts);
        pins.Binder.AdoptVertexRegisters(binder);
        var raw = new DxbcSymbolicExecutor(shader, program, binder, f).Run();

        var position = shader.Outputs.FirstOrDefault(o => o.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase));
        if (position == null || raw.Output(position.Register, 0) is not { } clip) return;

        /* Only a position the material has a hand in is worth a warning when it can't be read: one that
         * reads the material's uniform buffer or one of its textures */
        var material = binder;
        void Unread(string why)
        {
            if (Reads(clip, n => n.IsLeaf(MaterialShaderBinder.MaterialCategory) || n.Kind == SxKind.Sample && material.MaterialTexture(n.A) != null))
                pins.Warnings.Add($"{why}: World Position Offset not read");
        }

        /* The vertex shader's samples move to the registers the pixel shader's binder now knows them by */
        var movedMemo = new Dictionary<int, Sx>();
        Sx Move(Sx x) => f.Rewrite(x, n => n.Kind == SxKind.Sample && n.A >= 0 && n.A < MaterialShaderBinder.VertexRegisterBase
            ? f.Sample(n.Op, n.A + MaterialShaderBinder.VertexRegisterBase, n.B >= 0 ? n.B + MaterialShaderBinder.VertexRegisterBase : n.B, n.C, n.Args, n.Label)
            : null, movedMemo);

        /* Every interpolant the vertex shader hands on, matched by node after the same move, becomes the
         * pixel shader input it arrives as: the tangent basis (TEXCOORD10/11), the texture coordinates the
         * vertex factory fetched, vertex colour. The emitter already knows what each of those is. */
        var interpolants = new Dictionary<int, Sx>();
        foreach (var output in shader.Outputs)
        {
            if (output.SemanticName.StartsWith("SV_", StringComparison.OrdinalIgnoreCase)) continue;
            var input = pins.Shader.Inputs.FirstOrDefault(i => i.Semantic.Equals(output.Semantic, StringComparison.OrdinalIgnoreCase));
            var register = input?.Register ?? output.Register;
            for (var c = 0; c < 4; c++)
            {
                if ((output.Mask >> c & 1) == 0 || raw.Output(output.Register, c) is not { Kind: not SxKind.Const } v) continue;
                interpolants.TryAdd(Move(v).Id, f.Leaf("in", register, c, 0, $"{output.Semantic}.{"xyzw"[c]}"));
            }
        }

        /* What is left of the vertex's own data, read for the offset alone, is named by the engine's rule */
        var named = f.Rewrite(Move(clip), n => interpolants.GetValueOrDefault(n.Id) ?? TranslatedWorldPosition(f, n) ?? profile.VertexInputs?.Invoke(f, n));
        var offset = new Sx[3];
        for (var i = 0; i < 3; i++)
        {
            var projected = Coefficient(f, named, $"View.TranslatedWorldToClip[{i}][0]");
            if (projected == null)
            {
                Unread("SV_Position is not a TranslatedWorldToClip projection");
                return;
            }

            var terms = Terms(projected).ToList();
            var own = terms.FindIndex(t => t.IsLeaf(EngineLeaf) && t.Label == "TranslatedWorldPosition" && t.A == i && t.B == 0);
            if (own < 0)
            {
                Unread("the vertex's own position was not found in SV_Position");
                return;
            }
            terms.RemoveAt(own);
            offset[i] = terms.Count == 0 ? f.Float(0) : terms.Aggregate((a, b) => f.Op("add", a, b));
        }

        if (offset.All(o => o.IsFloat(0))) return;

        var cleanMemo = new Dictionary<int, Sx>();
        pins.Pins["WorldPositionOffset"] = offset
            .Select(o => f.Rewrite(o, n => EngineIdiom(f, n) ?? PrimitiveUniform(f, n) ?? profile.PostRewrite?.Invoke(f, n), cleanMemo))
            .ToArray();
        pins.Warnings.AddRange(raw.Warnings.Distinct().Where(w => !pins.Warnings.Contains(w)));
    }

    private static bool IsVelocityInput(Sx n) => n.Kind == SxKind.Leaf && n.Op == "in" && n.Label?.StartsWith("VELOCITY_PREV_POS", StringComparison.OrdinalIgnoreCase) == true;

    private static bool Reads(Sx root, Func<Sx, bool> predicate)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (predicate(n)) return true;
            foreach (var a in n.Args) stack.Push(a);
        }
        return false;
    }

    /* The emitter's category for the engine values it builds nodes for (MaterialGraphEmitter.Engine) */
    private const string EngineLeaf = "eng";

    private static IEnumerable<Sx> Terms(Sx x) => x.Is("add") ? x.Args.SelectMany(Terms) : [x];

    /* What multiplies a leaf in a sum of products, summed over the terms it appears in */
    private static Sx? Coefficient(SxFactory f, Sx sum, string label)
    {
        Sx? total = null;
        foreach (var term in Terms(sum))
        {
            var factors = Factors(term).ToList();
            var at = factors.FindIndex(a => a.Kind == SxKind.Leaf && a.Label == label);
            if (at < 0) continue;
            factors.RemoveAt(at);
            var product = factors.Count == 0 ? f.Float(1) : factors.Aggregate((a, b) => f.Op("mul", a, b));
            total = total == null ? product : f.Op("add", total, product);
        }
        return total;
    }

    /* A vertex's translated world position as a 4.20 local vertex factory builds it, from the primitive's
     * LocalToWorld and the position attribute: the three rotated components, the translation row and
     * PreViewTranslation, all one sum */
    private static Sx? TranslatedWorldPosition(SxFactory f, Sx n)
    {
        if (!n.Is("add")) return null;
        var terms = Terms(n).ToList();
        if (terms.Count != 5) return null;

        var column = -1;
        bool Column(int c)
        {
            if (column >= 0 && column != c) return false;
            column = c;
            return true;
        }

        var rows = new bool[4];
        var preView = false;
        foreach (var t in terms)
        {
            if (t.Kind == SxKind.Leaf && t.Label is { } label)
            {
                if (label.StartsWith("View.PreViewTranslation.") && "xyz".IndexOf(label[^1]) is var c and >= 0 && Column(c) && !preView)
                {
                    preView = true;
                    continue;
                }
                if (LocalToWorld(label) is (3, var col) && Column(col) && !rows[3])
                {
                    rows[3] = true;
                    continue;
                }
                return null;
            }

            if (t.Is("mul") && t.Args.Length == 2)
            {
                var matrix = t.Args.FirstOrDefault(a => a.Kind == SxKind.Leaf && a.Label != null && LocalToWorld(a.Label) is (< 3, _));
                var input = t.Args.FirstOrDefault(a => a != matrix);
                if (matrix != null && input is { Kind: SxKind.Leaf, Op: "in" } && LocalToWorld(matrix.Label!) is var (row, col) &&
                    input.Label is { } inputLabel && inputLabel.EndsWith("." + "xyz"[row]) && Column(col) && !rows[row])
                {
                    rows[row] = true;
                    continue;
                }
            }
            return null;
        }

        return preView && rows.All(r => r) ? f.Leaf(EngineLeaf, column, 0, 0, "TranslatedWorldPosition") : null;
    }

    private static (int Row, int Column)? LocalToWorld(string label)
    {
        const string prefix = "Primitive.LocalToWorld[";
        if (!label.StartsWith(prefix) || label.Length != prefix.Length + 5 || label[prefix.Length + 1] != ']' || label[prefix.Length + 2] != '[' || label[^1] != ']') return null;
        var row = label[prefix.Length] - '0';
        var col = label[prefix.Length + 3] - '0';
        return row is >= 0 and < 4 && col is >= 0 and < 3 ? (row, col) : null;
    }

    private static bool IsThinTranslucentCoverage(Sx alpha)
    {
        var x = alpha.Is("saturate") ? alpha.Args[0] : alpha;
        if (!x.Is("add")) return false;
        var neg = x.Args.FirstOrDefault(a => a.Is("neg"));
        if (neg == null || !x.Args.Any(a => a.IsFloat(1)) || !neg.Args[0].Is("dot")) return false;
        var dot = neg.Args[0];
        var half = dot.Args.Length / 2;
        return dot.Args.Skip(half).All(a => a.IsConst && MathF.Abs(a.Float - 1f / 3f) < 1e-4f);
    }

    private static Sx? StripMinRoughness(Sx? x)
    {
        if (x == null) return null;
        var inner = x.Is("saturate") ? x.Args[0] : x;
        if (inner.Is("max") && inner.Args.Length == 2)
        {
            var clamp = inner.Args.FirstOrDefault(a => a.IsLeaf(MaterialShaderBinder.ViewCategory) && a.Label == "View.MinRoughness");
            if (clamp != null) return inner.Args.First(a => a != clamp);
        }
        return x;
    }

    private static Sx? StripSaturate(Sx? x) => x is { Kind: SxKind.Op, Op: "saturate" } ? x.Args[0] : x;

    private static Sx? StripEmissive(SxFactory f, Sx? x)
    {
        if (x == null) return null;
        if (x.Is("max") && x.Args.Any(a => a.IsFloat(0))) return x.Args.First(a => !a.IsFloat(0));
        return x;
    }

    private static Sx? StripAoBounce(Sx? x)
    {
        if (x == null || !x.Is("max")) return x;
        var a = x.Args[0];
        var b = x.Args[1];
        if (a.IsConst) return a;
        if (b.IsConst) return b;
        if (b.Is("mul") && b.Args.Contains(a)) return a;
        if (a.Is("mul") && a.Args.Contains(b)) return b;
        return x;
    }

    private static Sx DecodeUnorm(SxFactory f, Sx x)
    {
        if (x.Is("add"))
        {
            var half = x.Args.FirstOrDefault(a => a.IsFloat(0.5f));
            var other = x.Args.FirstOrDefault(a => a != half);
            if (half != null && other != null && other.Is("mul"))
            {
                var k = other.Args.FirstOrDefault(a => a.IsFloat(0.5f));
                var v = other.Args.FirstOrDefault(a => a != k);
                if (k != null && v != null) return v;
            }
        }
        return f.Op("add", f.Op("mul", x, f.Float(2)), f.Float(-1));
    }

    private static Sx[] StripNormalize(Sx[] v)
    {
        Sx? scale = null;
        var result = new Sx[v.Length];
        for (var i = 0; i < v.Length; i++)
        {
            var x = v[i];
            if (x.Is("mul"))
            {
                var r = x.Args.FirstOrDefault(a => a.Is("rsq") && a.Args[0].Is("dot"));
                if (r != null && (scale == null || scale == r))
                {
                    scale = r;
                    result[i] = x.Args.First(a => a != r);
                    continue;
                }
            }
            return v;
        }
        return result;
    }

    private static Sx? EngineIdiom(SxFactory f, Sx n)
    {
        if (n.Is("select") && n.Args[0].Is("ult") && n.Args[0].Args[1] is var count && MaterialShaderBinder.IsCustomDataInput(count, "CUSTOM_DATA_COUNT"))
        {
            var data = n.Args[1];
            if (data.IsLeaf(MaterialShaderBinder.CustomDataCategory) && data.Args.Length == 0)
                return f.LeafWith(MaterialShaderBinder.CustomDataCategory, [n.Args[2]], data.A, 0, 0, data.Label);
        }
        if ((n.Is("ult") || n.Is("uge")) && n.Args[1] is var c2 && MaterialShaderBinder.IsCustomDataInput(c2, "CUSTOM_DATA_COUNT"))
            return f.Int(n.Is("ult") ? -1 : 0);
        if ((n.Is("ine") || n.Is("ieq")) && n.Args.Any(a => a.IsConst && a.Bits == 0))
        {
            var other = n.Args.First(a => !(a.IsConst && a.Bits == 0));
            if (other.Is("ushr") && ReadsPageTable(other))
                return f.Int(n.Is("ine") ? -1 : 0);
        }
        if (n.Is("frc") && n.Args[0].Is("mul"))
        {
            var m = n.Args[0];
            if (m.Args.Any(a => a.IsConst && MathF.Abs(a.Float - 52.982918f) < 1e-3f) && m.Args.Any(a => a.Is("frc")))
                return f.Float(0.5f);
        }
        return null;
    }

    private static Sx? VirtualSample(SxFactory f, MaterialShaderBinder binder, Sx n)
    {
        if (n.Kind != SxKind.Sample || !n.Op.StartsWith("sample") || n.Args.Length < 2) return null;
        var resource = binder.MaterialTexture(n.A);
        if (resource?.Kind != MaterialResourceKind.VirtualPhysical) return null;

        var derivatives = new HashSet<Sx>();
        var visited = new HashSet<int>();
        CollectDerivativeArguments(n, derivatives, visited);
        if (derivatives.Count == 0) return null;

        var outside0 = OutsideSet(n.Args[0]);
        var outside1 = OutsideSet(n.Args[1]);
        var u = derivatives.Where(d => outside0.Contains(d) && !outside1.Contains(d)).OrderByDescending(Size).FirstOrDefault();
        var v = derivatives.Where(d => outside1.Contains(d) && !outside0.Contains(d)).OrderByDescending(Size).FirstOrDefault();
        if (u == null || v == null) return null;

        return f.Sample("sample_vt", n.A, n.B, n.C, [StripVirtualScale(u), StripVirtualScale(v)], n.Label);
    }

    private static Sx StripVirtualScale(Sx x)
    {
        while (true)
        {
            if ((x.Is("mul") || x.Is("add")) && x.Args.Any(IsVirtualUniform))
            {
                x = x.Args.First(a => !IsVirtualUniform(a));
                continue;
            }
            return x;
        }
    }

    private static bool IsVirtualUniform(Sx x) => x.IsLeaf(MaterialShaderBinder.VirtualUniformCategory);

    private static bool ReadsPageTable(Sx x, int depth = 6)
    {
        if (depth < 0) return false;
        if (x.Kind == SxKind.Sample) return x.Op == "ld" && x.Label?.StartsWith("VTPageTable") == true;
        return x.Args.Any(a => ReadsPageTable(a, depth - 1));
    }

    private static int Size(Sx x)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>();
        stack.Push(x);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node.Id)) continue;
            foreach (var a in node.Args) stack.Push(a);
        }
        return seen.Count;
    }

    private static void CollectDerivativeArguments(Sx node, HashSet<Sx> result, HashSet<int> visited)
    {
        if (!visited.Add(node.Id)) return;
        if (node.Is("deriv_x") || node.Is("deriv_y"))
        {
            result.Add(node.Args[0]);
            return;
        }
        foreach (var a in node.Args) CollectDerivativeArguments(a, result, visited);
    }

    private static HashSet<Sx> OutsideSet(Sx root)
    {
        var result = new HashSet<Sx>();
        var stack = new Stack<Sx>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!result.Add(node)) continue;
            if (node.Is("deriv_x") || node.Is("deriv_y") || node.Kind == SxKind.Sample) continue;
            foreach (var a in node.Args) stack.Push(a);
        }
        return result;
    }

    private static (Sx[] BaseColor, Sx Metallic, Sx? Specular, Sx? Roughness, Sx?[] Emissive)? RecoverLitTranslucency(SxFactory f, Sx[] color)
    {
        static List<Sx> Collect(Sx root)
        {
            var seen = new HashSet<int>();
            var list = new List<Sx>();
            var stack = new Stack<Sx>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (!seen.Add(n.Id)) continue;
                list.Add(n);
                foreach (var a in n.Args) stack.Push(a);
            }
            return list;
        }
        static bool Near(Sx n, double value) => n.IsConst && Math.Abs(n.Float - value) < 1e-5;
        static bool IsF0Constant(Sx k) => k.IsConst && k.Float > 0 && k.Float <= 0.08f + 1e-5f || k.Is("mul") && k.Args.Any(a => Near(a, 0.08));

        static bool ReadsScene(Sx root) => Collect(root).Any(n => n.Kind == SxKind.Sample && n.Label != null && (n.Label.StartsWith("GBuffers.") || n.Label.Contains("SceneTextures.")));
        var trees = color.Select(Collect).ToArray();
        var lanes = new List<Sx>[3];
        for (var c = 0; c < 3; c++)
            lanes[c] = trees[c].Where(n => n.Is("add") && n.Args.Any(IsF0Constant) && !ReadsLighting(n) && DecomposeF0(f, [n]) is { } single && !ReadsScene(single.Metallic)).ToList();

        Sx[]? baseColor = null;
        Sx? metallic = null;
        Sx? specular = null;
        var anchors = new HashSet<int>();
        foreach (var r in lanes[0])
        {
            foreach (var g in lanes[1])
            {
                foreach (var b in lanes[2])
                {
                    if (DecomposeF0(f, [r, g, b]) is not { } split) continue;
                    baseColor = split.BaseColor;
                    metallic = split.Metallic;
                    specular = split.Specular;
                    anchors.UnionWith([r.Id, g.Id, b.Id]);
                    break;
                }
                if (baseColor != null) break;
            }
            if (baseColor != null) break;
        }

        static Sx? Diffuse(Sx n, out Sx? m)
        {
            m = null;
            if (!n.Is("add") || n.Args.Length != 2) return null;
            for (var side = 0; side < 2; side++)
            {
                var b = n.Args[side];
                var prod = n.Args[1 - side];
                if (!prod.Is("mul") || prod.Args.Length != 2) continue;
                for (var j = 0; j < 2; j++)
                {
                    if (!prod.Args[j].Is("neg") || prod.Args[j].Args[0] != b) continue;
                    m = prod.Args[1 - j];
                    return b;
                }
            }
            return null;
        }

        var diffuse = new Sx?[3];
        for (var c = 0; c < 3; c++)
        {
            foreach (var n in trees[c])
            {
                if (Diffuse(n, out var m) is not { } b || ReadsLighting(n) || ReadsScene(m!)) continue;
                if (baseColor != null ? b != baseColor[c] || m != metallic : metallic != null && m != metallic) continue;
                metallic ??= m;
                diffuse[c] ??= b;
                anchors.Add(n.Id);
            }
        }
        static bool LightsDiffuse(Sx root) => Collect(root).Any(n => n.Label != null && (n.Label.StartsWith("TranslucentBasePass.TranslucencyLightingVolume") || n.Label.StartsWith("View.SkyIrradianceEnvironmentMap") || n.Label.StartsWith("View.SkyLightColor")));
        if (baseColor == null && (diffuse.Any(d => d == null) || metallic == null))
        {
            var folded = new Sx[3];
            for (var c = 0; c < 3; c++)
            {
                var products = trees[c].Where(n => n.Is("mul") && n.Args.Length == 2 && n.Args.Count(LightsDiffuse) == 1).ToList();
                var pick = products.Select(n => n.Args.First(a => !LightsDiffuse(a)))
                    .Where(d => (d.Is("saturate") || d.IsConst && d.Float > 0 && d.Float <= 1) && !ReadsLighting(d))
                    .GroupBy(d => d.Id).OrderBy(g => g.First().IsConst).ThenByDescending(g => g.Count()).ThenBy(g => g.Key).FirstOrDefault()?.First();
                if (pick == null)
                {
                    if (trees[c].Any(LightsDiffuse)) return null;
                    folded[c] = f.Float(0);
                    continue;
                }
                folded[c] = pick;
                var text = pick.ToString();
                foreach (var n in products.Where(n => n.Args.Any(a => a == pick || a.Is("saturate") && a.ToString() == text))) anchors.Add(n.Id);
            }
            baseColor = folded;
            metallic = f.Float(0);
            foreach (var n in trees.SelectMany(t => t))
            {
                if (!n.Is("mul") || n.Args.Length != 2 || n.Args.FirstOrDefault(a => a.IsConst && a.Float > 0 && a.Float <= 0.08f + 1e-5f) is not { } k) continue;
                var other = n.Args.First(a => a != k);
                if (ReadsLighting(other) || !Collect(other).Any(x => Near(x, 1.04) || Near(x, -1.04))) continue;
                specular ??= f.Float(k.Float / 0.08f);
                anchors.Add(n.Id);
            }
        }
        else if (baseColor == null) baseColor = diffuse.Select(d => d!).ToArray();

        Sx? roughness = null;
        foreach (var n in trees.SelectMany(t => t))
        {
            if (!n.Is("add") || n.Args.Length != 2 || !n.Args.Any(a => Near(a, 0.0425))) continue;
            var prod = n.Args.First(a => !Near(a, 0.0425));
            if (!prod.Is("mul") || prod.Args.Length != 2 || !prod.Args.Any(a => Near(a, -0.0275))) continue;
            roughness = prod.Args.First(a => !Near(a, -0.0275));
            anchors.Add(n.Id);
            break;
        }
        if (roughness == null)
        {
            foreach (var n in trees.SelectMany(t => t))
            {
                if (!n.Is("add") || n.Args.Length != 2 || n.Args.FirstOrDefault(a => a.IsConst) is not { } y) continue;
                var r = (0.0425 - y.Float) / 0.0275;
                if (r < -1e-4 || r > 1 + 1e-4 || !Collect(n.Args.First(a => a != y)).Any(x => Near(x, -9.28))) continue;
                roughness = f.Float((float) Math.Clamp(r, 0, 1));
                anchors.Add(n.Id);
                break;
            }
        }

        var lit = new Dictionary<int, bool>();
        bool Lit(Sx term)
        {
            if (lit.TryGetValue(term.Id, out var known)) return known;
            return lit[term.Id] = ReadsLighting(term) || ReadsInfrastructure(term) || Collect(term).Any(n => anchors.Contains(n.Id));
        }
        var emissive = new Sx?[3];
        for (var c = 0; c < 3; c++)
        {
            var terms = new List<Sx>();
            void Flatten(Sx x)
            {
                if (!Lit(x)) terms.Add(x);
                else if (x.Is("add") && x.Args.Length == 2)
                {
                    Flatten(x.Args[0]);
                    Flatten(x.Args[1]);
                }
            }
            Flatten(color[c]);
            emissive[c] = terms.Count == 0 ? f.Float(0) : terms.Aggregate((a, b) => f.Op("add", a, b));
        }
        return (baseColor, metallic!, specular, roughness, emissive);
    }

    private static (Sx[] BaseColor, Sx Metallic, Sx Specular)? DecomposeF0(SxFactory f, Sx[] f0)
    {
        Sx? metallic = null;
        Sx? k = null;
        var baseColor = new Sx[f0.Length];
        for (var c = 0; c < f0.Length; c++)
        {
            var x = f0[c];
            if (!x.Is("add") || x.Args.Length != 2) return null;
            var matched = false;
            for (var side = 0; side < 2 && !matched; side++)
            {
                var kc = x.Args[side];
                var prod = x.Args[1 - side];
                if (!prod.Is("mul") || prod.Args.Length != 2) continue;
                for (var m = 0; m < 2 && !matched; m++)
                {
                    var mc = prod.Args[m];
                    var diff = prod.Args[1 - m];
                    if (!diff.Is("add") || diff.Args.Length != 2) continue;
                    for (var j = 0; j < 2; j++)
                    {
                        var negK = diff.Args[j];
                        var isNeg = negK.Is("neg") && negK.Args[0] == kc || negK.IsConst && kc.IsConst && MathF.Abs(negK.Float + kc.Float) < 1e-6f;
                        if (!isNeg) continue;
                        if (metallic != null && metallic != mc || k != null && k != kc) continue;
                        metallic = mc;
                        k = kc;
                        baseColor[c] = diff.Args[1 - j];
                        matched = true;
                        break;
                    }
                }
            }
            if (!matched) return null;
        }
        if (metallic == null || k == null) return null;
        Sx specular;
        if (k.IsConst) specular = f.Float(k.Float / 0.08f);
        else if (k.Is("mul") && k.Args.FirstOrDefault(a => a.IsConst && MathF.Abs(a.Float - 0.08f) < 1e-6f) is { } eight) specular = k.Args.First(a => a != eight);
        else specular = f.Op("div", k, f.Float(0.08f));
        return (baseColor, metallic, specular);
    }

    private static readonly string[] LightingResourcePrefixes =
    [
        "TranslucentBasePass.TranslucencyLightingVolume",
        "TranslucentBasePass.LumenParameters.",
        "TranslucentBasePass.Shared.Reflection.",
        "TranslucentBasePass.Shared.Forward.",
        "TranslucentBasePass.Shared.PlanarReflection.",
        "TranslucentBasePass.ForwardDirLightCloudShadow.",
        "TranslucentBasePass.VolumetricCloud",
        "TranslucentBasePass.AVSM.",
        "View.SkyIrradianceEnvironmentMap",
        "View.DistantSkyLightLutBufferSRV",
        "View.VolumetricLightmap",
        "OpaqueBasePass.Shared.",
        "OpaqueBasePass.PreIntegratedGF",
        "SingleLayerWater.",
        "VirtualShadowMap.",
        "ReflectionCapture"
    ];

    private static readonly HashSet<string> LightingViewMembers =
    [
        "View.SkyLightColor.x", "View.SkyLightColor.y", "View.SkyLightColor.z",
        "View.DirectionalLightColor.x", "View.DirectionalLightColor.y", "View.DirectionalLightColor.z"
    ];

    private static bool IsLightingSample(Sx n) => n.Kind == SxKind.Sample && n.Label != null && LightingResourcePrefixes.Any(p => n.Label.StartsWith(p));

    private static Sx? LightingSource(SxFactory f, Sx n)
    {
        if (IsLightingSample(n)) return f.Float(0);
        if (n.IsLeaf(MaterialShaderBinder.ViewCategory) && n.Label != null && LightingViewMembers.Contains(n.Label)) return f.Float(0);
        if (IsInfrastructureNode(n)) return f.Float(0);
        if (n.IsLeaf("in") && InputRegister(n, out _) is { } reg && reg.StartsWith("TEXCOORD"))
        {
            if (int.TryParse(reg["TEXCOORD".Length..], out var index) && index >= 4) return f.Float(0);
        }
        return null;
    }

    private static bool ReadsLighting(Sx root)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (IsLightingSample(n)) return true;
            foreach (var a in n.Args) stack.Push(a);
        }
        return false;
    }

    private static readonly HashSet<string> InfrastructureViewMembers =
    [
        "TranslatedWorldToClip", "WorldToClip", "ClipToWorld",
        "TranslatedWorldToView", "ViewToTranslatedWorld",
        "TranslatedWorldToCamera", "CameraToTranslatedWorld",
        "WorldToView", "ViewToWorld",
        "TranslatedWorldToCameraView", "CameraViewToTranslatedWorld",
        "ViewToPrevClip", "PrevProjection",
        "ScreenToWorld", "ScreenToTranslatedWorld",
        "MobileMultiviewShadowTransform",
        "VolumetricFogInvGridSize", "VolumetricFogGridZParams",
        "VolumetricLightmapWorldToUVScale", "VolumetricLightmapWorldToUVAdd",
        "VolumetricLightmapIndirectionTextureSize", "VolumetricLightmapBrickSize",
        "SharedBilinearClampedSampler", "SharedBilinearWrappedSampler",
        "SharedTrilinearClampedSampler", "SharedTrilinearWrappedSampler",
        "SVPositionToTranslatedWorld", "ScreenPositionScaleBias",
        "PrevScreenPositionScaleBias", "ViewRectMin",
        "IndirectLightingCacheShowFlag",
        "ReflectionCubemapMaxMip", "SkyBoxMul"
    ];

    private static bool IsInfrastructureNode(Sx n)
    {
        if (n.IsLeaf(MaterialShaderBinder.ViewCategory) && n.Label is { } view)
        {
            var name = view.StartsWith("View.") ? view[5..].Split('.', '[')[0] : "";
            if (InfrastructureViewMembers.Contains(name)) return true;
        }
        if (n.IsLeaf(MaterialShaderBinder.UniformCategory) && n.Label is { } ub)
        {
            var sep = ub.IndexOfAny(['.', '[']);
            var prefix = sep > 0 ? ub[..sep] : ub;
            if (prefix.StartsWith("ub", StringComparison.Ordinal) && prefix.Length <= 5) return true;
            if (prefix is "TranslucentBasePass" or "TranslucentDepthPass" or "OpaqueBasePass"
                or "MobileBasePass" or "ReflectionCapture" or "VelocityPass") return true;
        }
        if (n.Kind == SxKind.Sample && n.Label != null &&
            (n.Label.Contains("SceneDepthTexture") || n.Label.Contains("VolumetricFog") ||
             n.Label.Contains("ShadowDepth") || n.Label.Contains("ScreenSpaceAO"))) return true;
        return false;
    }

    private static bool ReadsInfrastructure(Sx root)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (IsInfrastructureNode(n)) return true;
            foreach (var a in n.Args) stack.Push(a);
        }
        return false;
    }

    /* The GBuffer's custom data target, as SetGBufferForShadingModel fills it (4.20 through 5.x):
     *   Subsurface, PreintegratedSkin, TwoSidedFoliage  rgb = sqrt(saturate(SubsurfaceColor)), a = Opacity
     *   SubsurfaceProfile                                rgb = the profile,                     a = Opacity
     *   ClearCoat                                        r = ClearCoat, g = ClearCoatRoughness
     *   Cloth                                            rgb = sqrt(saturate(FuzzColor)),       a = Cloth */
    private static void DecodeCustomData(SxFactory f, MaterialPinSet result, Sx[] custom)
    {
        if (custom.Length < 4) return;

        Sx Color(Sx x)
        {
            /* EncodeSubsurfaceColor is a square root; anything the compiler rearranged is squared back */
            if (x.Is("sqrt") && x.Args.Length == 1) return StripSaturate(x.Args[0])!;
            return f.Op("mul", x, x);
        }

        switch (result.ShadingModel)
        {
            case 2 or 3 or 6:
                result.Pins["SubsurfaceColor"] = custom.Take(3).Select(Color).ToArray();
                result.Pins["Opacity"] = [StripSaturate(custom[3])!];
                break;
            case 5:
                result.Pins["Opacity"] = [StripSaturate(custom[3])!];
                break;
            case 4:
                result.Pins["ClearCoat"] = [StripSaturate(custom[0])!];
                result.Pins["ClearCoatRoughness"] = [StripSaturate(custom[1])!];
                break;
            case 8:
                result.Pins["SubsurfaceColor"] = custom.Take(3).Select(Color).ToArray();
                result.Pins["ClearCoat"] = [StripSaturate(custom[3])!];
                break;
        }
    }

    private static Sx? AnchorValue(SxFactory f, Sx n, bool unlit)
    {
        if (!MaterialShaderBinder.TryAnchor(n, out var member, out var index)) return null;
        var anchor = MaterialShaderBinder.Anchors[member][index];
        return f.Float(anchor.Scale && unlit ? 0f : anchor.Default);
    }

    private static Sx[]? FindAnchored(Sx[] roots, string member, int components, Sx? zero = null)
    {
        var scaleIndex = Array.FindIndex(MaterialShaderBinder.Anchors[member], a => a.Scale);
        var found = new Sx?[components];
        var biasAlone = new bool[components];
        var scaleSeen = false;
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>(roots);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node.Id)) continue;
            foreach (var a in node.Args) stack.Push(a);
            if (MaterialShaderBinder.TryAnchor(node, out var am, out var ai) && am == member)
            {
                if (ai == scaleIndex) scaleSeen = true;
                else if (ai < components) biasAlone[ai] = true;
            }
            if (!node.Is("add") || node.Args.Length != 2) continue;
            for (var side = 0; side < 2; side++)
            {
                var bias = node.Args[side];
                var product = node.Args[1 - side];
                if (!MaterialShaderBinder.TryAnchor(bias, out var bm, out var bi) || bm != member || bi >= components) continue;
                if (!product.Is("mul") || product.Args.Length != 2) continue;
                for (var k = 0; k < 2; k++)
                    if (MaterialShaderBinder.TryAnchor(product.Args[k], out var sm, out var si) && sm == member && si == scaleIndex)
                        found[bi] ??= product.Args[1 - k];
            }
        }
        /* value * scale + bias with the value a constant 0 compiles to the bias alone: the scale is
         * then nowhere in the shader, which is how a zero (glass's roughness, say) is told apart */
        if (zero != null && !scaleSeen && found.All(x => x == null) && biasAlone.Any(b => b))
            return Enumerable.Repeat(zero, components).ToArray();

        return found.All(x => x == null) ? null : found.Select(x => x ?? found.First(y => y != null)!).ToArray();
    }

    private static string? InputRegister(Sx n, out int component)
    {
        component = -1;
        if (n.Kind != SxKind.Leaf || n.Op != "in" || n.Label == null) return null;
        var dot = n.Label.LastIndexOf('.');
        if (dot < 0 || dot != n.Label.Length - 2) return null;
        component = "xyzw".IndexOf(n.Label[^1]);
        return component < 0 ? null : n.Label[..dot];
    }

    private static string? FindFogInterpolant(Sx?[] color)
    {
        string? found = null;
        foreach (var c in color)
        {
            if (c == null) return null;
            string? candidate = null;
            var terms = c.Is("add") ? c.Args : [c];
            foreach (var term in terms)
            {
                if (!term.Is("mul")) continue;
                /* the factors of a product, nested products included (additive blending multiplies the
                 * color by Fog.a and Opacity, which the compiler may group with either side) */
                foreach (var a in Factors(term))
                    if (InputRegister(a, out var comp) is { } reg && comp == 3 && reg.StartsWith("TEXCOORD"))
                        candidate = reg;
            }
            if (candidate == null || (found != null && found != candidate)) return null;
            found = candidate;
        }
        return found;
    }

    private static IEnumerable<Sx> Factors(Sx x) => x.Is("mul") ? x.Args.SelectMany(Factors) : [x];

    private static Sx? FogIdentity(SxFactory f, Sx n, string fog)
    {
        if (InputRegister(n, out var c) != fog) return null;
        return f.Float(c == 3 ? 1 : 0);
    }

    /* Niagara sprites only pass a dynamic parameter through when the emitter binds one, and the pixel
     * shader falls back to 1 when the uniform's MaterialParamValidMask bit is clear. A material's
     * DynamicParameter node carries that fallback itself, so the mask reads as every slot bound. */
    private static Sx? SpriteUniform(SxFactory f, Sx n, string vertexFactory)
    {
        if (vertexFactory != "FNiagaraSpriteVertexFactory" || n.Kind != SxKind.Leaf || n.Label == null) return null;
        return n.Label == "NiagaraSpriteVF[11].z" ? f.Const(0xF) : null;
    }

    /* Vertex factories that don't read the GPU scene (Niagara sprites, water) bind the primitive as a
     * uniform buffer, FPrimitiveUniformShaderParameters, whose rows are named here the way the material
     * compiler reads them through GetPrimitiveData. Positions are stored split in two (a tile and an
     * offset, or a high and a low float) and are matched as the sum the shader rebuilds them with. */
    private static bool PrimitiveRow(Sx n, out int row, out int c)
    {
        row = c = -1;
        if (n.Kind != SxKind.Leaf || n.Op != MaterialShaderBinder.UniformCategory || n.Label is not { } label) return false;
        if (!label.StartsWith("Primitive[") || label.Length < 4 || label[^2] != '.') return false;
        var close = label.IndexOf(']');
        if (close < 0 || !int.TryParse(label["Primitive[".Length..close], out row)) return false;
        c = "xyzw".IndexOf(label[^1]);
        return c >= 0;
    }

    private static bool OnlyRow(Sx n, int row, int c)
    {
        if (n.IsConst) return true;
        if (PrimitiveRow(n, out var r, out var k)) return r == row && (c < 0 || k == c);
        return n.Kind == SxKind.Op && n.Args.Length > 0 && n.Args.All(a => OnlyRow(a, row, c));
    }

    private static Sx? SplitPosition(Sx part, int highRow, int lowRow, out int c)
    {
        c = -1;
        /* tile * UE_LWC_RENDER_TILE_SIZE, or the high float as it is */
        if (PrimitiveRow(part, out var r, out c) && r == highRow) return part;
        if (part.Is("mul") && part.Args.Length == 2)
            foreach (var (a, b) in new[] { (part.Args[0], part.Args[1]), (part.Args[1], part.Args[0]) })
                if (a.IsConst && Math.Abs(a.Float - 2097152f) < 1f && PrimitiveRow(b, out r, out c) && r == highRow)
                    return b;
        return null;
    }

    private static Sx? PrimitiveUniform(SxFactory f, Sx n)
    {
        Sx Field(string name) => f.Leaf(MaterialShaderBinder.PrimitiveCategory, 0, 0, 0, "Primitive." + name);
        const string axes = "xyz";

        if (n.Is("add") && n.Args.Length == 2)
        {
            foreach (var (a, b) in new[] { (n.Args[0], n.Args[1]), (n.Args[1], n.Args[0]) })
            {
                if (!PrimitiveRow(b, out var lowRow, out var lc) || lc > 2) continue;
                /* ObjectWorldPosition (rows 23, 24) and ActorWorldPosition (25, 26) */
                if ((lowRow == 24 || lowRow == 26) && SplitPosition(a, lowRow - 1, lowRow, out var hc) != null && hc == lc)
                    return Field((lowRow == 24 ? "ObjectWorldPositionHigh." : "ActorWorldPositionHigh.") + axes[lc]);
                /* The local origin: PositionHigh (row 1), kept to the tile it falls in, plus the
                 * translation row of LocalToRelativeWorld (row 5) */
                if (lowRow == 5 && OnlyRow(a, 1, lc) && !a.IsConst)
                    return Field("LocalOrigin." + axes[lc]);
            }
        }

        /* Large-world math carries the tile PositionHigh falls in on its own; the local origin above
         * already stands for the whole position, so that tile adds nothing */
        if (n.Is("round_ne") && n.Args.Length == 1 && OnlyRow(n.Args[0], 1, -1)) return f.Float(0);

        if (!PrimitiveRow(n, out var row, out var k)) return null;
        var axis = "xyzw"[k];
        return (row, k) switch
        {
            /* Flags, read as none set, as the GPU scene path does (BindStructuredLoad) */
            (0, 0) => f.Int(0),
            (>= 2 and <= 4, _) => Field($"LocalToWorld.M[{row - 2}].{axis}"),
            (5, < 3) => Field("LocalOrigin." + axis),
            (>= 6 and <= 8, _) => Field($"WorldToLocal.M[{row - 6}].{axis}"),
            (22, < 3) => Field("InvNonUniformScale." + axis),
            (22, 3) => Field("ObjectBoundsX"),
            (23, 3) => Field("ObjectRadius"),
            (27, < 3) => Field("ObjectOrientation." + axis),
            (28, _) => Field("NonUniformScale." + axis),
            (29, < 3) => Field("PreSkinnedLocalBoundsMin." + axis),
            (30, < 3) => Field("PreSkinnedLocalBoundsMax." + axis),
            (32, < 3) => Field("LocalObjectBoundsMin." + axis),
            (32, 3) => Field("ObjectBoundsY"),
            (33, < 3) => Field("LocalObjectBoundsMax." + axis),
            (33, 3) => Field("ObjectBoundsZ"),
            (34, < 3) => Field("InstanceLocalBoundsCenter." + axis),
            (35, < 3) => Field("InstanceLocalBoundsExtent." + axis),
            (>= 41, _) => Field($"CustomPrimitiveData[{row - 41}].{axis}"),
            _ => null
        };
    }

    private static Sx? TangentBasisIdentity(SxFactory f, Sx n, string vertexFactory)
    {
        if (n.Kind != SxKind.Leaf || n.Op != "in" || n.Label == null) return null;
        var parts = n.Label.Split('.');
        if (parts.Length != 2 || parts[1].Length != 1) return null;
        var c = "xyzw".IndexOf(parts[1][0]);

        /* Sprites keep the tangent basis's first and last rows in xyz; the first row's w is the
         * sub-image blend, which is no part of the basis */
        if (SpriteFactories.Contains(vertexFactory))
        {
            if (c > 2) return null;
            return parts[0] switch
            {
                "TANGENTX" or "TANGENTTOWORLD0" or "TEXCOORD10" => f.Float(c == 0 ? 1 : 0),
                "TANGENTZ" or "TANGENTTOWORLD2" or "TEXCOORD11" => f.Float(c == 2 ? 1 : 0),
                _ => null
            };
        }

        return parts[0] switch
        {
            "TEXCOORD10" => f.Float(c == 0 ? 1 : 0),
            "TEXCOORD11" => f.Float(c is 2 or 3 ? 1 : 0),
            _ => null
        };
    }
}
