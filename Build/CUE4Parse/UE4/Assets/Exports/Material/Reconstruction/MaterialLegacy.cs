// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using CUE4Parse.UE4.Assets.Exports.Material.Legacy;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Shaders.Dxbc;

using CUE4Parse.UE4.Versions;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* Reconstruction of a material cooked by UE 4.20 to 4.24, from the shader maps the legacy reader kept.
 *
 * The analysis itself is the one modern materials get. What differs is around it: the shaders come from
 * the legacy records, the material uniform buffer is laid out by 4.20's rules rather than by preshaders,
 * the View buffer has 4.20's layout, and the material's texture list is not saved and is rebuilt. */
public static class MaterialLegacy
{
    private static readonly ConditionalWeakTable<UniformLayoutDump, Dictionary<string, EngineShaderProfile>> DumpedProfiles = new();

    public static EngineShaderProfile ProfileFor(LegacyMaterialResource resource, UniformLayoutDump? dump = null, EGame? game = null)
    {
        var nearest = resource.Format.Nearest == LegacyShaderMapFormat.UE416 ? EngineShaderProfile.UE416 : EngineShaderProfile.UE420;
        if (dump == null) return game is { } g ? nearest.WithView(g) : nearest;
        var profiles = DumpedProfiles.GetOrCreateValue(dump);
        lock (profiles)
        {
            if (!profiles.TryGetValue(nearest.Name, out var profile)) profiles[nearest.Name] = profile = nearest.WithLayouts(dump);
            return profile;
        }
    }

    public static LegacyMaterialResource? FindResource(UMaterialInterface material)
    {
        var resources = material switch
        {
            UMaterial m => m.LegacyMaterialResources,
            UMaterialInstance i => i.LegacyMaterialResources,
            _ => null
        };
        /* PCD3D_SM5 */
        return resources?.FirstOrDefault(r => r.Platform == 0);
    }

