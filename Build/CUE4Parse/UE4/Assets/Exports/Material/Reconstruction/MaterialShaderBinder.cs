// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Shaders.Dxbc;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public enum MaterialResourceKind
{
    Texture,
    Sampler,
    VirtualPageTable,
    VirtualPhysical,
    SharedSampler,
    Unknown
}

public sealed class MaterialResourceRef
{
    public required MaterialResourceKind Kind;
    public int ParameterType = -1;
    public int ParameterIndex = -1;
    public int Stack = -1;
    public FMaterialTextureParameterInfo? Parameter;

    public string Label => Kind switch
    {
        MaterialResourceKind.Texture or MaterialResourceKind.VirtualPhysical => Parameter != null ? $"Tex[{Parameter.ParameterInfo.Name.Text}]" : $"Tex[{ParameterType}:{ParameterIndex}]",
        MaterialResourceKind.VirtualPageTable => $"VTPageTable[{Stack}]",
        _ => Kind.ToString()
    };
}

public sealed class MaterialShaderBinder : IDxbcBinder
{
    public const string PrimitiveCategory = "prim";
    public const string ViewCategory = "view";
    public const string MaterialCategory = "mat";
    public const string UniformCategory = "ub";

    public static readonly Dictionary<string, float[]> DefaultViewValues = new()
    {
        ["PreExposure"] = [1f],
        ["OneOverPreExposure"] = [1f],
        ["DiffuseOverrideParameter"] = [0f, 0f, 0f, 1f],
        ["SpecularOverrideParameter"] = [0f, 0f, 0f, 1f],
        ["NormalOverrideParameter"] = [0f, 0f, 0f, 1f],
        ["RoughnessOverrideParameter"] = [0f, 1f],
        ["AmbientOcclusionOverrideParameter"] = [0f, 1f],
        ["OutOfBoundsMask"] = [0f],
        ["UnlitViewmodeMask"] = [0f],
        ["MaterialMaxEmissiveValue"] = [float.PositiveInfinity],
        ["ShowDecalsMask"] = [0f],
        ["RenderingReflectionCaptureMask"] = [0f],
        ["MaterialTextureMipBias"] = [0f],
        ["MaterialTextureDerivativeMultiply"] = [1f],
        ["CullingSign"] = [1f],
        ["NumSceneColorMSAASamples"] = [1f],
        ["DebugViewModeMask"] = [0f],
        ["StateFrameIndexMod8"] = [0f],
        ["bCheckerboardSubsurfaceProfileRendering"] = [0f],
        ["IndirectLightingColorScale"] = [1f, 1f, 1f],
        ["PrecomputedIndirectLightingColorScale"] = [1f, 1f, 1f],
        ["PrecomputedIndirectSpecularColorScale"] = [1f, 1f, 1f],
        ["bSubsurfacePostprocessEnabled"] = [1f],
        ["GameTime"] = [float.NaN],
        ["RealTime"] = [float.NaN]
    };

    public static readonly Dictionary<string, float[]> DefaultPassValues = new()
    {
        ["Shared.Fog.ApplyVolumetricFog"] = [0f],
        ["Shared.FogISR.ApplyVolumetricFog"] = [0f],
        ["Shared.LFV.LocalFogVolumeCommon.LocalFogVolumeInstanceCount"] = [0f],
        ["Shared.Forward.NumLocalLights"] = [0f],
        ["Shared.Forward.NumReflectionCaptures"] = [0f],
        ["Shared.Forward.NumDirectionalLights"] = [0f],
        ["Shared.Forward.HasDirectionalLight"] = [0f]
    };

    public const string AnchorCategory = "anchor";

    public static readonly Dictionary<string, (float Default, bool Scale)[]> Anchors = new()
    {
        ["DiffuseOverrideParameter"] = [(0f, false), (0f, false), (0f, false), (1f, true)],
        ["SpecularOverrideParameter"] = [(0f, false), (0f, false), (0f, false), (1f, true)],
        ["NormalOverrideParameter"] = [(0f, false), (0f, false), (0f, false), (1f, true)],
        ["RoughnessOverrideParameter"] = [(0f, false), (1f, true)],
        ["AmbientOcclusionOverrideParameter"] = [(0f, false), (1f, true)]
    };

