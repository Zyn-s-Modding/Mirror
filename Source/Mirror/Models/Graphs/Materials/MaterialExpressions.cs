using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Media;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Materials;

/* What the material editor shows for each kind of expression, which the expression itself decides
 * in code rather than anything saved with it: its caption (GetCaption, shown in reverse so a
 * parameter reads as its name over "Param (1)"), the colour of its title bar
 * (UMaterialGraphNode::GetNodeTitleColor), what its inputs are called (GetInputName), the outputs
 * its constructor gives it, and whether it starts with its preview open. */
internal static class MaterialExpressions
{
    public const string Prefix = "MaterialExpression";

    public static string ShortName(string type) => type.StartsWith(Prefix, StringComparison.Ordinal) ? type[Prefix.Length..] : type;

    public sealed record Output(string Name, Color? Mask = null);

    /* Whether the input is wired to something. A caption leaves out the constants of inputs that are. */
    public delegate bool IsConnected(string input);

    /* The caption lines, top first: the title, then what goes under it */
    public static List<string> Caption(string name, JObject properties, IsConnected connected, string? functionName)
    {
        string Value(string key, double fallback) => G(Number(properties[key], fallback));

        string Binary(string title, double defaultA, double defaultB)
        {
            if (connected("A") && connected("B")) return title;

            return $"{title}({(connected("A") ? "" : Value("ConstA", defaultA))},{(connected("B") ? "" : Value("ConstB", defaultB))})";
        }

        string ParameterName() => Text(properties["ParameterName"]) ?? "Param";

        switch (name)
        {
            case "Constant": return [Value("R", 0)];
            case "Constant2Vector": return [$"{G(Number(properties["R"]), 3)},{G(Number(properties["G"]), 3)}"];
            case "Constant3Vector":
            {
                var color = properties["Constant"] as JObject;
                return [$"{G(Number(color?["R"]), 3)},{G(Number(color?["G"]), 3)},{G(Number(color?["B"]), 3)}"];
            }
            case "Constant4Vector":
            {
                var color = properties["Constant"] as JObject;
                return [$"{G(Number(color?["R"]), 2)},{G(Number(color?["G"]), 2)},{G(Number(color?["B"]), 2)},{G(Number(color?["A"], 1), 2)}"];
            }

            case "ScalarParameter": return [ParameterName(), $"Param ({Value("DefaultValue", 0)})"];
            case "VectorParameter":
            case "DoubleVectorParameter":
            {
                var value = properties["DefaultValue"] as JObject;
                return [ParameterName(), $"Param ({G(Number(value?["R"]), 3)},{G(Number(value?["G"]), 3)},{G(Number(value?["B"]), 3)},{G(Number(value?["A"]), 3)})"];
            }
            case "StaticSwitchParameter": return [ParameterName(), $"Switch Param ({(Bool(properties["DefaultValue"]) ? "True" : "False")})"];
            case "StaticBoolParameter": return [ParameterName(), $"Static Bool Param ({(Bool(properties["DefaultValue"]) ? "True" : "False")})"];
            case "StaticComponentMaskParameter":
            {
                var mask = string.Concat(new[] { "R", "G", "B", "A" }.Where(channel => Bool(properties["Default" + channel])));
                return [ParameterName(), $"Mask Param ({mask})"];
            }
            case "TextureSampleParameter2D": return [ParameterName(), "Param2D"];
            case "TextureSampleParameterCube": return [ParameterName(), "ParamCube"];
            case "TextureSampleParameter2DArray": return [ParameterName(), "Param2DArray"];
            case "TextureSampleParameterVolume": return [ParameterName(), "ParamVolume"];
            case "TextureSampleParameterSubUV": return [ParameterName(), "Parameter SubUV"];
            case "TextureObjectParameter": return [ParameterName(), "Param Tex Object"];
            case "CurveAtlasRowParameter": return [ParameterName(), "Curve Atlas Row Param"];
            case "RuntimeVirtualTextureSampleParameter": return [ParameterName(), "RVT Param"];
            case "FontSampleParameter": return [ParameterName(), "Font Param"];
            case "CollectionParameter":
            {
                var collection = ExportTable.NameOf(properties["Collection"]);
                return [ParameterName(), collection is null ? "Collection Param" : $"Collection Param ({collection})"];
            }

            case "Add": return [Binary("Add", 0, 1)];
            case "Subtract": return [Binary("Subtract", 1, 1)];
            case "Multiply": return [Binary("Multiply", 0, 1)];
            case "Divide": return [Binary("Divide", 1, 2)];
            case "Max": return [Binary("Max", 0, 1)];
            case "Min": return [Binary("Min", 0, 1)];
            case "Power": return [connected("Exponent") ? "Power" : $"Power(X, {Value("ConstExponent", 2)})"];
            case "LinearInterpolate":
            {
                if (connected("A") && connected("B") && connected("Alpha")) return ["Lerp"];

                return [$"Lerp({(connected("A") ? "" : Value("ConstA", 0))},{(connected("B") ? "" : Value("ConstB", 1))},{(connected("Alpha") ? "" : Value("ConstAlpha", 0.5))})"];
            }
            case "ComponentMask":
            {
                var channels = string.Concat(new[] { "R", "G", "B", "A" }.Where(channel => Bool(properties[channel])).Select(channel => " " + channel));
                return [$"Mask ({channels} )"];
            }
            case "TextureCoordinate": return [$"TexCoord[{Integer(properties["CoordinateIndex"])}]"];
            case "OneMinus": return ["1-x"];
            case "AppendVector": return ["Append"];
            case "DotProduct": return ["Dot"];
            case "CrossProduct": return ["Cross"];
            case "SquareRoot": return ["Sqrt"];
            case "Logarithm2": return ["Log2"];
            case "Logarithm10": return ["Log10"];
            case "ConstantBiasScale": return [$"ConstantBiasScale({Value("Bias", 1)},{Value("Scale", 0.5)})"];
            case "Clamp": return ["Clamp"];
            case "StaticSwitch": return ["Switch"];
            case "StaticBool": return [$"Static Bool {(Bool(properties["Value"]) ? "(True)" : "(False)")}"];
            case "Panner": return ["Panner"];
            case "Rotator": return ["Rotator"];
            case "DepthFade": return ["Depth Fade"];
            case "ParticleColor": return ["Particle Color"];
            case "ParticleRandom": return ["Particle Random Value"];
            case "ParticlePositionWS": return ["Particle Position"];
            case "ParticleRadius": return ["Particle Radius"];
            case "ParticleSize": return ["Particle Size"];
            case "ParticleDirection": return ["Particle Direction"];
            case "ParticleSpeed": return ["Particle Speed"];
            case "ParticleRelativeTime": return ["Particle Relative Time"];
            case "ParticleSubUV": return ["Particle SubUV"];
            case "VertexColor": return ["Vertex Color"];
            case "WorldPosition": return [WorldPositionCaption(EnumValue(properties["WorldPositionShaderOffset"]))];
            case "CameraPositionWS": return ["Camera Position"];
            case "ObjectPositionWS": return ["Object Position"];
            case "ActorPositionWS": return ["Actor Position"];
            case "CameraVectorWS": return ["Camera Vector"];
            case "ReflectionVectorWS": return ["Reflection Vector"];
            case "ObjectRadius": return ["Object Radius"];
            case "ObjectBounds": return ["Object Bounds"];
            case "PixelDepth": return ["Pixel Depth"];
            case "SceneDepth": return ["Scene Depth"];
            case "PerInstanceRandom": return ["PerInstanceRandom"];
            case "PerInstanceFadeAmount": return ["PerInstanceFadeAmount"];
            case "TwoSidedSign": return ["TwoSidedSign"];
            case "PreSkinnedPosition": return ["Pre-Skinned Local Position"];
            case "PreSkinnedNormal": return ["Pre-Skinned Local Normal"];
            case "SceneTexture": return [$"SceneTexture:{SceneTextureName(EnumValue(properties["SceneTextureId"]))}"];
            case "TextureSample": return ["Texture Sample"];
            case "TextureObject": return ["Texture Object"];
            case "TextureProperty": return ["Texture Property"];
            case "Custom": return [Text(properties["Description"]) ?? "Custom"];
            case "DynamicParameter": return ["Dynamic Parameter"];
            case "QualitySwitch": return ["Quality Switch"];
            case "ShadingPathSwitch": return ["Shading Path Switch"];
            case "FeatureLevelSwitch": return ["Feature Level Switch"];
            case "VectorNoise": return ["Vector Noise"];
            case "ShadingModel": return [$"Shading Model ({EnumValue(properties["ShadingModel"])?.Replace("MSM_", "") ?? "DefaultLit"})"];
            case "MaterialFunctionCall": return [functionName ?? "Unspecified Function"];
            case "FunctionInput": return [$"Input {Text(properties["InputName"]) ?? "In"} ({FunctionInputType(EnumValue(properties["InputType"]))})"];
            case "FunctionOutput": return [$"Output {Text(properties["OutputName"]) ?? "Result"}"];
            case "NamedRerouteDeclaration": return [Text(properties["Name"]) ?? "Name"];
            case "Transform":
            {
                var from = EnumValue(properties["TransformSourceType"])?.Replace("TRANSFORMSOURCE_", "") ?? "Tangent";
                var to = EnumValue(properties["TransformType"])?.Replace("TRANSFORM_", "") ?? "World";
                return [$"Transform Vector ({from} to {to})"];
            }
            case "TransformPosition":
            {
                var from = EnumValue(properties["TransformSourceType"])?.Replace("TRANSFORMPOSSOURCE_", "") ?? "Local";
                var to = EnumValue(properties["TransformType"])?.Replace("TRANSFORMPOSSOURCE_", "") ?? "Absolute World";
                return [$"Transform Position ({from} to {to})"];
            }
            case "MaterialXRemap": return ["Remap"];
            case "MakeMaterialAttributes": return ["MakeMaterialAttributes"];
            case "BreakMaterialAttributes": return ["BreakMaterialAttributes"];
            case "SetMaterialAttributes": return ["SetMaterialAttributes"];
            case "GetMaterialAttributes": return ["GetMaterialAttributes"];
            case "BlendMaterialAttributes": return ["BlendMaterialAttributes"];
            case "VertexNormalWS": return ["VertexNormalWS"];
            case "PixelNormalWS": return ["PixelNormalWS"];
            case "VertexTangentWS": return ["VertexTangentWS"];
            case "ScreenPosition": return ["ScreenPosition"];
            case "RotateAboutAxis": return ["RotateAboutAxis"];
            case "SphereMask": return ["SphereMask"];
            case "SmoothStep": return ["SmoothStep"];
            case "Time": return [Bool(properties["bOverride_Period"]) ? $"Time (Period) ({Value("Period", 0)})" : "Time"];
            case "Sine": return [Number(properties["Period"], 1) == 1 ? "Sine" : $"Sine({Value("Period", 1)})"];
            case "Cosine": return [Number(properties["Period"], 1) == 1 ? "Cosine" : $"Cosine({Value("Period", 1)})"];
        }

        return [Friendly(name)];
    }

