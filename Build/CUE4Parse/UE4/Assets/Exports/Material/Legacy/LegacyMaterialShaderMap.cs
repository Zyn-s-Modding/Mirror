// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Shaders.Dxbc;
using CUE4Parse.UE4.Versions;

namespace CUE4Parse.UE4.Assets.Exports.Material.Legacy;

/* The inline shader maps a material cooked by UE 4.20 to 4.24 carries, read far enough to reconstruct it.
 *
 * Before 4.25 a shader map was not a memory image: it was written field by field, each uniform
 * expression as its type's name followed by its own fields, and each shader as its type's name, the
 * absolute offset its record ends at, and then the record. The record holds the shader's parameter
 * bindings, its hashes and finally its bytecode, which is what is kept here: the rest of each record
 * is skipped by that end offset.
 *
 * The layout was worked out from 4.20's headers and checked against every material of a 4.20 game. */
public sealed class LegacyMaterialResource
{
    /* EShaderPlatform: 0 is PCD3D_SM5 */
    public int Platform;
    public string FriendlyName = "";
    public string DebugDescription = "";

    /* The uniform expressions, in the order the material uniform buffer holds them */
    public PreshaderNode[] Vectors = [];
    public PreshaderNode[] Scalars = [];
    public LegacyTextureExpression[] Textures2D = [];
    public LegacyTextureExpression[] TexturesCube = [];
    public LegacyTextureExpression[] TexturesVolume = [];
    public LegacyTextureExpression[] TexturesExternal = [];

    public PreshaderNode[] PerFrameScalars = [];
    public PreshaderNode[] PerFrameVectors = [];
    public PreshaderNode[] PerFramePrevScalars = [];
    public PreshaderNode[] PerFramePrevVectors = [];

    public LegacyShaderMapFormat Format = LegacyShaderMapFormat.UE420;

    public bool IsUE416 => Format.Nearest == LegacyShaderMapFormat.UE416;

    public readonly List<LegacyShader> Shaders = [];

    /* A float offset into the material uniform buffer, to the expression and component found there.
     * 4.20 lays the buffer out as the vectors, one row each, then the scalars four to a row. */
    public Dictionary<int, (PreshaderNode Node, int Component)> BuildBufferMap()
    {
        var map = new Dictionary<int, (PreshaderNode, int)>();
        for (var i = 0; i < Vectors.Length; i++)
        for (var c = 0; c < 4; c++)
            map[i * 4 + c] = (Vectors[i], c);

        var scalars = Vectors.Length * 4;
        for (var i = 0; i < Scalars.Length; i++)
            map[scalars + i] = (Scalars[i], 0);

        return map;
    }
}

public sealed class LegacyTextureExpression
{
    /* None for a texture sample that is not a parameter */
    public string? ParameterName;
    public byte Association;
    public int ParameterIndex = -1;
    public int TextureIndex = -1;
    public int SamplerSource;
}

public sealed class LegacyShader
{
    public required string Type;
    public required string VertexFactory;
    public required string Pipeline;
    private readonly byte[] _record;

    public LegacyShader(byte[] record) => _record = record;

    public LegacyShaderMapFormat Format { get; init; } = LegacyShaderMapFormat.UE420;

    public long RecordOffset { get; init; }

    private IReadOnlyDictionary<int, string>? _looseTextures;

    public string LooseTextureLayout { get; private set; } = "";

    public static string DefaultLooseTextureLayout => RecordLayouts[0].Name;

    public IReadOnlyDictionary<int, string> LooseTextures
    {
        get
        {
            if (_looseTextures != null) return _looseTextures;
            if (Format.Nearest != LegacyShaderMapFormat.UE416) return _looseTextures = new Dictionary<int, string>();
            var declared = DeclaredTextures();
            (Dictionary<int, string> Result, bool Aligned, int Score, string Name)? best = null;
            foreach (var layout in RecordLayouts)
            {
                var walk = ReadLooseTextures(_record, RecordOffset, Type, layout, declared);
                if (walk.Score == int.MinValue) continue;
                if (best == null || walk.Aligned && !best.Value.Aligned || walk.Aligned == best.Value.Aligned && walk.Score > best.Value.Score)
                    best = (walk.Result, walk.Aligned, walk.Score, layout.Name);
            }
            LooseTextureLayout = best?.Name ?? "";
            return _looseTextures = best?.Result ?? new Dictionary<int, string>();
        }
    }