    public static MaterialPinSet? Analyze(UMaterialInterface material)
    {
        if (FindResource(material) is not { } resource) return null;

        var dump = UniformLayoutDump.For(material.Owner?.Provider);
        var profile = ProfileFor(resource, dump, material.Owner?.Provider?.Versions.Game);
        var set = CreateExpressionSet(resource);
        var hasUniforms = resource.Vectors.Length + resource.Scalars.Length > 0;

        var candidates = new List<(int Index, DxbcShader Shader, DxbcProgram Program, LegacyShader Source)>();
        for (var i = 0; i < resource.Shaders.Count; i++)
        {
            var source = resource.Shaders[i];
            /* Pipelines are the depth and velocity passes, which never have the material's outputs */
            if (source.Pipeline.Length > 0) continue;
            if (source.Code is not { } code) continue;

            var shader = DxbcShader.TryParse(code);
            if (shader == null || !shader.IsPixelShader || shader.IsDxil) continue;
            candidates.Add((i, shader, DxbcProgram.Decode(shader.Program), source));
        }

        if (candidates.Count == 0) return null;
        if (hasUniforms && candidates.Any(c => c.Shader.FindUniformBuffer("Material") >= 0))
            candidates.RemoveAll(c => c.Shader.FindUniformBuffer("Material") < 0);

        /* 4.20's passes have no pass uniform buffer to tell them apart by, so the base pass is told by its
         * shader type */
        /* A post-process material is drawn by its own pass; whatever base pass or shadow shaders it has
         * besides (Water_drops is also usable on meshes) never see what the post-process graph does */
        if (IsPostProcess(material) && candidates.Any(c => IsPostProcessPass(c.Source)))
            candidates.RemoveAll(c => !IsPostProcessPass(c.Source));
        else if (candidates.Any(c => IsBasePass(c.Source)))
            candidates.RemoveAll(c => !IsBasePass(c.Source));

        var sprite = MaterialShaderAnalyzer.SpriteFactories.FirstOrDefault(f => candidates.Any(c => c.Source.VertexFactory == f));
        if (sprite != null) candidates.RemoveAll(c => c.Source.VertexFactory != sprite);

        /* The volumetric lightmap variant is preferred: with static lighting allowed 4.20 has no channel for
         * ambient occlusion and multiplies it into the indirect lighting instead, so only a variant that
         * has indirect lighting keeps it. Its lighting is taken out again (LightingSource). */
        var chosen = candidates
            .OrderByDescending(c => c.Shader.Outputs.Count(o => o.SemanticName.Equals("SV_Target", StringComparison.OrdinalIgnoreCase)))
            .ThenBy(c => c.Source.VertexFactory == "FLocalVertexFactory" ? 0 : 1)
            .ThenBy(c => profile.BasePassRank(c.Source.Type))
            .ThenBy(c => c.Program.Instructions.Count)
            .First();

        var pins = MaterialShaderAnalyzer.AnalyzeShader(chosen.Shader, chosen.Program, set, chosen.Index, chosen.Source.VertexFactory, profile, postProcess: IsPostProcessPass(chosen.Source), looseTextures: chosen.Source.LooseTextures);
        pins.BufferMap = resource.BuildBufferMap();
        pins.ReferencedTextures = RebuildTextureReferences(material, resource);
        pins.Warnings.Add($"read from a UE {profile.Name} shader map ({chosen.Source.Type}, {chosen.Source.VertexFactory})");
        if (dump != null) pins.Warnings.Add($"uniform buffer layouts taken from the game's {UniformLayoutDump.FileName}");
        if (!resource.Format.IsKnown) pins.Warnings.Add($"shader map layout detected as {resource.Format.Describe()}");
        if (chosen.Source.LooseTextureLayout is { Length: > 0 } layout && layout != LegacyShader.DefaultLooseTextureLayout) pins.Warnings.Add($"shader record layout detected as {layout}");

        /* Refraction is drawn by a pass of its own, which the base pass knows nothing of */
        if (UsesDistortion(material) && FindDistortionShader(resource, chosen.Source) is { } distortion)
            MaterialShaderAnalyzer.AnalyzeDistortion(pins, distortion.Shader, distortion.Program, distortion.Source.LooseTextures);

        if (FindVertexShader(resource, chosen.Source) is { } vertex)
            MaterialShaderAnalyzer.AnalyzeVertexShader(pins, vertex.Shader, vertex.Program);
        return pins;
    }

    /* 4.20's local vertex factory fetches its vertex data itself, by SV_VertexID (LocalVertexFactory.ush,
     * MANUAL_VERTEX_FETCH), from the buffers of FLocalVertexFactoryUniformShaderParameters: r0 the texture
     * coordinates, VertexFetch_Parameters.y of them a vertex, and r2 the colours, stored BGRA. A vertex
     * shader reads them for its own use where it doesn't hand them on, and they are named here as the
     * inputs they would be. */
    public static Sx? VertexFetch(SxFactory f, Sx n)
    {
        if (n.Kind != SxKind.Sample || n.Op != "ld" || n.Args.Length == 0) return null;
        var index = n.Args[0];
        switch (n.Label)
        {
            /* VertexFetch_TexCoordBuffer[NumTexCoords * (VertexOffset + VertexId) + min(k, NumTexCoords - 1)] */
            case "LocalVF.r0" when n.C < 2 && TexCoordIndex(index) is { } k:
            {
                var component = k % 2 * 2 + n.C;
                return f.Leaf("in", k / 2, component, 0, $"TEXCOORD{k / 2}.{"xyzw"[component]}");
            }
            /* VertexFetch_ColorComponentsBuffer[(VertexOffset + VertexId) & ColorIndexMask].bgra */
            case "LocalVF.r2" when index.Is("and") && index.Args.Any(IsVertexIndex):
            {
                var component = n.C switch { 0 => 2, 2 => 0, var c => c };
                return f.Leaf("in", -1, component, 0, $"COLOR.{"xyzw"[component]}");
            }
        }
        return null;
    }