    private static string WorldPositionCaption(string? offset) => offset switch
    {
        "WPT_ExcludeAllShaderOffsets" => "Absolute World Position (Excluding Material Offsets)",
        "WPT_CameraRelative" => "Camera Relative World Position",
        "WPT_CameraRelativeNoOffsets" => "Camera Relative World Position (Excluding Material Offsets)",
        _ => "Absolute World Position"
    };

    private static string SceneTextureName(string? id) => id?.Replace("PPI_", "") ?? "SceneColor";

    private static string FunctionInputType(string? type) => type?.Replace("FunctionInput_", "") switch
    {
        "Scalar" => "S",
        "Vector2" => "V2",
        "Vector3" or null => "V3",
        "Vector4" => "V4",
        "Texture2D" => "T2d",
        "TextureCube" => "TCube",
        "Texture2DArray" => "T2dArr",
        "VolumeTexture" => "TVol",
        "StaticBool" => "SB",
        "MaterialAttributes" => "MA",
        "TextureExternal" => "TExt",
        "Bool" => "Bool",
        "Substrate" => "Substrate",
        { } other => other
    };

    /* Expressions the engine marks as reading shader input data: their title bar is the event red,
     * and while they are collapsed their title says so */
    private static readonly HashSet<string> ShaderInputData =
    [
        "ScreenPosition", "WorldPosition", "CameraVectorWS", "CameraPositionWS", "VertexColor", "ParticleColor", "PixelNormalWS",
        "VertexNormalWS", "ReflectionVectorWS", "ObjectPositionWS", "ActorPositionWS", "LightVector", "ParticlePositionWS",
        "ParticleRadius", "ParticleRandom", "ParticleSize", "ParticleDirection", "ParticleSpeed", "ParticleRelativeTime",
        "ParticleMotionBlurFade", "ParticleMacroUV", "ParticleSpriteRotation", "Time", "DeltaTime", "RealTime", "PixelDepth",
        "SceneDepth", "SceneTexelSize", "ViewProperty", "TwoSidedSign", "ObjectRadius", "ObjectBounds", "ObjectOrientation",
        "PreSkinnedPosition", "PreSkinnedNormal", "PreSkinnedLocalBounds", "VertexTangentWS", "PerInstanceRandom",
        "PerInstanceFadeAmount", "PerInstanceCustomData", "PerInstanceCustomData3Vector", "EyeAdaptation", "AtmosphericFogColor",
        "ScreenTexelSize", "PixelNormalWS", "LightmapUVs", "PrecomputedAOMask", "DistanceToNearestSurface", "DistanceFieldGradient",
        "SceneColor", "SceneTexture", "DecalMipmapLevel", "DecalLifetimeOpacity", "DecalDerivative", "LocalPosition",
        "InstanceLocalPosition", "ObjectLocalBounds", "SkyAtmosphereLightDirection", "SkyAtmosphereViewLuminance",
        "CloudSampleAttribute", "VolumetricAdvancedMaterialInput", "AntialiasedTextureMask", "ParticleSubUVProperties"
    ];

