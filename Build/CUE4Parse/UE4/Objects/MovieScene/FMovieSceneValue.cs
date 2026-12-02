// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Runtime.CompilerServices;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Objects.Engine.Curves;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Versions;

namespace CUE4Parse.UE4.Objects.MovieScene;

public readonly struct FMovieSceneValue<T> : IUStruct
{
    public readonly T Value;
    public readonly FMovieSceneTangentData Tangent;
    public readonly ERichCurveInterpMode InterpMode;
    public readonly ERichCurveTangentMode TangentMode;

    public FMovieSceneValue(FAssetArchive Ar, T value, bool compact = false)
    {
        /* 4.20 had no serializer for a key, so each one in the channel's Values array is written as
         * tagged properties like any other struct. The caller has already taken the first few bytes as
         * the value, and they were the start of the first tag. */
        if (compact && IsTagged(Ar))
        {
            Ar.Position -= Unsafe.SizeOf<T>();
            var tagged = new FStructFallback(Ar, "MovieSceneFloatValue");
            Value = tagged.GetOrDefault<T>("Value");
            InterpMode = (ERichCurveInterpMode) EnumByte(tagged, "InterpMode", typeof(ERichCurveInterpMode), (byte) ERichCurveInterpMode.RCIM_Cubic);
            TangentMode = (ERichCurveTangentMode) EnumByte(tagged, "TangentMode", typeof(ERichCurveTangentMode), (byte) ERichCurveTangentMode.RCTM_Auto);
            if (tagged.TryGetValue(out FStructFallback tangent, "Tangent"))
            {
                Tangent = new FMovieSceneTangentData(
                    tangent.GetOrDefault<float>("ArriveTangent"),
                    tangent.GetOrDefault<float>("LeaveTangent"),
                    tangent.GetOrDefault<float>("ArriveTangentWeight"),
                    tangent.GetOrDefault<float>("LeaveTangentWeight"),
                    (ERichCurveTangentWeightMode) EnumByte(tangent, "TangentWeightMode", typeof(ERichCurveTangentWeightMode), 0));
            }
            return;
        }

        Value = value;
        if (FSequencerObjectVersion.Get(Ar) < FSequencerObjectVersion.Type.SerializeFloatChannelCompletely)
        {
            InterpMode = Ar.Read<ERichCurveInterpMode>();
            TangentMode = Ar.Read<ERichCurveTangentMode>();
            Tangent = new FMovieSceneTangentData(Ar);
        }
        else
        {
            if (Ar.Game is EGame.GAME_HonorofKingsWorld) compact = true;
            if (compact)
            {
                Tangent = new FMovieSceneTangentData(Ar.Read<float>(), Ar.Read<float>(), Ar.Read<float>(), Ar.Read<float>(), Ar.Read<ERichCurveTangentWeightMode>());
                InterpMode = Ar.Read<ERichCurveInterpMode>();
                TangentMode = Ar.Read<ERichCurveTangentMode>();
                Ar.Position += 1; // Padding
            }
            else
            {
                Tangent = new FMovieSceneTangentData(Ar);
                InterpMode = Ar.Read<ERichCurveInterpMode>();
                TangentMode = Ar.Read<ERichCurveTangentMode>();
                Ar.Position += 2; // Padding
            }
        }
    }

    /* Keys were tagged until 4.21 gave them a serializer of their own */
    internal static bool IsTagged(FAssetArchive Ar) =>
        Ar.Game < EGame.GAME_UE4_21 && !Ar.HasUnversionedProperties;

    /* A TEnumAsByte written tagged carries the entry's name where the enum is known, and the byte where it is not */
    internal static byte EnumByte(FStructFallback holder, string name, Type enumType, byte fallback)
    {
        foreach (var property in holder.Properties)
        {
            if (property.Name.Text != name || property.Tag?.GenericValue is not { } held) continue;
            switch (held)
            {
                case byte b:
                    return b;
                case FName n:
                {
                    var text = n.Text;
                    var colons = text.LastIndexOf("::", StringComparison.Ordinal);
                    if (colons >= 0) text = text[(colons + 2)..];
                    return Enum.TryParse(enumType, text, out var parsed) ? Convert.ToByte(parsed) : fallback;
                }
                case IConvertible c:
                    return Convert.ToByte(c);
            }
        }
        return fallback;
    }
}
