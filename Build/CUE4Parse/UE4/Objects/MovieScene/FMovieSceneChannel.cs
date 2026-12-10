// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.Engine.Curves;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace CUE4Parse.UE4.Objects.MovieScene;

public readonly struct FMovieSceneChannel<T> : IUStruct
{
    [JsonConverter(typeof(StringEnumConverter))]
    public readonly ERichCurveExtrapolation PreInfinityExtrap;
    [JsonConverter(typeof(StringEnumConverter))]
    public readonly ERichCurveExtrapolation PostInfinityExtrap;
    public readonly FFrameNumber[] Times;
    public readonly FMovieSceneValue<T>[] Values;
    public readonly T? DefaultValue;
    public readonly bool bHasDefaultValue; // 4 bytes
    public readonly FFrameRate TickResolution;
    public readonly bool bShowCurve;
    public readonly FStructFallback? StructFallback;

    public FMovieSceneChannel(FAssetArchive Ar)
    {
        if (FSequencerObjectVersion.Get(Ar) < FSequencerObjectVersion.Type.SerializeFloatChannelCompletely &&
                FFortniteMainBranchObjectVersion.Get(Ar) < FFortniteMainBranchObjectVersion.Type.SerializeFloatChannelShowCurve)
        {
            PreInfinityExtrap = ERichCurveExtrapolation.RCCE_None;
            PostInfinityExtrap = ERichCurveExtrapolation.RCCE_None;
            Times = [];
            Values = [];
            DefaultValue = default;
            bHasDefaultValue = false;
            TickResolution = default;
            bShowCurve = false;
            StructFallback = new FStructFallback(Ar, "MovieSceneChannel");

            /* A channel written field by field, as 4.20 writes every one, says the same things under the
             * same names. Brought out to where a channel keeps them, so it reads like any other: left in
             * the fallback, anything reading the channel finds it has no keys. */
            Times = StructFallback.TryGetValue(out FFrameNumber[] times, "Times") ? times : [];
            Values = StructFallback.TryGetValue(out FMovieSceneValue<T>[] values, "Values") ? values : [];
            PreInfinityExtrap = (ERichCurveExtrapolation) FMovieSceneValue<T>.EnumByte(StructFallback, "PreInfinityExtrap", typeof(ERichCurveExtrapolation), (byte) ERichCurveExtrapolation.RCCE_Constant);
            PostInfinityExtrap = (ERichCurveExtrapolation) FMovieSceneValue<T>.EnumByte(StructFallback, "PostInfinityExtrap", typeof(ERichCurveExtrapolation), (byte) ERichCurveExtrapolation.RCCE_Constant);
            DefaultValue = StructFallback.GetOrDefault<T>("DefaultValue");
            bHasDefaultValue = StructFallback.GetOrDefault<bool>("bHasDefaultValue");

            /* Left unwritten where it was the channel's own default, which is 60000 ticks a second,
             * and a channel at no resolution at all is not one a 4.x engine can work in */
            TickResolution = StructFallback.TryGetValue(out FFrameRate rate, "TickResolution") && rate.Denominator != 0 ? rate : new FFrameRate(60000, 1);
            StructFallback = null;
            return;
        }

        if (Ar.Game is GAME_DeltaForce or GAME_DeltaForceMobile)
        {
            StructFallback = new FStructFallback(Ar, "MovieSceneChannel");
            return;
        }

        PreInfinityExtrap = Ar.Read<ERichCurveExtrapolation>();
        PostInfinityExtrap = Ar.Read<ERichCurveExtrapolation>();

        var SerializedElementSize = Ar.Read<int>();
        Times = Ar.ReadArray<FFrameNumber>();

        SerializedElementSize = Ar.Read<int>();
        Values = Ar.ReadArray(() => new FMovieSceneValue<T>(Ar, Ar.Read<T>()));
        if (Ar.Game == GAME_SplitFiction) Ar.SkipBulkArrayData(); // Duplicated Values array
        DefaultValue = Ar.Read<T>();
        bHasDefaultValue = Ar.ReadBoolean();
        TickResolution = Ar.Read<FFrameRate>();
        bShowCurve = FFortniteMainBranchObjectVersion.Get(Ar) >= FFortniteMainBranchObjectVersion.Type.SerializeFloatChannelShowCurve && Ar.ReadBoolean(); // bShowCurve should still only be assigned while in editor
        if (Ar.Game == GAME_SplitFiction) Ar.Position += 4;
    }
}
