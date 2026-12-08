using System.Reflection;
using System.Runtime.CompilerServices;

using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Versions;

namespace Mirror.Cloud.Objects;

public class ULegacySoundWave : USoundWave
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    protected override void SerializeCookedPlatformData(FAssetArchive Ar)
    {
        if (Ar.Game >= EGame.GAME_UE4_17)
        {
            base.SerializeCookedPlatformData(Ar);
            return;
        }

        var numChunks = Ar.Read<int>();
        var audioFormat = Ar.ReadFName();
        var chunks = new FStreamedAudioChunk[numChunks];

        for (var i = 0; i < numChunks; i++)
        {
            Ar.Read<int>();
            var bulkData = new FByteBulkData(Ar);
            var dataSize = Ar.Read<int>();

            var chunk = (FStreamedAudioChunk) RuntimeHelpers.GetUninitializedObject(typeof(FStreamedAudioChunk));
            Set(chunk, nameof(FStreamedAudioChunk.BulkData), bulkData);
            Set(chunk, nameof(FStreamedAudioChunk.DataSize), dataSize);
            Set(chunk, nameof(FStreamedAudioChunk.AudioDataSize), dataSize);
            chunks[i] = chunk;
        }

        var platformData = (FStreamedAudioPlatformData) RuntimeHelpers.GetUninitializedObject(typeof(FStreamedAudioPlatformData));
        Set(platformData, nameof(FStreamedAudioPlatformData.NumChunks), numChunks);
        Set(platformData, nameof(FStreamedAudioPlatformData.AudioFormat), audioFormat);
        Set(platformData, nameof(FStreamedAudioPlatformData.Chunks), chunks);

        typeof(USoundWave).GetProperty(nameof(RunningPlatformData), Instance)!.SetValue(this, platformData);
    }

    private static void Set(object target, string field, object value)
    {
        target.GetType().GetField(field, Instance)!.SetValue(target, value);
    }
}