    public static readonly HashSet<string> MaterialSourceResources =
    [
        "View.PerlinNoiseGradientTexture",
        "View.PerlinNoise3DTexture",
        "View.SobolSamplingTexture",
        "View.WaterData",
        "View.WaterIndirection",
        "TranslucentBasePass.SceneTextures.SceneDepthTexture",
        "TranslucentBasePass.SceneTextures.SceneColorTexture",
        "TranslucentBasePass.SceneTextures.CustomDepthTexture",
        "TranslucentBasePass.SceneTextures.CustomStencilTexture",
        "TranslucentBasePass.SceneColorCopyTexture",
        "TranslucentBasePass.EyeAdaptationBuffer",
        "OpaqueBasePass.EyeAdaptationBuffer"
    ];

    public static readonly HashSet<string> MaterialSourceBuffers = ["MaterialCollection0", "MaterialCollection1", "MaterialCollection2", "Primitive"];

    public static bool IsMaterialSource(string? label)
    {
        if (label == null) return false;
        if (MaterialSourceResources.Contains(label)) return true;
        var dot = label.IndexOfAny(['.', '[']);
        return dot > 0 && MaterialSourceBuffers.Contains(label[..dot]);
    }

    public static bool TryAnchor(Sx node, out string member, out int index)
    {
        member = "";
        index = -1;
        if (!node.IsLeaf(AnchorCategory) || node.Label == null) return false;
        var label = node.Label["View.".Length..];
        var dot = label.LastIndexOf('.');
        member = label[..dot];
        index = "xyzw".IndexOf(label[dot + 1]);
        return Anchors.ContainsKey(member);
    }

    public Dictionary<string, float[]> PassValues { get; } = new(DefaultPassValues);

    private readonly DxbcShader _shader;
    private readonly FUniformExpressionSet _set;
    private readonly int _viewSlot;
    private readonly int _materialSlot;
    private readonly int _sceneSlot;
    private readonly Dictionary<int, (int Ub, int ResourceIndex)> _textureRegisters = new();
    private readonly Dictionary<int, (int Ub, int ResourceIndex)> _samplerRegisters = new();
    private readonly List<MaterialResourceRef> _materialResources;

    public Dictionary<string, float[]> ViewValues { get; } = new(DefaultViewValues);

    private static readonly UniformLayout DefaultViewLayout = new(ViewUniformLayout57.Members, ViewUniformLayout57.Resources);

    /* The View buffer's layout: UE 5.7's unless the shader is from an engine with another */
    private readonly UniformLayout _viewLayout;

    /* The other uniform buffers' layouts, by name */
    private readonly IReadOnlyDictionary<string, UniformLayout> _passLayouts;

    public MaterialShaderBinder(DxbcShader shader, FUniformExpressionSet set, UniformLayout? viewLayout = null, IReadOnlyDictionary<string, UniformLayout>? passLayouts = null)
    {
        _viewLayout = viewLayout ?? DefaultViewLayout;
        _passLayouts = passLayouts ?? PassUniformLayouts57.Layouts;
        _shader = shader;
        _set = set;
        _viewSlot = shader.FindUniformBuffer("View");
        _materialSlot = shader.FindUniformBuffer("Material");
        _sceneSlot = shader.FindUniformBuffer("Scene");

        foreach (var b in shader.GetBindings(shader.TextureMap).Concat(shader.GetBindings(shader.ShaderResourceViewMap)))
            _textureRegisters.TryAdd(b.BindIndex, (b.UniformBufferIndex, b.ResourceIndex));
        foreach (var b in shader.GetBindings(shader.SamplerMap))
            _samplerRegisters.TryAdd(b.BindIndex, (b.UniformBufferIndex, b.ResourceIndex));

        _materialResources = BuildMaterialResources(set);
    }

    public const string VirtualUniformCategory = "vtu";

    public int VirtualTextureRows => (_set.VTStacks?.Length ?? 0) * 2 + (_set.UniformTextureParameters is { Length: > 5 } g ? g[5]?.Length ?? 0 : 0);

