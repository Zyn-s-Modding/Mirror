using System;
using System.Collections.Generic;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Materials;

/* The pins of a material's own node (UMaterialGraph::RebuildGraph), what each is called for the
 * shading model (FMaterialAttributeDefinitionMap::GetDisplayNameForMaterial), and which of them the
 * material's setup actually reads (UMaterial::IsPropertyActive). The editor dims the rest. */
internal static class MaterialAttributes
{
    public sealed class Setup
    {
        public Setup(JObject material)
        {
            Domain = EnumValue(material["MaterialDomain"]) ?? "MD_Surface";
            BlendMode = EnumValue(material["BlendMode"]) ?? "BLEND_Opaque";
            ShadingModel = EnumValue(material["ShadingModel"]) ?? "MSM_DefaultLit";
            Lighting = EnumValue(material["TranslucencyLightingMode"]) ?? "TLM_VolumetricNonDirectional";
            UsesAttributes = Bool(material["bUseMaterialAttributes"]);
            CustomizedUVs = Integer(material["NumCustomizedUVs"]);
            UsesDistortion = Bool(material["bUsesDistortion"]);
        }

        public string Domain { get; }
        public string BlendMode { get; }
        public string ShadingModel { get; }
        public string Lighting { get; }
        public bool UsesAttributes { get; }
        public int CustomizedUVs { get; }
        public bool UsesDistortion { get; }

        public bool IsTranslucent => BlendMode is not ("BLEND_Opaque" or "BLEND_Masked");
        public bool IsMasked => BlendMode == "BLEND_Masked";
        public bool IsModulate => BlendMode == "BLEND_Modulate";
        public bool IsLit => ShadingModel != "MSM_Unlit";
        public bool IsVolumetricLighting => Lighting is "TLM_VolumetricNonDirectional" or "TLM_VolumetricDirectional"
            or "TLM_VolumetricPerVertexNonDirectional" or "TLM_VolumetricPerVertexDirectional";
        public bool IsNonDirectionalLighting => Lighting is "TLM_VolumetricNonDirectional" or "TLM_VolumetricPerVertexNonDirectional";

        public bool Has(params string[] models) => ShadingModel == "MSM_FromMaterialExpression" || Array.IndexOf(models, ShadingModel) >= 0;
    }

    public readonly record struct Pin(string Label, string Property, int ArrayIndex, bool Active);

    public static IEnumerable<Pin> RootPins(Setup setup)
    {
        if (setup.UsesAttributes)
        {
            yield return new Pin("Material Attributes", "MaterialAttributes", -1, true);
            yield break;
        }

        foreach (var property in Order)
        {
            yield return new Pin(Label(property, setup), property, -1, IsActive(property, setup));

            if (property != "Refraction") continue;

            for (var uv = 0; uv < setup.CustomizedUVs; uv++)
            {
                yield return new Pin($"Customized UV{uv}", "CustomizedUVs", uv, true);
            }
        }
    }

    private static readonly string[] Order =
    [
        "BaseColor", "Metallic", "Specular", "Roughness", "Anisotropy", "EmissiveColor", "Opacity", "OpacityMask", "Normal", "Tangent",
        "WorldPositionOffset", "SubsurfaceColor", "ClearCoat", "ClearCoatRoughness", "AmbientOcclusion", "Refraction",
        "PixelDepthOffset", "ShadingModelFromMaterialExpression", "SurfaceThickness", "Displacement"
    ];

    private static string Label(string property, Setup setup) => property switch
    {
        "BaseColor" => setup.Domain == "MD_Volume" ? "Albedo" : "Base Color",
        "EmissiveColor" => "Emissive Color",
        "OpacityMask" => "Opacity Mask",
        "WorldPositionOffset" => "World Position Offset",
        "SubsurfaceColor" => setup.Domain == "MD_Volume" ? "Extinction" : setup.ShadingModel == "MSM_Cloth" ? "Fuzz Color" : "Subsurface Color",
        "ClearCoat" => setup.ShadingModel switch
        {
            "MSM_ClearCoat" => "Clear Coat",
            "MSM_Hair" => "Backlit",
            "MSM_Cloth" => "Cloth",
            "MSM_Eye" => "Iris Mask",
            "MSM_SubsurfaceProfile" => "Curvature",
            _ => "Custom Data 0"
        },
        "ClearCoatRoughness" => setup.ShadingModel switch
        {
            "MSM_ClearCoat" => "Clear Coat Roughness",
            "MSM_Eye" => "Iris Distance",
            _ => "Custom Data 1"
        },
        "AmbientOcclusion" => "Ambient Occlusion",
        "PixelDepthOffset" => "Pixel Depth Offset",
        "ShadingModelFromMaterialExpression" => "Shading Model",
        "SurfaceThickness" => "Surface Thickness",
        _ => property
    };