    private HashSet<int>? DeclaredTextures()
    {
        if (Code is not { } code || DxbcShader.TryParse(code) is not { } shader) return null;
        return DxbcProgram.Decode(shader.Program).ResourceDimensions.Keys.ToHashSet();
    }

    private sealed record RecordLayout(string Name, string?[] Deferred, string[] BasePass);

    private static readonly string?[] SceneTextureParameters416 =
    [
        "SceneColorTexture", null, "SceneAlphaCopyTexture", null, "SceneColorSurface",
        "SceneDepthTexture", null, "SceneDepthSurface", "SceneDepthTextureNonMS", null,
        "DirectionalOcclusionTexture", "MobileCustomStencilTexture", null, "SceneStencilTexture"
    ];

    private static string?[] DeferredParameters(bool renderMask) =>
    [
        "DBufferATextureMS", "DBufferBTextureMS", "DBufferCTextureMS", "ScreenSpaceAOTextureMS",
        "DBufferATextureNonMS", "DBufferBTextureNonMS", "DBufferCTextureNonMS", "ScreenSpaceAOTextureNonMS",
        "CustomDepthTextureNonMS", "DBufferATexture", .. renderMask ? new string?[] { "DBufferRenderMask" } : [], null, "DBufferBTexture", null,
        "DBufferCTexture", null, "ScreenSpaceAOTexture", null, "CustomDepthTexture", null, "CustomStencilTexture"
    ];

    private static string[] Repeat(int count) => Enumerable.Repeat("#", count).ToArray();

    private static string[] BasePassParameters(int planar, int fog) =>
    [
        "#", "#",
        .. Repeat(planar), "PlanarReflectionTexture", "",
        "ReflectionCubemap", "", "#", "#", "#", "#",
        "SkyLightCubemap", "", "#", "SkyLightBlendDestinationCubemap", "", "#",
        "TranslucencyLightingVolumeAmbientInner", "", "TranslucencyLightingVolumeAmbientOuter", "",
        "TranslucencyLightingVolumeDirectionalInner", "", "TranslucencyLightingVolumeDirectionalOuter", "",
        "HZBTexture", "", "#", "PrevSceneColor", "",
        "#", "#", "#", "#", "FogInscatteringColorCubemap", "", .. Repeat(fog), "IntegratedLightScattering", "",
        "#", "#", "FilteredSceneDepthTexture", "",
        "#", "ForwardLocalLightBuffer", "NumCulledLightsGrid", "", "CulledLightDataGrid", "",
        "#", "InstancedForwardLocalLightBuffer", "InstancedNumCulledLightsGrid", "", "InstancedCulledLightDataGrid", "",
        "LightAttenuationTexture", "", "IndirectOcclusionTexture", "", "#", "ResolvedSceneDepthTexture"
    ];

    private static readonly RecordLayout[] RecordLayouts =
    [
        .. from renderMask in new[] { false, true }
           from planar in new[] { 9, 10 }
           from fog in new[] { 5, 4 }
           select new RecordLayout($"{(renderMask ? 21 : 20)} deferred, {planar} planar reflection, {fog} fog parameters", DeferredParameters(renderMask), BasePassParameters(planar, fog))
    ];

