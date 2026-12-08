// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Shaders.Dxbc;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public sealed class EngineShaderProfile
{
    public required string Name { get; init; }
    public required bool IsLegacy { get; init; }
    public required UniformLayout ViewLayout { get; init; }
    public required IReadOnlyDictionary<string, UniformLayout> PassLayouts { get; init; }
    public IReadOnlyList<string> PreferredBasePasses { get; init; } = [];
    public Func<SxFactory, Sx, Sx?>? PreRewrite { get; init; }
    public Func<SxFactory, Sx, Sx?>? PostRewrite { get; init; }
    public Func<SxFactory, MaterialShaderBinder, Sx, Sx?>? PostProcessRewrite { get; init; }
    public Func<SxFactory, Sx, Sx?>? Lighting { get; init; }
    public Func<SxFactory, Sx?, List<string>, Sx>? AmbientOcclusion { get; init; }
    public Func<SxFactory, Sx, Sx>? NormalFixup { get; init; }
    public Func<SxFactory, Sx, Sx?>? VertexInputs { get; init; }
    public bool DeferredWithoutPassBuffer { get; init; }
    public bool SkipsVelocityTargets { get; init; }
    public bool PixelDepthIsPositionW { get; init; }

    public int BasePassRank(string type)
    {
        for (var i = 0; i < PreferredBasePasses.Count; i++)
            if (PreferredBasePasses[i] == type) return i;
        return PreferredBasePasses.Count;
    }

    public bool IsDeferred(DxbcShader shader, int targets)
        => targets >= 4 && (DeferredWithoutPassBuffer || shader.UniformBufferNames.Contains("OpaqueBasePass"));

    public bool IsIntegerViewMember(string name)
        => ViewLayout.Members.FirstOrDefault(m => m.Name == name) is { Kind: 'i' or 'u' };

    public static readonly EngineShaderProfile UE57 = new()
    {
        Name = "5.7",
        IsLegacy = false,
        ViewLayout = new UniformLayout(ViewUniformLayout57.Members, ViewUniformLayout57.Resources),
        PassLayouts = PassUniformLayouts57.Layouts
    };

    public static readonly EngineShaderProfile UE420 = Legacy("4.20", ViewUniformLayout420.Layout, PassUniformLayouts420.Layouts,
        ["TBasePassPSFPrecomputedVolumetricLightmapLightingPolicy", "TBasePassPSFNoLightMapPolicySkylight"]);

    public static readonly EngineShaderProfile UE416 = WithPixelDepth(Legacy("4.16", ViewUniformLayout416.Layout, PassUniformLayouts416.Layouts,
        ["TBasePassPSFNoLightMapPolicySkylight"]));

    private static EngineShaderProfile WithPixelDepth(EngineShaderProfile profile) => Copy(profile, profile.ViewLayout, profile.PassLayouts, true);

    public EngineShaderProfile WithLayouts(UniformLayoutDump dump)
    {
        var passes = PassLayouts.ToDictionary(p => p.Key, p => p.Value);
        foreach (var (name, layout) in dump.Layouts)
            if (name != "View") passes[name] = layout;
        return Copy(this, dump.Layouts.GetValueOrDefault("View") ?? ViewLayout, passes, PixelDepthIsPositionW);
    }

    private static EngineShaderProfile Copy(EngineShaderProfile profile, UniformLayout view, IReadOnlyDictionary<string, UniformLayout> passes, bool pixelDepthIsPositionW) => new()
    {
        Name = profile.Name,
        IsLegacy = profile.IsLegacy,
        ViewLayout = view,
        PassLayouts = passes,
        PreferredBasePasses = profile.PreferredBasePasses,
        PreRewrite = profile.PreRewrite,
        PostRewrite = profile.PostRewrite,
        PostProcessRewrite = profile.PostProcessRewrite,
        Lighting = profile.Lighting,
        AmbientOcclusion = profile.AmbientOcclusion,
        NormalFixup = profile.NormalFixup,
        VertexInputs = profile.VertexInputs,
        DeferredWithoutPassBuffer = profile.DeferredWithoutPassBuffer,
        SkipsVelocityTargets = profile.SkipsVelocityTargets,
        PixelDepthIsPositionW = pixelDepthIsPositionW
    };

    private static EngineShaderProfile Legacy(string name, UniformLayout view, IReadOnlyDictionary<string, UniformLayout> passes, string[] basePasses) => new()
    {
        Name = name,
        IsLegacy = true,
        ViewLayout = view,
        PassLayouts = passes,
        PreferredBasePasses = basePasses,
        PreRewrite = MaterialLegacy.MaskedValue,
        PostRewrite = MaterialLegacy.EngineIdiom,
        PostProcessRewrite = MaterialLegacy.PostProcessIdiom,
        Lighting = MaterialLegacy.LightingSource,
        AmbientOcclusion = MaterialLegacy.AmbientOcclusion,
        NormalFixup = MaterialLegacy.StripTwoSidedSign,
        VertexInputs = MaterialLegacy.VertexFetch,
        DeferredWithoutPassBuffer = true,
        SkipsVelocityTargets = true
    };
}