    public static bool IsShaderInputData(string name) => ShaderInputData.Contains(name);

    public static bool IsParameter(string name) =>
        name.EndsWith("Parameter", StringComparison.Ordinal) || name.Contains("Parameter2D") || name.Contains("ParameterCube")
        || name.Contains("ParameterVolume") || name.Contains("ParameterSubUV") || name.Contains("Parameter2DArray");

    public static bool IsTexture(string name) =>
        name.StartsWith("TextureSample", StringComparison.Ordinal) || name.StartsWith("TextureObject", StringComparison.Ordinal)
        || name is "ParticleSubUV" or "AntialiasedTextureMask" or "SparseVolumeTextureSample" or "RuntimeVirtualTextureSample"
            or "RuntimeVirtualTextureSampleParameter" or "TextureCollection";

    /* GetNodeTitleColor, in its own order: the first that matches wins */
    public static Color? TitleColor(string name)
    {
        if (name is "StaticBool" or "StaticBoolParameter") return UnrealColors.Boolean;
        if (name is "Constant" or "ScalarParameter") return UnrealColors.Float;
        if (name is "Constant2Vector" or "Constant3Vector" or "Constant4Vector" or "VectorParameter" or "DoubleVectorParameter") return UnrealColors.Vector;
        if (IsTexture(name) || name is "FontSample" or "FontSampleParameter") return UnrealColors.Object;
        if (IsShaderInputData(name) || name is "FunctionInput" or "TextureCoordinate" or "TextureProperty" or "ViewSize") return UnrealColors.EventTitle;
        if (name is "MaterialFunctionCall" or "MaterialAttributeLayers") return UnrealColors.FunctionCallTitle;
        if (name is "FunctionOutput" || name.EndsWith("Output", StringComparison.Ordinal) && name != "FunctionOutput") return UnrealColors.ResultTitle;
        if (IsParameter(name) || name == "DynamicParameter") return UnrealColors.MaterialParameterTitle;

        return null;
    }