    private static bool IsActive(string property, Setup setup)
    {
        switch (setup.Domain)
        {
            case "MD_PostProcess":
                return property == "EmissiveColor";
            case "MD_LightFunction":
                return property == "EmissiveColor";
            case "MD_DeferredDecal":
                return property is "BaseColor" or "Metallic" or "Specular" or "Roughness" or "EmissiveColor" or "Opacity" or "Normal"
                    or "AmbientOcclusion";
            case "MD_Volume":
                return property is "EmissiveColor" or "BaseColor" or "SubsurfaceColor" or "AmbientOcclusion";
            case "MD_UI":
                return property == "EmissiveColor" || property == "WorldPositionOffset"
                    || property == "Opacity" && setup.IsTranslucent || property == "OpacityMask" && setup.IsMasked;
        }

        var volumetric = setup.IsTranslucent && setup.IsVolumetricLighting;

        return property switch
        {
            "Refraction" => setup.IsTranslucent && !setup.IsModulate || setup.Has("MSM_SingleLayerWater"),
            "Opacity" => setup.IsTranslucent && !setup.IsModulate || setup.Has("MSM_Subsurface", "MSM_PreintegratedSkin", "MSM_TwoSidedFoliage", "MSM_SubsurfaceProfile", "MSM_Cloth"),
            "OpacityMask" => setup.IsMasked,
            "BaseColor" or "AmbientOcclusion" => setup.IsLit,
            "Specular" or "Roughness" => setup.IsLit && !volumetric,
            "Metallic" => setup.IsLit && !volumetric && !setup.Has("MSM_Hair", "MSM_Eye") || setup.ShadingModel == "MSM_FromMaterialExpression",
            "Anisotropy" => setup.Has("MSM_DefaultLit", "MSM_ClearCoat") && !volumetric,
            "Normal" => setup.IsLit && !(setup.IsTranslucent && setup.IsNonDirectionalLighting) || setup.UsesDistortion,
            "Tangent" => setup.Has("MSM_DefaultLit", "MSM_ClearCoat") && !volumetric,
            "SubsurfaceColor" => setup.Has("MSM_Subsurface", "MSM_PreintegratedSkin", "MSM_TwoSidedFoliage", "MSM_Cloth"),
            "ClearCoat" => setup.Has("MSM_ClearCoat", "MSM_Hair", "MSM_Cloth", "MSM_Eye", "MSM_SubsurfaceProfile"),
            "ClearCoatRoughness" => setup.Has("MSM_ClearCoat", "MSM_Eye"),
            "EmissiveColor" or "WorldPositionOffset" => true,
            "PixelDepthOffset" => !setup.IsTranslucent,
            "ShadingModelFromMaterialExpression" => setup.ShadingModel == "MSM_FromMaterialExpression",
            "SurfaceThickness" => false,
            "Displacement" => true,
            _ => true
        };
    }

    /* The attributes SetMaterialAttributes names by guid (FMaterialAttributeDefinitionMap) */
    private static readonly Dictionary<string, string> ByGuid = new(StringComparer.OrdinalIgnoreCase)
    {
        ["69B8D336-16ED4D49-9AA49729-2F050F7A"] = "BaseColor",
        ["57C3A161-7F064296-B00B24A5-A496F34C"] = "Metallic",
        ["9FDAB399-25564CC9-8CD2D572-C12C8FED"] = "Specular",
        ["D1DD967C-4CAD47D3-9E6346FB-08ECF210"] = "Roughness",
        ["55E2B4FB-C1C54DB2-9F11875F-7231EB1E"] = "Anisotropy",
        ["B769B54D-D08D4440-ABC21BA6-CD27D0E2"] = "EmissiveColor",
        ["B8F50FBA-2A754EC1-9EF672CF-EB27BF51"] = "Opacity",
        ["679FFB17-2BB5422C-AD520483-166E0C75"] = "OpacityMask",
        ["0FA2821A-200F4A4A-B719B789-C1259C64"] = "Normal",
        ["D5F8E9CF-CDC3468D-B10E4465-596A7BBA"] = "Tangent",
        ["F905F895-D5814314-916D2434-8C40CE9E"] = "WorldPositionOffset",
        ["5B8FC679-51CE4082-9D777BEE-F4F72C44"] = "SubsurfaceColor",
        ["9E502E69-3C8F48FA-94645CFD-28E5428D"] = "ClearCoat",
        ["BE4F2FFD-12FC4296-B0124EEA-12C28D92"] = "ClearCoatRoughness",
        ["E8EBD0AD-B1654CBE-B079C3A8-B39B9F15"] = "AmbientOcclusion",
        ["D0B0FA03-14D74455-A851BAC5-81A0788B"] = "Refraction",
        ["0AC97EC3-E3D047BA-B610167D-C4D919FF"] = "PixelDepthOffset",
        ["D9423FFF-D77E4D82-8FF9CF5E-055D1255"] = "ShadingModel"
    };

    public static string? NameOf(string? guid) => guid is not null && ByGuid.TryGetValue(guid, out var name) ? name : null;
}