    private static (Dictionary<int, string> Result, bool Aligned, int Score) ReadLooseTextures(byte[] record, long recordOffset, string type, RecordLayout layout, HashSet<int>? declared)
    {
        var result = new Dictionary<int, string>();
        var aligned = false;
        var score = 0;
        var p = 6;
        if (record.Length < p + 4) return (result, false, int.MinValue);
        var collections = BitConverter.ToInt32(record, p);
        if (collections is < 0 or > 64) return (result, false, int.MinValue);
        p += 4 + collections * 6;

        bool Fits(int size) => p + size <= record.Length;

        bool Read(string? name)
        {
            if (!Fits(4)) return false;
            var baseIndex = BitConverter.ToUInt16(record, p);
            var count = BitConverter.ToUInt16(record, p + 2);
            p += 4;
            if (count > 128 || baseIndex > 128) return false;
            if (count == 0) return true;
            if (count != 1) score -= 1000;
            if (name != null)
            {
                if (declared != null) score += declared.Contains(baseIndex) ? 1 : -1000;
                result.TryAdd(baseIndex, name);
            }
            return true;
        }

        bool Skip(int size)
        {
            if (!Fits(size)) return false;
            p += size;
            return true;
        }

        bool SkipArray(int elementSize)
        {
            if (!Fits(4)) return false;
            var count = BitConverter.ToInt32(record, p);
            if (count is < 0 or > 4096) return false;
            p += 4;
            return Skip(count * elementSize);
        }

        bool ReadAll(IEnumerable<string?> names) => names.All(Read);
        (Dictionary<int, string>, bool, int) Done() => (result, aligned, score);

        if (!ReadAll(SceneTextureParameters416) || !Skip(6) || !ReadAll(layout.Deferred) || !ReadAll(["SceneColorCopyTexture", null]))
            return ([], false, int.MinValue);

        if (!type.StartsWith("TBasePassPS", StringComparison.Ordinal) || type.Contains("SelfShadowed", StringComparison.Ordinal))
            return Done();

        if (!Skip(6 * 4 + 8 + 4 + 4) || !SkipArray(1)) return Done();
        if (!Fits(4)) return Done();
        var description = BitConverter.ToInt32(record, p);
        p += 4;
        if (!Skip(description < 0 ? -2 * description : description) || !Read(null)) return Done();
        for (var i = 0; i < 4; i++)
            if (!SkipArray(6)) return Done();

        if (!Skip(8 + 1 + 20) || !Fits(4)) return Done();
        var skip = BitConverter.ToInt32(record, p) - recordOffset;
        p += 4;
        if (recordOffset > 0 && skip >= p && skip <= record.Length)
        {
            p = (int) skip;
            aligned = true;
        }

        foreach (var step in layout.BasePass)
        {
            var ok = step switch
            {
                "#" => Skip(6),
                _ => Read(step.Length == 0 ? null : step)
            };
            if (!ok) return Done();
        }

        return Done();
    }

    private byte[]? _code;
    private bool _decoded;

    /* The bytecode is the record's last field: [int32][int32 uncompressed size][int32][int32 size][bytes],
     * running to the record's end, and compressed with zlib unless the two sizes match. */
    public byte[]? Code
    {
        get
        {
            if (_decoded) return _code;
            _decoded = true;
            _code = DecodeCode(_record);
            return _code;
        }
    }

    private static byte[]? DecodeCode(byte[] record) => DecodeCode420(record) ?? DecodeCode416(record);