    /* Whether the node opens with its preview showing. Most start collapsed; these the engine opens */
    public static bool StartsExpanded(string name) =>
        IsTexture(name) || name is "Constant3Vector" or "Constant4Vector" or "DepthFade" or "Custom" or "FunctionInput"
            or "FunctionOutput" or "StaticComponentMaskParameter" or "Noise" or "SceneTexture" or "ParticleSubUV";

    /* No preview window at all */
    public static bool HidesPreview(string name) =>
        name is "Reroute" or "NamedRerouteDeclaration" or "NamedRerouteUsage" or "Comment" or "MaterialFunctionCall"
            or "PinBase" or "Composite" or "ScalarParameter" or "StaticBoolParameter" or "StaticSwitchParameter";

    private static readonly Color AlphaMask = UnrealColors.MaterialAlphaPin;

    private static readonly Output[] Rgba =
    [
        new("RGB"), new("R", UnrealColors.Red), new("G", UnrealColors.Green), new("B", UnrealColors.Blue), new("A", AlphaMask), new("RGBA")
    ];

    private static readonly Output[] ColorChannels =
    [
        new(""), new("", UnrealColors.Red), new("", UnrealColors.Green), new("", UnrealColors.Blue), new("", AlphaMask)
    ];

    private static readonly string[] MaterialAttributeOutputs =
    [
        "BaseColor", "Metallic", "Specular", "Roughness", "Anisotropy", "EmissiveColor", "Opacity", "OpacityMask", "Normal", "Tangent",
        "WorldPositionOffset", "SubsurfaceColor", "ClearCoat", "ClearCoatRoughness", "AmbientOcclusion", "Refraction",
        "CustomizedUV0", "CustomizedUV1", "CustomizedUV2", "CustomizedUV3", "CustomizedUV4", "CustomizedUV5", "CustomizedUV6",
        "CustomizedUV7", "PixelDepthOffset", "ShadingModel", "Displacement"
    ];