    private static bool IsVertexIndex(Sx n) => n.Is("iadd") && n.Args.Any(a => a.Kind == SxKind.Leaf && a.Label?.StartsWith("SV_VertexID") == true);

    private static int? TexCoordIndex(Sx index)
    {
        static bool Stride(Sx n) => n.Is("imul") && n.Args.Any(IsVertexIndex) && n.Args.Any(a => a.Kind == SxKind.Leaf && a.Label == "LocalVF[0].y");
        if (Stride(index)) return 0;
        if (!index.Is("iadd") || index.Args.Length != 2) return null;
        var stride = index.Args.FirstOrDefault(Stride);
        var offset = index.Args.FirstOrDefault(a => a != stride);
        if (stride == null || offset == null) return null;
        if (offset.IsConst) return offset.Int;
        /* The clamp to the mesh's coordinate count: min(k, NumTexCoords - 1) */
        if (offset.Op is "umin" or "imin" && offset.Args.FirstOrDefault(a => a.IsConst) is { } k) return k.Int;
        return null;
    }

    /* The base pass vertex shader compiled beside the chosen pixel shader: the same vertex factory, and the
     * same lighting policy where there is one (TBasePassPS<Policy> pairs with TBasePassVS<Policy>) */
    private static (DxbcShader Shader, DxbcProgram Program)? FindVertexShader(LegacyMaterialResource resource, LegacyShader pixel)
    {
        var policy = pixel.Type.StartsWith("TBasePassPS") ? "TBasePassVS" + pixel.Type["TBasePassPS".Length..] : null;
        var vertex = resource.Shaders
            .Where(s => s.Pipeline.Length == 0 && s.VertexFactory == pixel.VertexFactory && s.Type.StartsWith("TBasePassVS"))
            .OrderBy(s => s.Type == policy ? 0 : 1)
            .Select(s => s.Code is { } code ? DxbcShader.TryParse(code) : null)
            .FirstOrDefault(s => s is { IsDxil: false, ProgramType: 1 });
        return vertex == null ? null : (vertex, DxbcProgram.Decode(vertex.Program));
    }

    /* The engine's own terms in a 4.20 base pass that the modern rewrites do not know */
    public static Sx? EngineIdiom(SxFactory f, Sx n)
    {
        /* The two-sided sign carries the primitive's determinant sign: reconstructed for a primitive that
         * is not mirrored */
        if (n.IsLeaf(MaterialShaderBinder.UniformCategory) && n.Label == "Primitive.LocalToWorldDeterminantSign") return f.Float(1);
        return null;
    }