    public int MaterialSlot => _materialSlot;
    public int ViewSlot => _viewSlot;
    public IReadOnlyList<MaterialResourceRef> MaterialResources => _materialResources;

    public static List<MaterialResourceRef> BuildMaterialResources(FUniformExpressionSet set)
    {
        var result = new List<MaterialResourceRef>();
        var groups = set.UniformTextureParameters ?? [];
        for (var type = 0; type < groups.Length; type++)
        {
            if (type == 5) continue;
            var parameters = groups[type] ?? [];
            for (var i = 0; i < parameters.Length; i++)
            {
                result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.Texture, ParameterType = type, ParameterIndex = i, Parameter = parameters[i] });
                result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.Sampler, ParameterType = type, ParameterIndex = i, Parameter = parameters[i] });
            }
        }

        foreach (var _ in set.UniformExternalTextureParameters ?? [])
        {
            result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.Unknown });
            result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.Unknown });
        }

        var stacks = set.VTStacks ?? [];
        for (var s = 0; s < stacks.Length; s++)
        {
            result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.VirtualPageTable, Stack = s });
            if (stacks[s].NumLayers > 4) result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.VirtualPageTable, Stack = s });
            result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.VirtualPageTable, Stack = s });
        }

        if (groups.Length > 5)
        {
            var virtuals = groups[5] ?? [];
            for (var i = 0; i < virtuals.Length; i++)
            {
                result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.VirtualPhysical, ParameterType = 5, ParameterIndex = i, Parameter = virtuals[i] });
                result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.Sampler, ParameterType = 5, ParameterIndex = i, Parameter = virtuals[i] });
            }
        }

        result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.SharedSampler, ParameterIndex = 0 });
        result.Add(new MaterialResourceRef { Kind = MaterialResourceKind.SharedSampler, ParameterIndex = 1 });
        return result;
    }

    public MaterialResourceRef? MaterialTexture(int register)
    {
        if (!_textureRegisters.TryGetValue(register, out var b) || b.Ub != _materialSlot) return null;
        return b.ResourceIndex < _materialResources.Count ? _materialResources[b.ResourceIndex] : null;
    }

    public MaterialResourceRef? MaterialSampler(int register)
    {
        if (!_samplerRegisters.TryGetValue(register, out var b) || b.Ub != _materialSlot) return null;
        return b.ResourceIndex < _materialResources.Count ? _materialResources[b.ResourceIndex] : null;
    }

    public IReadOnlyDictionary<int, string>? LooseTextures { get; set; }

    private static string LooseLabel(string name) => name switch
    {
        "SceneColorTexture" => "TranslucentBasePass.SceneTextures.SceneColorTexture",
        "SceneDepthTexture" or "SceneDepthTextureNonMS" => "TranslucentBasePass.SceneTextures.SceneDepthTexture",
        "CustomDepthTexture" or "CustomDepthTextureNonMS" => "TranslucentBasePass.SceneTextures.CustomDepthTexture",
        "CustomStencilTexture" => "TranslucentBasePass.SceneTextures.CustomStencilTexture",
        "SceneColorCopyTexture" => "TranslucentBasePass.SceneColorCopyTexture",
        "ReflectionCubemap" or "SkyLightCubemap" or "SkyLightBlendDestinationCubemap" or "PlanarReflectionTexture" => "TranslucentBasePass.Shared.Reflection." + name,
        "ForwardLocalLightBuffer" or "NumCulledLightsGrid" or "CulledLightDataGrid" or "InstancedForwardLocalLightBuffer" or "InstancedNumCulledLightsGrid"
            or "InstancedCulledLightDataGrid" or "LightAttenuationTexture" or "IndirectOcclusionTexture" or "ResolvedSceneDepthTexture" => "TranslucentBasePass.Shared.Forward." + name,
        "FogInscatteringColorCubemap" or "IntegratedLightScattering" => "TranslucentBasePass.Shared.Fog." + name,
        "HZBTexture" or "PrevSceneColor" => "TranslucentBasePass.SSR." + name,
        _ when name.StartsWith("TranslucencyLightingVolume", StringComparison.Ordinal) => "TranslucentBasePass." + name,
        _ => "SceneTextures." + name
    };

    public string? ResourceLabel(int resource)
    {
        var material = MaterialTexture(resource);
        if (material != null) return material.Label;
        if (LooseTextures != null && !_textureRegisters.ContainsKey(resource) && LooseTextures.TryGetValue(resource, out var loose))
            return LooseLabel(loose);
        if (_textureRegisters.TryGetValue(resource, out var b))
        {
            var ub = UniformName(b.Ub);
            if (b.Ub == _viewSlot && _viewLayout.ResourceName(b.ResourceIndex) is { } viewName)
                return $"View.{viewName}";
            if (_passLayouts.TryGetValue(ub, out var layout) && layout.ResourceName(b.ResourceIndex) is { } name)
                return $"{ub}.{name}";
            return $"{ub}.r{b.ResourceIndex}";
        }
        return null;
    }

    public string? SamplerLabel(int register)
    {
        if (!_samplerRegisters.TryGetValue(register, out var b)) return null;
        if (b.Ub == _materialSlot) return null;
        var ub = UniformName(b.Ub);
        if (b.Ub == _viewSlot && _viewLayout.ResourceName(b.ResourceIndex) is { } viewName)
            return $"View.{viewName}";
        if (_passLayouts.TryGetValue(ub, out var layout) && layout.ResourceName(b.ResourceIndex) is { } name)
            return $"{ub}.{name}";
        return null;
    }

    private string UniformName(int ub)
    {
        if (ub >= 0 && ub < _shader.UniformBufferNames.Count && _shader.UniformBufferNames[ub].Length > 0)
            return _shader.UniformBufferNames[ub];
        foreach (var (name, bindPoint) in _shader.RdefConstantBuffers)
            if (bindPoint == ub) return name;
        return $"ub{ub}";
    }

    public Sx? BindConstantBuffer(SxFactory f, int slot, int row, int component)
    {
        if (slot == _viewSlot)
        {
            if (!_viewLayout.TryResolve(row, component, out var member, out var element, out var index))
                return f.Leaf(ViewCategory, row, component, 0, $"View[{row}].{"xyzw"[component]}");

            var label = member.Count > 1 ? $"View.{member.Name}[{element}]" : $"View.{member.Name}";
            label += member.Components switch
            {
                1 => "",
                16 => $"[{index / 4}][{index % 4}]",
                _ => "." + "xyzw"[index]
            };

            if (Anchors.TryGetValue(member.Name, out var anchor) && index < anchor.Length)
                return f.Leaf(AnchorCategory, row, component, 0, label);

            if (ViewValues.TryGetValue(member.Name, out var values) && index < values.Length && !float.IsNaN(values[index]))
                return member.Kind == 'f' ? f.Float(values[index]) : f.Int((int) values[index]);

            return f.Leaf(ViewCategory, row, component, 0, label);
        }

        if (slot == _materialSlot)
        {
            if (row < VirtualTextureRows)
                return f.Leaf(VirtualUniformCategory, row, component, 0, $"VTUniform[{row}].{"xyzw"[component]}");
            var offset = (row - VirtualTextureRows) * 4 + component;
            return f.Leaf(MaterialCategory, offset, 0, 0, $"Material[{offset}]");
        }

        var ubName = UniformName(slot);
        if (_passLayouts.TryGetValue(ubName, out var passLayout) && passLayout.TryResolve(row, component, out var passMember, out var passElement, out var passIndex))
        {
            if (passMember.Count == 1 && PassValues.TryGetValue(passMember.Name, out var passValues) && passIndex < passValues.Length && !float.IsNaN(passValues[passIndex]))
                return passMember.Kind == 'f' ? f.Float(passValues[passIndex]) : f.Int((int) passValues[passIndex]);
            return f.Leaf(UniformCategory, slot, row, component, UniformLayout.Label(ubName, passMember, passElement, passIndex));
        }

        return f.Leaf(UniformCategory, slot, row, component, $"{ubName}[{row}].{"xyzw"[component]}");
    }

    public Sx? BindInput(SxFactory f, int register, int component) => null;

    public const string CustomDataCategory = "custom";

    public Sx? BindStructuredLoad(SxFactory f, int resource, Sx index, int byteOffset, int component)
    {
        if (!_textureRegisters.TryGetValue(resource, out var b)) return null;
        /* UE4 keeps the GPU scene's primitive buffer in View, 36 float4s a primitive (SceneData.ush) */
        if (b.Ub == _viewSlot && b.Ub >= 0 && ResourceLabel(resource) == "View.PrimitiveSceneData")
        {
            if (!TryPrimitiveIndex(index, 36, out var row)) return null;
            var lane = (byteOffset / 4) & 3;
            if (row == 4 && lane == 3) return f.Float(1);
            var member = PrimitiveFieldName427(row, lane);
            return f.Leaf(PrimitiveCategory, row, lane, 0, member != null ? $"Primitive.{member}" : $"Primitive[{row}].{"xyzw"[lane]}");
        }
        if (b.Ub != _sceneSlot) return null;
        if (TryCustomDataIndex(index, out var customVector))
        {
            var floatIndex = customVector * 4 + byteOffset / 4 + component;
            return f.Leaf(CustomDataCategory, floatIndex, 0, 0, $"PerInstanceCustomData[{floatIndex}]");
        }
        if (!TryPrimitiveIndex(index, 44, out var vector)) return null;

        var element = byteOffset / 4;
        if (vector == 0 && element == 0) return f.Int(0);
        var name = PrimitiveFieldName(vector, element & 3);
        return f.Leaf(PrimitiveCategory, vector, element, 0, name != null ? $"Primitive.{name}" : $"Primitive[{vector}].{"xyzw"[element & 3]}");
    }

    /* FPrimitiveSceneData as GetPrimitiveData lays it out in 4.22 to 4.27 */
    public static string? PrimitiveFieldName427(int row, int c)
    {
        var axis = "xyzw"[c];
        return row switch
        {
            >= 0 and <= 3 => $"LocalToWorld.M[{row}].{axis}",
            4 => c < 3 ? $"InvNonUniformScale.{axis}" : "LocalToWorldDeterminantSign",
            5 => c < 3 ? $"ObjectWorldPositionHigh.{axis}" : "ObjectRadius",
            >= 6 and <= 9 => $"WorldToLocal.M[{row - 6}].{axis}",
            >= 10 and <= 13 => $"PreviousLocalToWorld.M[{row - 10}].{axis}",
            >= 14 and <= 17 => $"PreviousWorldToLocal.M[{row - 14}].{axis}",
            18 => c < 3 ? $"ActorWorldPositionHigh.{axis}" : "UseSingleSampleShadowFromStationaryLights",
            19 => c < 3 ? $"ObjectBounds.{axis}" : "LpvBiasMultiplier",
            20 => c switch { 0 => "DecalReceiverMask", 1 => "PerObjectGBufferData", 2 => "UseVolumetricLightmapShadowFromStationaryLights", _ => "DrawsVelocity" },
            21 => $"ObjectOrientation.{axis}",
            22 => $"NonUniformScale.{axis}",
            23 when c < 3 => $"LocalObjectBoundsMin.{axis}",
            24 when c < 3 => $"LocalObjectBoundsMax.{axis}",
            25 when c < 3 => $"PreSkinnedLocalBoundsMin.{axis}",
            26 when c < 3 => $"PreSkinnedLocalBoundsMax.{axis}",
            >= 27 and <= 35 => $"CustomPrimitiveData[{row - 27}].{axis}",
            _ => null
        };
    }

    public static string? PrimitiveFieldName(int vector, int c)
    {
        var axis = "xyzw"[c];
        return vector switch
        {
            1 when c < 3 => $"PositionHigh.{axis}",
            >= 2 and <= 4 => $"LocalToRelativeWorld[{vector - 2}].{axis}",
            >= 5 and <= 7 => $"RelativeWorldToLocal[{vector - 5}].{axis}",
            >= 8 and <= 10 => $"PreviousLocalToRelativeWorld[{vector - 8}].{axis}",
            >= 11 and <= 13 => $"PreviousRelativeWorldToLocal[{vector - 11}].{axis}",
            >= 14 and <= 16 => $"WorldToPreviousWorld[{vector - 14}].{axis}",
            17 => c < 3 ? $"InvNonUniformScale.{axis}" : "ObjectBoundsX",
            18 => c < 3 ? $"ObjectWorldPositionHigh.{axis}" : "ObjectRadius",
            19 => c < 3 ? $"ObjectWorldPositionLow.{axis}" : "MinMaterialDisplacement",
            20 => c < 3 ? $"ActorWorldPositionHigh.{axis}" : "MaxMaterialDisplacement",
            21 when c < 3 => $"ActorWorldPositionLow.{axis}",
            22 when c < 3 => $"ObjectOrientation.{axis}",
            23 => $"NonUniformScale.{axis}",
            24 when c < 3 => $"PreSkinnedLocalBoundsMin.{axis}",
            25 when c < 3 => $"PreSkinnedLocalBoundsMax.{axis}",
            26 => c < 3 ? $"LocalObjectBoundsMin.{axis}" : "ObjectBoundsY",
            27 => c < 3 ? $"LocalObjectBoundsMax.{axis}" : "ObjectBoundsZ",
            28 when c < 3 => $"InstanceLocalBoundsCenter.{axis}",
            29 when c < 3 => $"InstanceLocalBoundsExtent.{axis}",
            30 when c == 1 => "PrimitiveColor",
            _ => null
        };
    }

    public static bool IsCustomDataInput(Sx x, string name) => x.Kind == SxKind.Leaf && x.Op == "in" && x.Label?.StartsWith(name + ".") == true;

    private static bool TryCustomDataIndex(Sx index, out int vector)
    {
        vector = 0;
        if (IsCustomDataInput(index, "CUSTOM_DATA_OFFSET")) return true;
        if (!index.Is("iadd")) return false;
        var offset = index.Args.FirstOrDefault(a => IsCustomDataInput(a, "CUSTOM_DATA_OFFSET"));
        var constant = index.Args.FirstOrDefault(a => a.IsConst);
        if (offset == null || constant == null) return false;
        vector = constant.Int;
        return true;
    }

    private static bool TryPrimitiveIndex(Sx index, int stride, out int vector)
    {
        vector = 0;
        if (index.Is("imul") && IsPrimitiveStride(index, stride)) return true;
        if (index.Is("iadd"))
        {
            var mul = index.Args.FirstOrDefault(a => a.Is("imul") && IsPrimitiveStride(a, stride));
            var offset = index.Args.FirstOrDefault(a => a.IsConst);
            if (mul != null && offset != null)
            {
                vector = offset.Int;
                return true;
            }
        }
        return false;
    }

    private static bool IsPrimitiveStride(Sx mul, int stride) =>
        mul.Args.Any(a => a.IsConst && a.Int == stride) && mul.Args.Any(a => a.Kind == SxKind.Leaf && a.Label?.StartsWith("PRIMITIVE_ID") == true);

    public Sx? BindSample(SxFactory f, Sx sample) => null;

    /* A vertex shader binds its textures and samplers to registers of its own. Its samples are moved past
     * this base (MaterialShaderAnalyzer.AnalyzeVertexShader) and its bindings taken in here at the same
     * offset, each uniform buffer by name, so one binder answers for both shaders. */
    public const int VertexRegisterBase = 1000;

    /* Where a second pixel shader's registers go, the 4.20 distortion pass beside the base pass */
    public const int DistortionRegisterBase = 2000;

    public void AdoptVertexRegisters(MaterialShaderBinder vertex) => AdoptRegisters(vertex, VertexRegisterBase);

    public void AdoptRegisters(MaterialShaderBinder vertex, int registerBase)
    {
        int Slot(int ub)
        {
            /* A buffer the pixel shader doesn't bind is kept apart from any slot, -1 included */
            var slot = _shader.FindUniformBuffer(vertex.UniformName(ub));
            return slot >= 0 ? slot : -2;
        }

        foreach (var (register, b) in vertex._textureRegisters)
            _textureRegisters.TryAdd(registerBase + register, (Slot(b.Ub), b.ResourceIndex));
        foreach (var (register, b) in vertex._samplerRegisters)
            _samplerRegisters.TryAdd(registerBase + register, (Slot(b.Ub), b.ResourceIndex));
    }
}