    /* The outputs the constructor sets up, for when the asset didn't save its own */
    public static IReadOnlyList<Output> DefaultOutputs(string name)
    {
        if (name.StartsWith("TextureSample", StringComparison.Ordinal) || name is "ParticleSubUV" or "AntialiasedTextureMask") return Rgba;

        return name switch
        {
            "Constant2Vector" => [new(""), new("", UnrealColors.Red), new("", UnrealColors.Green)],
            "Constant3Vector" => [new(""), new("", UnrealColors.Red), new("", UnrealColors.Green), new("", UnrealColors.Blue)],
            "Constant4Vector" or "VectorParameter" or "DoubleVectorParameter" or "VertexColor" or "ParticleColor" or "CurveAtlasRowParameter" => ColorChannels,
            "DynamicParameter" => [new("Param1"), new("Param2"), new("Param3"), new("Param4")],
            "SceneTexture" => [new("Color"), new("Size"), new("InvSize")],
            "ScreenPosition" => [new("ViewportUV"), new("PixelPosition")],
            "BreakMaterialAttributes" => MaterialAttributeOutputs.Select(output => new Output(output)).ToArray(),
            "ObjectBounds" => [new(""), new("", UnrealColors.Red), new("", UnrealColors.Green), new("", UnrealColors.Blue)],
            "RuntimeVirtualTextureSample" or "RuntimeVirtualTextureSampleParameter" =>
                [new("BaseColor"), new("Specular"), new("Roughness"), new("Normal"), new("WorldHeight"), new("Mask"), new("Displacement")],
            "Reroute" or "NamedRerouteDeclaration" or "NamedRerouteUsage" => [new("")],
            "FunctionOutput" or "CustomOutput" or "Comment" => [],
            _ => [new("")]
        };
    }

    /* The colour an output's mask gives its pin, when the expression shows mask colours */
    public static Color? MaskColor(JObject output)
    {
        if (Integer(output["Mask"]) == 0) return null;

        var r = Integer(output["MaskR"]) != 0;
        var g = Integer(output["MaskG"]) != 0;
        var b = Integer(output["MaskB"]) != 0;
        var a = Integer(output["MaskA"]) != 0;

        return (r, g, b, a) switch
        {
            (true, false, false, false) => UnrealColors.Red,
            (false, true, false, false) => UnrealColors.Green,
            (false, false, true, false) => UnrealColors.Blue,
            (false, false, false, true) => AlphaMask,
            _ => null
        };
    }