    /* A 4.20 post-process material pass (PostProcessMaterialShaders.usf, POST_PROCESS_MATERIAL_UV_POLICY 0):
     * the material's texture coordinates are the viewport UV, (SvPosition - ViewportRect.xy) * ViewportSize.zw,
     * from the pass's own globals (ViewportSize at c24, ViewportRect at c25, PostProcessCommon.ush), and the
     * one engine texture is PostprocessInput0, which a Scene Texture node reads (SceneTextureLookup case 14). */
    public static Sx? PostProcessIdiom(SxFactory f, MaterialShaderBinder binder, Sx n)
    {
        if (n.Is("mul") && n.Args.Length == 2)
        {
            for (var i = 0; i < 2; i++)
            {
                var row = n.Args[i].B;
                if (!(IsGlobal(n.Args[i], 24) || IsGlobal(n.Args[i], 38)) || n.Args[i].C < 2) continue;
                var lane = n.Args[i].C - 2;
                var other = n.Args[1 - i];
                var negate = other.Is("neg");
                if (negate) other = other.Args[0];
                if (!IsPixelPosition(other, lane, row == 24 ? 25 : 37)) continue;
                var uv = f.Leaf("in", 0, lane, 0, $"TEXCOORD0.{"xy"[lane]}");
                return negate ? f.Op("neg", uv) : uv;
            }
        }

        /* Screen Position's ViewportUV: (SvPosition - View.ViewRectMin) * View.ViewSizeAndInvSize.zw */
        if (n.Is("mul") && n.Args.Length == 2)
        {
            for (var i = 0; i < 2; i++)
            {
                var size = n.Args[i];
                if (!size.IsLeaf(MaterialShaderBinder.ViewCategory) || size.Label is not ("View.ViewSizeAndInvSize.z" or "View.ViewSizeAndInvSize.w")) continue;
                var lane = size.Label[^1] == 'z' ? 0 : 1;
                var other = n.Args[1 - i];
                var negate = other.Is("neg");
                if (negate) other = other.Args[0];
                if (!IsViewPixelPosition(other, lane)) continue;
                var uv = f.Leaf(MaterialGraphEmitter.EngineCategory, lane, 0, 0, "ViewportUV");
                return negate ? f.Op("neg", uv) : uv;
            }
        }

        if (n.Kind == SxKind.Sample && binder.MaterialTexture(n.A) == null && (string.IsNullOrEmpty(n.Label) || n.Label == PostProcessInput0))
        {
            /* After the TAA upsample (HighEnd1) the viewport UV is moved into the scene colour buffer,
             * ViewportUV * SceneColorBufferUVViewport.xy + .zw (c27), and clamped to PostprocessInput0MinMax:
             * both are the node's own work, not the material's */
            var args = n.Args.Select((a, i) => i < 2 ? SceneColorUV(a, i) : a).ToArray();
            if (n.Label == PostProcessInput0 && args.SequenceEqual(n.Args)) return null;
            return f.Sample(n.Op, n.A, n.B, n.C, args, PostProcessInput0);
        }

        return null;
    }

    private static Sx SceneColorUV(Sx x, int lane)
    {
        /* clamp(uv, MinMax.xy, MinMax.zw) */
        while (x.Is("min") || x.Is("max"))
        {
            if (x.Args.Length != 2) break;
            var bound = x.Args.FirstOrDefault(a => a.IsLeaf(MaterialShaderBinder.UniformCategory) && a.A == 0);
            if (bound == null) break;
            x = x.Args.First(a => a != bound);
        }
        if (!x.Is("add") || x.Args.Length != 2) return x;
        for (var i = 0; i < 2; i++)
        {
            var bias = x.Args[i];
            var scaled = x.Args[1 - i];
            if (!scaled.Is("mul") || scaled.Args.Length != 2) continue;
            for (var k = 0; k < 2; k++)
            {
                if (IsGlobal(bias, 27) && bias.C == lane + 2 && IsGlobal(scaled.Args[k], 27) && scaled.Args[k].C == lane) return scaled.Args[1 - k];
                /* 4.25 on: PostProcessInput_0_UVViewportMin (c4) + ViewportUV * PostProcessInput_0_UVViewportSize (c5) */
                if (IsGlobal(bias, 4) && bias.C == lane && IsGlobal(scaled.Args[k], 5) && scaled.Args[k].C == lane) return scaled.Args[1 - k];
            }
        }
        return x;
    }

    private static bool IsViewPixelPosition(Sx x, int lane)
    {
        if (!x.Is("add") || x.Args.Length != 2) return false;
        for (var i = 0; i < 2; i++)
        {
            var position = x.Args[i];
            var offset = x.Args[1 - i];
            if (position.Kind != SxKind.Leaf || position.Op != "in" || !string.Equals(position.Label, $"SV_POSITION.{"xy"[lane]}", StringComparison.OrdinalIgnoreCase)) continue;
            if (offset.Is("neg") && offset.Args[0].IsLeaf(MaterialShaderBinder.ViewCategory) && offset.Args[0].Label == $"View.ViewRectMin.{"xy"[lane]}") return true;
        }
        return false;
    }

    public const string PostProcessInput0 = "PostprocessInput0";