    private static byte[]? DecodeCode416(byte[] record)
    {
        if (record.Length < 40) return null;
        var uncompressed = BitConverter.ToInt32(record, record.Length - 4);
        var end = record.Length - 32;
        if (uncompressed <= 0) return null;

        for (var p = end - 5; p >= 0; p--)
        {
            var size = BitConverter.ToInt32(record, p);
            if (size <= 0 || p + 4 + size != end) continue;
            if (size == uncompressed) return record[(p + 4)..end];
            if (record[p + 4] != 0x78) continue;

            try
            {
                using var input = new MemoryStream(record, p + 4, size);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                var output = new byte[uncompressed];
                zlib.ReadExactly(output);
                return output;
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
            {
            }
        }

        return null;
    }

    private static byte[]? DecodeCode420(byte[] record)
    {
        for (var p = record.Length - 5; p >= 8; p--)
        {
            var size = BitConverter.ToInt32(record, p);
            if (size <= 0 || p + 4 + size != record.Length) continue;

            var uncompressed = BitConverter.ToInt32(record, p - 8);
            if (uncompressed == size) return record[(p + 4)..];
            if (uncompressed <= 0 || record[p + 4] != 0x78) continue;

            try
            {
                using var input = new MemoryStream(record, p + 4, size);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                var output = new byte[uncompressed];
                zlib.ReadExactly(output);
                return output;
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
            {
            }
        }

        return null;
    }
}

public sealed class LegacyUnsupportedException(string message) : NotSupportedException(message);

public static class LegacyMaterialShaderMapReader
{
    /* UMaterial's SerializeInlineShaderMaps: a count, then each resource */
    public static List<LegacyMaterialResource> ReadInlineShaderMaps(FAssetArchive Ar)
    {
        var count = Ar.Read<int>();
        if (count is < 0 or > 16) throw new InvalidDataException($"implausible material resource count {count}");

        var start = Ar.Position;
        var settled = Detected.ContainsKey(Ar.Game);
        Exception? first = null;
        LegacyUnsupportedException? unsupported = null;
        (LegacyShaderMapFormat Format, List<LegacyMaterialResource> Result, long End)? best = null;
        foreach (var format in LegacyShaderMapFormat.Candidates(Preferred(Ar)))
        {
            Ar.Position = start;
            try
            {
                var result = new List<LegacyMaterialResource>();
                for (var i = 0; i < count; i++)
                {
                    if (ReadResource(Ar, format) is { } resource) result.Add(resource);
                }
                if (best == null || format.Distance(format.Nearest) < best.Value.Format.Distance(best.Value.Format.Nearest))
                    best = (format, result, Ar.Position);
                if (settled && format == Detected[Ar.Game] || format.IsKnown) break;
            }
            catch (LegacyUnsupportedException e)
            {
                unsupported ??= e;
            }
            catch (Exception e)
            {
                first ??= e;
            }
        }

        if (best is not { } chosen)
        {
            Ar.Position = start;
            throw unsupported ?? first!;
        }

        Detected[Ar.Game] = chosen.Format;
        Ar.Position = chosen.End;
        return chosen.Result;
    }

    private static readonly ConcurrentDictionary<EGame, LegacyShaderMapFormat> Detected = new();

    private static LegacyShaderMapFormat Preferred(FAssetArchive Ar) =>
        Detected.TryGetValue(Ar.Game, out var known) ? known : Ar.Game < EGame.GAME_UE4_20 ? LegacyShaderMapFormat.UE416 : LegacyShaderMapFormat.UE420;

    private static LegacyMaterialResource? ReadResource(FAssetArchive Ar, LegacyShaderMapFormat format)
    {
        var bCooked = Ar.Read<int>();
        var bValid = Ar.Read<int>();
        if (bValid == 0) return null;

        /* FMaterialShaderMapId */
        Ar.Position += 4 + 16;                      // Usage, BaseMaterialId
        var quality = Ar.Read<int>();
        var feature = Ar.Read<int>();
        if (quality is < 0 or > 3 || feature is < 0 or > 4)
            throw new InvalidDataException($"implausible shader map id (quality {quality}, feature level {feature})");

        /* FStaticParameterSet */
        var switches = ReadCount(Ar);
        for (var i = 0; i < switches; i++)
        {
            SkipParameterInfo(Ar, format);
            Ar.Position += 4 + 4 + 16;              // Value, bOverride, ExpressionGUID
        }

        var masks = ReadCount(Ar);
        for (var i = 0; i < masks; i++)
        {
            SkipParameterInfo(Ar, format);
            Ar.Position += 16 + 4 + 16;             // R G B A, bOverride, ExpressionGUID
        }

        var weights = ReadCount(Ar);
        if (weights != 0 && format.ParameterInfoIndex) throw new LegacyUnsupportedException("materials with landscape layer weights are not read yet");
        Ar.Position += 32L * weights;
        if (format.MaterialLayers && ReadCount(Ar) != 0) throw new LegacyUnsupportedException("materials with material layers are not read yet");

        Skip(Ar, 16);         // ReferencedFunctions
        Skip(Ar, 16);         // ReferencedParameterCollections
        Skip(Ar, format.PermutationDependencies ? 32 : 28);                  // ShaderTypeDependencies: type, source hash, permutation from 4.20
        Skip(Ar, 28);         // ShaderPipelineTypeDependencies: type, stages hash
        Skip(Ar, 28);         // VertexFactoryTypeDependencies: type, source hash
        Ar.Position += 20 + 20;                     // TextureReferencesHash, BasePropertyOverridesHash

        var resource = new LegacyMaterialResource
        {
            Format = format,
            Platform = Ar.Read<int>(),
            FriendlyName = Ar.ReadFString()
        };

        /* FMaterialCompilationOutput: the uniform expression set first */
        resource.Vectors = ReadExpressions(Ar, format);
        resource.Scalars = ReadExpressions(Ar, format);
        resource.Textures2D = ReadTextures(Ar, format);
        resource.TexturesCube = ReadTextures(Ar, format);
        if (!format.ExtendedCompilationOutput)
        {
            Skip(Ar, 16);     // ParameterCollections
            resource.PerFrameScalars = ReadExpressions(Ar, format);
            resource.PerFrameVectors = ReadExpressions(Ar, format);
            resource.PerFramePrevScalars = ReadExpressions(Ar, format);
            resource.PerFramePrevVectors = ReadExpressions(Ar, format);
            Ar.Position += 9 * 4;
        }
        else
        {
            resource.TexturesVolume = ReadTextures(Ar, format);
            resource.TexturesExternal = ReadTextures(Ar, format);
            Skip(Ar, 16);     // ParameterCollections

            /* Then a 32-bit field, the UV and interpolator scalar counts, the texture sample estimates, and
             * nine bools, none of them needed here */
            Ar.Position += 4 + 1 + 1 + 2 + 2 + 9 * 4;
        }
        resource.DebugDescription = Ar.ReadFString();

        ReadShaders(Ar, resource, "", "", format);
        ReadPipelines(Ar, resource, "", format);

        var meshMaps = ReadCount(Ar);
        for (var i = 0; i < meshMaps; i++)
        {
            var vertexFactory = Ar.ReadFName().Text;
            ReadShaders(Ar, resource, vertexFactory, "", format);
            ReadPipelines(Ar, resource, vertexFactory, format);
        }

        if (format.TrailingInt) Ar.Position += 4;
        return resource;
    }

    /* A counted array of fixed-size elements. (Not Ar.Position += size * ReadCount(Ar): that reads the
     * position before the count moves it.) */
    private static void Skip(FAssetArchive Ar, int elementSize)
    {
        var count = ReadCount(Ar);
        Ar.Position += (long) elementSize * count;
    }

    private static int ReadCount(FAssetArchive Ar)
    {
        var count = Ar.Read<int>();
        if (count is < 0 or > 1 << 16) throw new InvalidDataException($"implausible count {count} at {Ar.Position - 4}");
        return count;
    }

    /* FMaterialParameterInfo: Name, Association (uint8), Index */
    private static void SkipParameterInfo(FAssetArchive Ar, LegacyShaderMapFormat format)
    {
        Ar.ReadFName();
        if (format.ParameterInfoIndex) Ar.Position += 1 + 4;
    }

    private static void ReadShaders(FAssetArchive Ar, LegacyMaterialResource resource, string vertexFactory, string pipeline, LegacyShaderMapFormat format)
    {
        var count = ReadCount(Ar);
        for (var i = 0; i < count; i++)
        {
            var type = Ar.ReadFName().Text;
            var end = format.AbsoluteShaderEnd ? Ar.Read<long>() : Ar.Read<int>() - (Ar.AbsolutePosition - Ar.Position);
            if (end <= Ar.Position || end > Ar.Length) throw new InvalidDataException($"shader {type} ends at {end}, outside the package");

            var recordOffset = Ar.AbsolutePosition;
            var record = Ar.ReadBytes((int) (end - Ar.Position));
            resource.Shaders.Add(new LegacyShader(record) { Format = format, RecordOffset = recordOffset, Type = type, VertexFactory = vertexFactory, Pipeline = pipeline });
        }
    }

    private static void ReadPipelines(FAssetArchive Ar, LegacyMaterialResource resource, string vertexFactory, LegacyShaderMapFormat format)
    {
        var count = ReadCount(Ar);
        for (var i = 0; i < count; i++)
        {
            var pipeline = Ar.ReadFName().Text;
            ReadShaders(Ar, resource, vertexFactory, pipeline, format);
        }
    }

    private static PreshaderNode[] ReadExpressions(FAssetArchive Ar, LegacyShaderMapFormat format)
    {
        var count = ReadCount(Ar);
        var result = new PreshaderNode[count];
        for (var i = 0; i < count; i++) result[i] = ReadExpression(Ar, format);
        return result;
    }

    private static LegacyTextureExpression[] ReadTextures(FAssetArchive Ar, LegacyShaderMapFormat format)
    {
        var count = ReadCount(Ar);
        var result = new LegacyTextureExpression[count];
        for (var i = 0; i < count; i++)
        {
            var type = Ar.ReadFName().Text;
            result[i] = ReadTexture(Ar, type, format);
        }
        return result;
    }

    private static LegacyTextureExpression ReadTexture(FAssetArchive Ar, string type, LegacyShaderMapFormat format)
    {
        var texture = new LegacyTextureExpression();
        switch (Kind(type))
        {
            case "TextureParameter":
                texture.ParameterName = Ar.ReadFName().Text;
                if (format.ParameterInfoIndex)
                {
                    texture.Association = Ar.Read<byte>();
                    texture.ParameterIndex = Ar.Read<int>();
                }
                goto case "Texture";
            case "Texture":
            case "FlipBookTextureParameter":
                texture.TextureIndex = Ar.Read<int>();
                texture.SamplerSource = Ar.Read<int>();
                return texture;
            case "ExternalTextureParameter":
                texture.ParameterName = Ar.ReadFName().Text;
                goto case "ExternalTexture";
            case "ExternalTexture":
                texture.TextureIndex = Ar.Read<int>();
                Ar.Position += 16;                  // ExternalTextureGuid
                return texture;
            default:
                throw new NotSupportedException($"texture uniform expression {type}");
        }
    }

    private static string Kind(string type) => type.StartsWith("FMaterialUniformExpression") ? type["FMaterialUniformExpression".Length..] : type;

    /* EMaterialValueType to a component count: Float1 1, Float2 2, Float3 4, Float4 8, Float (any) 15 */
    private static int Components(int valueType) => valueType switch
    {
        2 => 2,
        4 => 3,
        8 => 4,
        _ => 1
    };

    private static PreshaderNode ReadExpression(FAssetArchive Ar, LegacyShaderMapFormat format)
    {
        var type = Ar.ReadFName().Text;
        switch (Kind(type))
        {
            case "Constant":
            {
                var value = Ar.ReadArray<float>(4);
                var valueType = Ar.Read<byte>();
                return new PreshaderConstant(value[..Components(valueType)]);
            }
            case "VectorParameter":
            {
                var (name, index) = ReadParameterInfo(Ar, format);
                return new PreshaderParameter(index, name, EMaterialParameterType.Vector, Ar.ReadArray<float>(4));
            }
            case "ScalarParameter":
            {
                var (name, index) = ReadParameterInfo(Ar, format);
                return new PreshaderParameter(index, name, EMaterialParameterType.Scalar, [Ar.Read<float>()]);
            }
            case "FoldedMath":
            {
                var a = ReadExpression(Ar, format);
                var b = ReadExpression(Ar, format);
                var op = Ar.Read<byte>();
                var valueType = Ar.Read<int>();
                var opcode = op switch
                {
                    0 => EPreshaderOpcode.Add,
                    1 => EPreshaderOpcode.Sub,
                    2 => EPreshaderOpcode.Mul,
                    3 => EPreshaderOpcode.Div,
                    4 => EPreshaderOpcode.Dot,
                    _ => throw new NotSupportedException($"folded math operation {op}")
                };
                var components = opcode == EPreshaderOpcode.Dot ? 1 : valueType is 2 or 4 or 8 ? Components(valueType) : Math.Max(a.NumComponents, b.NumComponents);

                /* The translator folds an emissive with nothing but the editor's selection colour into
                 * 0 + SelectionColor; kept as the colour alone, which is what the emitter knows it by */
                if (opcode == EPreshaderOpcode.Add && IsZero(a)) return b;
                if (opcode is EPreshaderOpcode.Add or EPreshaderOpcode.Sub && IsZero(b)) return a;
                return new PreshaderOperation(opcode, [a, b], components);
            }
            case "Clamp":
            {
                var input = ReadExpression(Ar, format);
                var min = ReadExpression(Ar, format);
                var max = ReadExpression(Ar, format);
                return new PreshaderOperation(EPreshaderOpcode.Clamp, [input, min, max], input.NumComponents);
            }
            case "Min":
            case "Max":
            case "Fmod":
            {
                var a = ReadExpression(Ar, format);
                var b = ReadExpression(Ar, format);
                var opcode = Kind(type) switch { "Min" => EPreshaderOpcode.Min, "Max" => EPreshaderOpcode.Max, _ => EPreshaderOpcode.Fmod };
                return new PreshaderOperation(opcode, [a, b], Math.Max(a.NumComponents, b.NumComponents));
            }
            case "AppendVector":
            {
                var a = ReadExpression(Ar, format);
                var b = ReadExpression(Ar, format);
                var numComponentsA = Ar.Read<int>();
                if (numComponentsA is >= 1 and <= 4 && a.NumComponents > numComponentsA)
                    a = new PreshaderSwizzle(a, Enumerable.Range(0, numComponentsA).Select(i => (byte) i).ToArray());
                return new PreshaderOperation(EPreshaderOpcode.AppendVector, [a, b], Math.Min(4, a.NumComponents + b.NumComponents));
            }
            case "ComponentSwizzle":
            {
                var x = ReadExpression(Ar, format);
                var indices = Ar.ReadArray<byte>(4);
                var count = Ar.Read<byte>();
                return new PreshaderSwizzle(x, indices[..Math.Clamp((int) count, 1, 4)]);
            }
            case "Length":
            {
                var x = ReadExpression(Ar, format);
                Ar.Position += 4;                   // ValueType
                return new PreshaderOperation(EPreshaderOpcode.Length, [x], 1);
            }
            case "Sine":
            {
                var x = ReadExpression(Ar, format);
                var bIsCosine = Ar.Read<int>() != 0;
                return new PreshaderOperation(bIsCosine ? EPreshaderOpcode.Cos : EPreshaderOpcode.Sin, [x], x.NumComponents);
            }
            case "TrigMath":
            {
                var x = ReadExpression(Ar, format);
                var y = ReadExpression(Ar, format);
                var op = Ar.Read<byte>();
                var opcode = op switch
                {
                    0 => EPreshaderOpcode.Sin,
                    1 => EPreshaderOpcode.Cos,
                    2 => EPreshaderOpcode.Tan,
                    3 => EPreshaderOpcode.Asin,
                    4 => EPreshaderOpcode.Acos,
                    5 => EPreshaderOpcode.Atan,
                    6 => EPreshaderOpcode.Atan2,
                    _ => throw new NotSupportedException($"trig operation {op}")
                };
                return opcode == EPreshaderOpcode.Atan2
                    ? new PreshaderOperation(opcode, [x, y], x.NumComponents)
                    : new PreshaderOperation(opcode, [x], x.NumComponents);
            }
            case "SquareRoot":
            case "Periodic":
            case "Floor":
            case "Ceil":
            case "Round":
            case "Truncate":
            case "Sign":
            case "Frac":
            case "Abs":
            case "Saturate":
            case "Logarithm2":
            case "Logarithm10":
            {
                var x = ReadExpression(Ar, format);
                var opcode = Kind(type) switch
                {
                    "SquareRoot" => EPreshaderOpcode.Sqrt,
                    "Periodic" => EPreshaderOpcode.Frac,
                    "Floor" => EPreshaderOpcode.Floor,
                    "Ceil" => EPreshaderOpcode.Ceil,
                    "Round" => EPreshaderOpcode.Round,
                    "Truncate" => EPreshaderOpcode.Trunc,
                    "Sign" => EPreshaderOpcode.Sign,
                    "Frac" => EPreshaderOpcode.Frac,
                    "Abs" => EPreshaderOpcode.Abs,
                    "Saturate" => EPreshaderOpcode.Saturate,
                    "Logarithm2" => EPreshaderOpcode.Log2,
                    _ => EPreshaderOpcode.Log10
                };
                return new PreshaderOperation(opcode, [x], x.NumComponents);
            }
            case "Time":
                return new PreshaderViewValue("View.GameTime");
            case "RealTime":
                return new PreshaderViewValue("View.RealTime");
            case "TextureProperty":
            {
                var texture = ReadTexture(Ar, Ar.ReadFName().Text, format);
                var property = Ar.Read<sbyte>();
                return new PreshaderTextureProperty(property == 1 ? EPreshaderOpcode.TexelSize : EPreshaderOpcode.TextureSize,
                    texture.ParameterName ?? "", texture.ParameterIndex, texture.Association, texture.TextureIndex, 0);
            }
            default:
                throw new NotSupportedException($"uniform expression {type}");
        }
    }

    private static bool IsZero(PreshaderNode node) => node is PreshaderConstant constant && constant.Values.All(v => v == 0);

    private static (string Name, int Index) ReadParameterInfo(FAssetArchive Ar, LegacyShaderMapFormat format)
    {
        var name = Ar.ReadFName().Text;
        if (!format.ParameterInfoIndex) return (name, -1);
        Ar.Position += 1;                           // Association
        var index = Ar.Read<int>();
        return (name, index);
    }
}
