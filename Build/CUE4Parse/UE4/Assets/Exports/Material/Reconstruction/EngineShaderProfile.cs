// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Shaders.Dxbc;
using CUE4Parse.UE4.Versions;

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

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<EGame, EngineShaderProfile> ByGame = new();

    /* The profile for a game whose shaders come from a shader library or an FMaterialShaderMapContent
     * (4.25 on): its own release's View layout, with the rewrites of its engine generation. A UE4 game
     * gets the 4.x ones, which also keep to the nodes a UE4 editor has. */
    public static EngineShaderProfile For(EGame game) => ByGame.GetOrAdd(game, g =>
    {
        if (g >= EGame.GAME_UE5_7) return UE57;
        var view = ViewUniformLayouts.For(g);
        if (g >= EGame.GAME_UE5_0) return Copy(UE57, view, UE57.PassLayouts, UE57.PixelDepthIsPositionW, $"{UE57.Name}/{VersionName(g)}");
        var generation = g < EGame.GAME_UE4_20 ? UE416 : UE420;
        return Copy(generation, view, generation.PassLayouts, generation.PixelDepthIsPositionW, VersionName(g));
    });

    /* A profile with another release's View layout, for an inline shader map of a version between the
     * two the shader map formats were taken from */
    public EngineShaderProfile WithView(EGame game)
    {
        if (!ViewUniformLayouts.IsKnown(game) || game == EGame.GAME_UE4_16 || game == EGame.GAME_UE4_20) return this;
        return Copy(this, ViewUniformLayouts.For(game), PassLayouts, PixelDepthIsPositionW, VersionName(game));
    }

    private static string VersionName(EGame game)
    {
        var name = game.ToString();
        var marker = name.IndexOf("UE", StringComparison.Ordinal);
        return marker < 0 ? name : name[(marker + 2)..].Replace('_', '.');
    }

    public EngineShaderProfile WithLayouts(UniformLayoutDump dump)
    {
        var passes = PassLayouts.ToDictionary(p => p.Key, p => p.Value);
        foreach (var (name, layout) in dump.Layouts)
            if (name != "View") passes[name] = layout;
        return Copy(this, dump.Layouts.GetValueOrDefault("View") ?? ViewLayout, passes, PixelDepthIsPositionW);
    }

    private static EngineShaderProfile Copy(EngineShaderProfile profile, UniformLayout view, IReadOnlyDictionary<string, UniformLayout> passes, bool pixelDepthIsPositionW, string? name = null) => new()
    {
        Name = name ?? profile.Name,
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