    /* The pass's own globals: an unnamed buffer 0, which the binder labels ub0 when it has no name at all */
    private static bool IsGlobal(Sx x, int row) => x.IsLeaf(MaterialShaderBinder.UniformCategory) && x.A == 0 && x.B == row && x.Label?.Split('[')[0] is null or "" or "ub0" or "$Globals";

    /* SvPosition - ViewportRect.xy: the pixel position in the viewport (ViewportRect is a uint4). 4.25 on
     * keep the pass's PostProcessOutput_ViewportMin at c37 and its ViewportSizeInverse in c38.zw. */
    private static bool IsPixelPosition(Sx x, int lane, int rectRow = 25)
    {
        if (!x.Is("add") || x.Args.Length != 2) return false;
        for (var i = 0; i < 2; i++)
        {
            var position = x.Args[i];
            var offset = x.Args[1 - i];
            if (position.Kind != SxKind.Leaf || position.Op != "in" || !string.Equals(position.Label, $"SV_POSITION.{"xy"[lane]}", StringComparison.OrdinalIgnoreCase)) continue;
            if (offset.Is("neg") && offset.Args[0].Is("utof") && IsGlobal(offset.Args[0].Args[0], rectRow) && offset.Args[0].Args[0].C == lane) return true;
        }
        return false;
    }

    /* and(condition, value): fxc's form of condition ? value : 0 */
    public static Sx? MaskedValue(SxFactory f, Sx n)
    {
        if (!n.Is("and") || n.Args.Length != 2) return null;
        var (a, b) = (n.Args[0], n.Args[1]);
        if (SxFactory.IsMask(a) && !SxFactory.IsMask(b)) return f.Select(a, b, f.Float(0));
        if (SxFactory.IsMask(b) && !SxFactory.IsMask(a)) return f.Select(b, a, f.Float(0));
        return null;
    }

    private static readonly string[] LightingPrefixes =
    [
        "View.VolumetricLightmap",
        "View.SkyBentNormal",
        "View.DirectionalLightShadowing",
        "View.SkyIrradianceEnvironmentMap",
        "View.SkyLightColor",
        "PrecomputedLightingBuffer",
        "TranslucentBasePass.TranslucencyLightingVolume",
        "TranslucentBasePass.SSR.",
        "TranslucentBasePass.Shared.Fog.",
        "TranslucentBasePass.Shared.Forward",
        "TranslucentBasePass.Shared.Reflection.",
        "OpaqueBasePass.Shared.Forward",
        "OpaqueBasePass.Shared.Reflection."
    ];

    /* 4.20's precomputed lighting: the volumetric lightmap, the sky light and the per-object lighting buffer */
    public static Sx? LightingSource(SxFactory f, Sx n)
    {
        if (n.Kind is SxKind.Sample or SxKind.Leaf && n.Label != null && LightingPrefixes.Any(p => n.Label.StartsWith(p, StringComparison.Ordinal)))
            return f.Float(0);
        return null;
    }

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

    private static bool IsUnit(Sx n, int sign) => n.IsConst && (n.IsFloat(sign) || n.Int == sign);

    private static bool ReadsFrontFace(Sx n) => Reads(n, x => x.Kind == SxKind.Leaf && x.Op == "in" && x.Label?.StartsWith("SV_IsFrontFace") == true);

    /* The sign as a select, or as the compare and pick the compiler fuses into one (a != b ? 1 : -1) */
    private static bool IsFrontFaceSign(Sx n) =>
        (n.Is("select") && n.Args.Length == 3 && IsUnit(n.Args[1], 1) && IsUnit(n.Args[2], -1) && ReadsFrontFace(n.Args[0]))
        || (n.Args.Length == 4 && (n.Is("ine") || n.Is("ieq") || n.Is("ne") || n.Is("eq")) && IsUnit(n.Args[2], 1) && IsUnit(n.Args[3], -1)
            && (ReadsFrontFace(n.Args[0]) || ReadsFrontFace(n.Args[1])));