    /* GetInputName: the property's own name unless the expression says otherwise. A lone input
     * called "Input" goes without a label, the way the editor draws one. */
    public static string InputLabel(string name, string property, JObject properties)
    {
        switch (name)
        {
            case var _ when name.StartsWith("TextureSample", StringComparison.Ordinal) || name is "TextureObject" or "ParticleSubUV":
                return property switch
                {
                    "Coordinates" => "UVs",
                    "TextureObject" => "Tex",
                    "MipValue" => EnumValue(properties["MipValueMode"]) == "TMVM_MipBias" ? "Bias" : "Level",
                    "CoordinatesDX" => "DDX(UVs)",
                    "CoordinatesDY" => "DDY(UVs)",
                    "AutomaticViewMipBiasValue" => "Apply View MipBias",
                    _ => Friendly(property)
                };

            case "Power" when property == "Exponent": return "Exp";
            case "DepthFade" when property == "InOpacity": return "Opacity";
            case "If":
                return property switch
                {
                    "AGreaterThanB" => "A > B",
                    "AEqualsB" => "A == B",
                    "ALessThanB" => "A < B",
                    _ => property
                };
            case "StaticSwitch" or "StaticSwitchParameter":
                return property switch
                {
                    "A" => "True",
                    "B" => "False",
                    _ => property
                };
            case "FunctionInput" when property == "Preview": return "Preview";
            case "Panner" or "Rotator" when property == "Coordinate": return "Coordinate";
        }

        /* A node whose one input is the thing it passes on leaves that input unlabelled */
        if (property == "Input" || name is "FunctionOutput" or "Reroute" or "NamedRerouteDeclaration") return string.Empty;

        return property;
    }

    /* Inputs the expression hides for how it is set up */
    public static bool IsInputShown(string name, string property, JObject properties)
    {
        if (name.StartsWith("TextureSample", StringComparison.Ordinal) || name is "TextureObject" or "ParticleSubUV")
        {
            var mode = EnumValue(properties["MipValueMode"]) ?? "TMVM_None";

            return property switch
            {
                "MipValue" => mode is "TMVM_MipLevel" or "TMVM_MipBias",
                "CoordinatesDX" or "CoordinatesDY" => mode == "TMVM_Derivative",
                "TextureObject" => !IsParameter(name),
                _ => true
            };
        }

        return true;
    }

