// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System.Collections.Generic;

namespace CUE4Parse.UE4.Shaders.Dxbc;

public static class PassUniformLayouts416
{
    public static readonly UniformLayout Primitive = new(
    [
        new("LocalToWorld", 0, 16, 1, 'f'),
        new("WorldToLocal", 64, 16, 1, 'f'),
        new("ObjectWorldPositionAndRadius", 128, 4, 1, 'f'),
        new("ObjectBounds", 144, 3, 1, 'f'),
        new("LocalToWorldDeterminantSign", 156, 1, 1, 'f'),
        new("ActorWorldPosition", 160, 3, 1, 'f'),
        new("DecalReceiverMask", 172, 1, 1, 'f'),
        new("PerObjectGBufferData", 176, 1, 1, 'f'),
        new("UseSingleSampleShadowFromStationaryLights", 180, 1, 1, 'f'),
        new("UseEditorDepthTest", 184, 1, 1, 'f'),
        new("ObjectOrientation", 192, 4, 1, 'f'),
        new("NonUniformScale", 208, 4, 1, 'f'),
        new("InvNonUniformScale", 224, 4, 1, 'f'),
        new("LocalObjectBoundsMin", 240, 3, 1, 'f'),
        new("LocalObjectBoundsMax", 256, 3, 1, 'f'),
        new("LightingChannelMask", 268, 1, 1, 'u'),
        new("LpvBiasMultiplier", 272, 1, 1, 'f'),
    ],
    [
    ]);

    public static readonly UniformLayout GBuffers = new(
    [
    ],
    [
        "GBufferATexture",
        "GBufferBTexture",
        "GBufferCTexture",
        "GBufferDTexture",
        "GBufferETexture",
        "GBufferVelocityTexture",
        "GBufferATextureNonMS",
        "GBufferBTextureNonMS",
        "GBufferCTextureNonMS",
        "GBufferDTextureNonMS",
        "GBufferETextureNonMS",
        "GBufferVelocityTextureNonMS",
        "GBufferATextureMS",
        "GBufferBTextureMS",
        "GBufferCTextureMS",
        "GBufferDTextureMS",
        "GBufferETextureMS",
        "GBufferVelocityTextureMS",
        "GBufferATextureSampler",
        "GBufferBTextureSampler",
        "GBufferCTextureSampler",
        "GBufferDTextureSampler",
        "GBufferETextureSampler",
        "GBufferVelocityTextureSampler",
    ]);

    public static readonly UniformLayout SpriteVF = new(
    [
        new("AxisLockRight", 0, 4, 1, 'f'),
        new("AxisLockUp", 16, 4, 1, 'f'),
        new("TangentSelector", 32, 4, 1, 'f'),
        new("NormalsSphereCenter", 48, 4, 1, 'f'),
        new("NormalsCylinderUnitDirection", 64, 4, 1, 'f'),
        new("SubImageSize", 80, 4, 1, 'f'),
        new("CameraFacingBlend", 96, 3, 1, 'f'),
        new("RemoveHMDRoll", 108, 1, 1, 'f'),
        new("MacroUVParameters", 112, 4, 1, 'f'),
        new("RotationScale", 128, 1, 1, 'f'),
        new("RotationBias", 132, 1, 1, 'f'),
        new("NormalsType", 136, 1, 1, 'f'),
        new("InvDeltaSeconds", 140, 1, 1, 'f'),
        new("PivotOffset", 144, 2, 1, 'f'),
    ],
    [
    ]);

    public static readonly UniformLayout PrimitiveFade = new(
    [
        new("FadeTimeScaleBias", 0, 2, 1, 'f'),
    ],
    [
    ]);

    public static readonly Dictionary<string, UniformLayout> Layouts = new()
    {
        ["Primitive"] = Primitive,
        ["GBuffers"] = GBuffers,
        ["SpriteVF"] = SpriteVF,
        ["PrimitiveFade"] = PrimitiveFade,
    };
}