    /* A two-sided material's normal is flipped for back faces by the engine, which is no part of the
     * material */
    public static Sx StripTwoSidedSign(SxFactory f, Sx x)
    {
        if (IsFrontFaceSign(x)) return f.Float(1);
        if (!x.Is("mul")) return x;
        if (IsFrontFaceSign(x.Args[0])) return StripTwoSidedSign(f, x.Args[1]);
        if (IsFrontFaceSign(x.Args[1])) return StripTwoSidedSign(f, x.Args[0]);
        var a = StripTwoSidedSign(f, x.Args[0]);
        var b = StripTwoSidedSign(f, x.Args[1]);
        return a == x.Args[0] && b == x.Args[1] ? x : f.Op("mul", a, b);
    }

    /* GBufferC.a with static lighting allowed: EncodeIndirectIrradiance(IndirectIrradiance * AO) plus a
     * dither. The material's AO is the part of the product that is not lighting. */
    public static Sx AmbientOcclusion(SxFactory f, Sx? x, List<string> warnings)
    {
        if (x == null) return f.Float(1);
        if (x.IsConst) return x;

        bool IsLighting(Sx n) => n.Kind is SxKind.Sample or SxKind.Leaf && n.Label != null && LightingPrefixes.Any(p => n.Label.StartsWith(p, StringComparison.Ordinal));
        bool ReadsPosition(Sx n) => Reads(n, i => i.Kind == SxKind.Leaf && i.Op == "in" && i.Label?.StartsWith("SV_Position") == true);

        /* The dither: (PseudoRandom(SvPosition) - 0.5) / 255, made of the pixel position (and in later
         * versions the frame index) alone. 4.20 adds it to the encoded value; a 4.2x material whose AO
         * the compiler folded to a constant writes nothing else, so all that is left is the default. */
        bool IsDitherInput(Sx n) => n.Kind == SxKind.Sample || n.Kind == SxKind.Leaf
            && !(n.Op == "in" && n.Label?.StartsWith("SV_Position") == true)
            && n.Label?.Contains("StateFrameIndex", StringComparison.Ordinal) != true;
        bool IsDither(Sx n) => ReadsPosition(n) && !Reads(n, IsDitherInput);

        if (IsDither(x)) return f.Float(1);

        var encoded = x;
        while (encoded.Is("add") && encoded.Args.Length == 2 && encoded.Args.Count(IsDither) == 1)
            encoded = encoded.Args.First(a => !IsDither(a));
        if (encoded.IsConst) return encoded;

        /* EncodeIndirectIrradiance: log2(L + 1/256) / 16 + 0.5 */
        var log = Find(encoded, n => n.Is("log"));
        if (log == null && !Reads(encoded, IsLighting))
            return StripMultiBounce(encoded.Is("saturate") ? encoded.Args[0] : encoded);
        if (log == null || !log.Args[0].Is("add"))
        {
            warnings.Add("ambient occlusion not recovered: the GBuffer does not hold it in the form 4.20 encodes it");
            return f.Float(1);
        }

        var product = log.Args[0].Args.FirstOrDefault(a => !a.IsConst);
        if (product == null) return f.Float(1);

        /* IndirectIrradiance * AO: the factors that are not lighting are the AO */
        var factors = new List<Sx>();
        void Flatten(Sx n)
        {
            if (n.Is("mul")) foreach (var a in n.Args) Flatten(a);
            else factors.Add(n);
        }
        Flatten(product);

        var material = factors.Where(a => !Reads(a, IsLighting)).ToList();
        /* Nothing but lighting: the AO was 1 and folded away */
        if (material.Count == 0) return f.Float(1);
        if (material.Count == factors.Count)
        {
            warnings.Add("ambient occlusion not recovered: no lighting term to separate it from");
            return f.Float(1);
        }

        var ao = material.Aggregate((a, b) => f.Op("mul", a, b));
        return StripMultiBounce(ao);
    }