    /* Inputs of the expressions most often met, in the order the editor declares them, for a build
     * whose editor layout isn't known. Any other expression shows the inputs it has saved. */
    public static readonly Dictionary<string, string[]> KnownInputs = new()
    {
        ["Add"] = ["A", "B"], ["Subtract"] = ["A", "B"], ["Multiply"] = ["A", "B"], ["Divide"] = ["A", "B"],
        ["Max"] = ["A", "B"], ["Min"] = ["A", "B"], ["DotProduct"] = ["A", "B"], ["CrossProduct"] = ["A", "B"],
        ["AppendVector"] = ["A", "B"], ["Distance"] = ["A", "B"], ["LinearInterpolate"] = ["A", "B", "Alpha"],
        ["Power"] = ["Base", "Exponent"], ["Clamp"] = ["Input", "Min", "Max"], ["Saturate"] = ["Input"], ["OneMinus"] = ["Input"],
        ["Abs"] = ["Input"], ["Floor"] = ["Input"], ["Ceil"] = ["Input"], ["Frac"] = ["Input"], ["Round"] = ["Input"],
        ["Truncate"] = ["Input"], ["Sine"] = ["Input"], ["Cosine"] = ["Input"], ["SquareRoot"] = ["Input"], ["Normalize"] = ["VectorInput"],
        ["ComponentMask"] = ["Input"], ["ConstantBiasScale"] = ["Input"], ["Desaturation"] = ["Input", "Fraction"],
        ["Panner"] = ["Coordinate", "Time", "Speed"], ["Rotator"] = ["Coordinate", "Time"], ["DepthFade"] = ["InOpacity", "FadeDistance"],
        ["Fresnel"] = ["ExponentIn", "BaseReflectFractionIn", "Normal"], ["If"] = ["A", "B", "AGreaterThanB", "AEqualsB", "ALessThanB"],
        ["StaticSwitch"] = ["A", "B", "Value"], ["StaticSwitchParameter"] = ["A", "B"], ["SmoothStep"] = ["Min", "Max", "Value"],
        ["Step"] = ["Y", "X"], ["SphereMask"] = ["A", "B", "Radius", "Hardness"], ["Transform"] = ["Input"], ["TransformPosition"] = ["Input"],
        ["DDX"] = ["Value"], ["DDY"] = ["Value"], ["Reroute"] = ["Input"], ["NamedRerouteDeclaration"] = ["Input"],
        ["FunctionOutput"] = ["A"], ["FunctionInput"] = ["Preview"], ["StaticComponentMaskParameter"] = ["Input"],
        ["TextureSample"] = ["Coordinates", "TextureObject", "MipValue", "CoordinatesDX", "CoordinatesDY", "AutomaticViewMipBiasValue"],
        ["TextureSampleParameter2D"] = ["Coordinates", "TextureObject", "MipValue", "CoordinatesDX", "CoordinatesDY", "AutomaticViewMipBiasValue"],
        ["BlendMaterialAttributes"] = ["A", "B", "Alpha"], ["GetMaterialAttributes"] = ["MaterialAttributes"],
        ["RotateAboutAxis"] = ["NormalizedRotationAxis", "RotationAngle", "PivotPoint", "Position"],
        ["VertexInterpolator"] = ["Input"], ["Noise"] = ["Position", "FilterWidth"], ["VectorNoise"] = ["Position"],
        ["TextureCoordinate"] = [], ["ScalarParameter"] = [], ["VectorParameter"] = [], ["Constant"] = [], ["Constant2Vector"] = [],
        ["Constant3Vector"] = [], ["Constant4Vector"] = [], ["Time"] = [], ["WorldPosition"] = [], ["VertexColor"] = [], ["ParticleColor"] = [],
        ["TextureObjectParameter"] = [], ["TextureObject"] = [], ["StaticBool"] = [], ["StaticBoolParameter"] = [],
        ["QualitySwitch"] = ["Default", "Inputs", "Inputs[1]", "Inputs[2]", "Inputs[3]", "Inputs[4]"],
        ["ShadingPathSwitch"] = ["Default", "Inputs", "Inputs[1]", "Inputs[2]", "Inputs[3]"],
        ["FeatureLevelSwitch"] = ["Default", "Inputs", "Inputs[1]", "Inputs[2]", "Inputs[3]", "Inputs[4]"],
        ["MakeMaterialAttributes"] =
        [
            "BaseColor", "Metallic", "Specular", "Roughness", "Anisotropy", "EmissiveColor", "Opacity", "OpacityMask", "Normal", "Tangent",
            "WorldPositionOffset", "SubsurfaceColor", "ClearCoat", "ClearCoatRoughness", "AmbientOcclusion", "Refraction",
            "CustomizedUVs", "CustomizedUVs[1]", "CustomizedUVs[2]", "CustomizedUVs[3]", "CustomizedUVs[4]", "CustomizedUVs[5]",
            "CustomizedUVs[6]", "CustomizedUVs[7]", "PixelDepthOffset", "ShadingModel", "Displacement"
        ]
    };

    /* The names a static array's inputs are shown by, where the expression gives them names */
    public static string ArrayInputLabel(string name, string property, int index) => (name, property) switch
    {
        ("QualitySwitch", "Inputs") => index switch { 0 => "Low", 1 => "High", 2 => "Medium", 3 => "Epic", _ => $"Inputs {index}" },
        ("ShadingPathSwitch", "Inputs") => index switch { 0 => "Deferred", 1 => "Forward", 2 => "Mobile", _ => $"Inputs {index}" },
        ("FeatureLevelSwitch", "Inputs") => index switch { 0 => "ES2", 1 => "ES3_1", 2 => "SM4", 3 => "SM5", 4 => "SM6", _ => $"Inputs {index}" },
        ("MakeMaterialAttributes", "CustomizedUVs") => $"CustomizedUV{index}",
        _ => index == 0 ? property : $"{property}[{index}]"
    };
}
