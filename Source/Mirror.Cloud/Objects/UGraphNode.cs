using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.EdGraph;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Exceptions;
using CUE4Parse.UE4.Versions;

using Newtonsoft.Json;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Graph node                                                                                                                       */
/*                                                                                                                                  */
/* A node in an editor graph, and the pins that carry what it is wired to. The pins are written by an archive of their own after the */
/* properties, so nothing reading properties alone finds them, and a graph read without them is a pile of nodes with no edges.       */
/*                                                                                                                                  */
/* UEdGraphNode::Serialize writes them whenever the package is new enough to have the optimized pin format, and asks nothing else.   */
/* CUE4Parse asks one thing more: that the package keep its editor-only data. A Niagara module ships as a cooked stub beside an      */
/* optional segment that carries the whole graph, and that segment is flagged as filtering editor-only data while carrying it, so    */
/* the pins were skipped over every time. Read here on the engine's condition alone.                                                 */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

namespace Mirror.Cloud.Objects;

public class UGraphNode : UObject
{
    public UEdGraphPinReference?[] Pins = [];
    private bool hasSerializedPins;

    private bool incompleteProperties;

    public override void Deserialize(FAssetArchive Ar, long validPos)
    {
        var start = Ar.Position;
        try
        {
            base.Deserialize(Ar, validPos);
        }
        catch (Exception exception) when (Ar.HasUnversionedProperties &&
            exception is (ParserException or ArgumentException or IndexOutOfRangeException or EndOfStreamException))
        {
            incompleteProperties = true;
            if (!ReadPins(Ar, start, -1, validPos)) throw;
            return;
        }

        var propertiesEnd = Ar.Position;
        if (!ReadPins(Ar, start, propertiesEnd, validPos)) Ar.Position = propertiesEnd;
    }

    private bool ReadPins(FAssetArchive archive, long start, long propertiesEnd, long end)
    {
        if (FBlueprintsObjectVersion.Get(archive) < FBlueprintsObjectVersion.Type.EdGraphPinOptimized) return false;
        hasSerializedPins = GraphPinReader.TryRead(archive, start, propertiesEnd, end, GetPathName(), out Pins);
        return hasSerializedPins;
    }

    protected override void WriteJson(JsonWriter writer, JsonSerializer serializer)
    {
        base.WriteJson(writer, serializer);

        if (incompleteProperties)
        {
            writer.WritePropertyName("EditorPropertiesIncomplete");
            writer.WriteValue(true);
        }

        if (!hasSerializedPins) return;

        writer.WritePropertyName(nameof(Pins));
        serializer.Serialize(writer, Pins);
    }
}