    /* AOMultiBounce(albedo, AO) = max(AO, ((AO * a + b) * AO + c) * AO), with an AO of 1 folded to
     * max(1, a + b + c) */
    private static Sx StripMultiBounce(Sx x)
    {
        if (!x.Is("max") || x.Args.Length != 2) return x;
        var (a, b) = (x.Args[0], x.Args[1]);
        if (a.IsConst) return a;
        if (b.IsConst) return b;
        if (Reads(b, n => n == a) && b.Is("mul")) return a;
        if (Reads(a, n => n == b) && a.Is("mul")) return b;
        return x;
    }

    private static Sx? Find(Sx root, Func<Sx, bool> predicate)
    {
        var seen = new HashSet<int>();
        var queue = new Queue<Sx>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var n = queue.Dequeue();
            if (!seen.Add(n.Id)) continue;
            if (predicate(n)) return n;
            foreach (var a in n.Args) queue.Enqueue(a);
        }
        return null;
    }

    private static bool IsBasePass(LegacyShader shader) => shader.Type.StartsWith("TBasePassPS", StringComparison.Ordinal);

    /* FPostProcessMaterialPS<bHighEnd>, which 4.20 names FFPostProcessMaterialPS_HighEnd0/1 */
    private static bool IsPostProcessPass(LegacyShader shader) => shader.Type.Contains("PostProcessMaterialPS", StringComparison.Ordinal);

    private static bool UsesDistortion(UMaterialInterface material)
        => MaterialGraphEmitter.BaseMaterial(material)?.GetOrDefault<bool>("bUsesDistortion") == true;

    private static (DxbcShader Shader, DxbcProgram Program, LegacyShader Source)? FindDistortionShader(LegacyMaterialResource resource, LegacyShader pixel)
    {
        foreach (var source in resource.Shaders)
        {
            if (!source.Type.StartsWith("TDistortionMeshPS", StringComparison.Ordinal) || source.VertexFactory != pixel.VertexFactory) continue;
            if (source.Code is not { } code || DxbcShader.TryParse(code) is not { IsPixelShader: true, IsDxil: false } shader) continue;
            return (shader, DxbcProgram.Decode(shader.Program), source);
        }
        return null;
    }

    private static bool IsPostProcess(UMaterialInterface material)
        => MaterialGraphEmitter.BaseMaterial(material)?.GetOrDefault<FName>("MaterialDomain").Text.Contains("PostProcess") == true;

    /* The binder only reads the texture parameter groups (and the external texture and virtual texture
     * counts) of an expression set, so that is all the stand-in carries. The types have no constructors
     * but their memory image readers, hence the uninitialised objects. */
    public static FUniformExpressionSet CreateExpressionSet(LegacyMaterialResource resource)
    {
        var set = (FUniformExpressionSet) RuntimeHelpers.GetUninitializedObject(typeof(FUniformExpressionSet));
        /* Standard2D, Cube, Array2D, Volume: the order 4.20 puts their textures and samplers in */
        set.UniformTextureParameters =
        [
            resource.Textures2D.Select(TextureParameter).ToArray(),
            resource.TexturesCube.Select(TextureParameter).ToArray(),
            [],
            resource.TexturesVolume.Select(TextureParameter).ToArray()
        ];
        set.UniformExternalTextureParameters = resource.TexturesExternal
            .Select(_ => (FMaterialExternalTextureParameterInfo) RuntimeHelpers.GetUninitializedObject(typeof(FMaterialExternalTextureParameterInfo)))
            .ToArray();
        set.VTStacks = [];
        return set;
    }

    private static readonly FieldInfo ParameterInfoField = typeof(FMaterialBaseParameterInfo).GetField(nameof(FMaterialBaseParameterInfo.ParameterInfo))!;

    private static FMaterialTextureParameterInfo TextureParameter(LegacyTextureExpression texture)
    {
        var info = (FMemoryImageMaterialParameterInfo) RuntimeHelpers.GetUninitializedObject(typeof(FMemoryImageMaterialParameterInfo));
        info.Name = new FName(texture.ParameterName ?? "None");
        info.Index = texture.ParameterIndex;
        info.Association = (EMaterialParameterAssociation) texture.Association;

        var parameter = (FMaterialTextureParameterInfo) RuntimeHelpers.GetUninitializedObject(typeof(FMaterialTextureParameterInfo));
        ParameterInfoField.SetValue(parameter, info);
        parameter.TextureIndex = texture.TextureIndex;
        parameter.SamplerSource = (ESamplerSourceMode) texture.SamplerSource;
        return parameter;
    }

    /* A texture index points into UMaterial::ExpressionTextureReferences, which 4.20 does not save: it is
     * rebuilt on load from the expressions, each texture once, the material's own expressions first and
     * then those of the functions it calls. A cooked material keeps the texture expressions, so the list is
     * rebuilt the same way. Where a texture parameter's slot then names a different texture than the
     * parameter's expression holds, the parameter is believed. */
    public static FPackageIndex[] RebuildTextureReferences(UMaterialInterface material, LegacyMaterialResource resource)
    {
        var list = new List<FPackageIndex>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byParameter = new Dictionary<string, FPackageIndex>(StringComparer.OrdinalIgnoreCase);
        var functions = new List<UObject>();
        var visitedFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(FPackageIndex texture)
        {
            if (texture.IsNull || texture.ResolvedObject is not { } resolved) return;
            if (seen.Add(resolved.GetPathName())) list.Add(texture);
        }

        void Walk(IEnumerable<FPackageIndex> expressions)
        {
            foreach (var index in expressions)
            {
                if (index.IsNull || !index.TryLoad(out UObject expression)) continue;

                if (expression.TryGetValue(out FPackageIndex texture, "Texture"))
                {
                    Add(texture);
                    if (expression.TryGetValue(out FName name, "ParameterName") && !name.IsNone)
                        byParameter.TryAdd(name.Text, texture);
                }

                if (expression.TryGetValue(out FPackageIndex function, "MaterialFunction") &&
                    function.TryLoad(out UObject loaded) && visitedFunctions.Add(loaded.GetPathName()))
                    functions.Add(loaded);
            }
        }

        /* An instance's own permutation is compiled from its base material's expressions, so its
         * texture indices point into the base material's list */
        if (MaterialGraphEmitter.BaseMaterial(material) is { } m) Walk(m.Expressions);

        for (var i = 0; i < functions.Count; i++)
        {
            if (functions[i].TryGetValue(out FPackageIndex[] expressions, "FunctionExpressions")) Walk(expressions);
        }

        foreach (var texture in resource.Textures2D.Concat(resource.TexturesCube).Concat(resource.TexturesVolume))
        {
            if (texture.ParameterName is not { } name || texture.TextureIndex < 0) continue;
            if (!byParameter.TryGetValue(name, out var expected)) continue;

            while (list.Count <= texture.TextureIndex) list.Add(new FPackageIndex());
            list[texture.TextureIndex] = expected;
        }

        /* The rebuilt list can come out shorter than the one the shaders were compiled against, when 4.20
         * held something in it that the cooked expressions no longer show. A slot past the end, or an
         * empty one, then takes in order whatever texture the expressions hold that no other slot reads. */
        var indices = resource.Textures2D.Concat(resource.TexturesCube).Concat(resource.TexturesVolume)
            .Select(t => t.TextureIndex).Where(i => i >= 0).Distinct().OrderBy(i => i).ToList();
        var leftover = new Queue<FPackageIndex>(list.Where((t, i) => !t.IsNull && !indices.Contains(i)));
        foreach (var index in indices)
        {
            if (index < list.Count && !list[index].IsNull) continue;
            if (leftover.Count == 0) break;
            while (list.Count <= index) list.Add(new FPackageIndex());
            list[index] = leftover.Dequeue();
        }

        return list.ToArray();
    }
}
