using CUE4Parse.UE4.Assets.Exports.StaticMesh;

using Newtonsoft.Json;

namespace Mirror.Cloud.Objects;

/* A static mesh LOD as a raw export answers with it: its sections and its deviation, without the
 * vertex, normal, UV and colour buffers.
 *
 * Those buffers are the mesh itself written out a number at a time, easily most of a mesh's answer,
 * and the editor never reads them there: it asks /export/staticmesh for the geometry and takes only
 * the sections and settings out of the raw export. Written the way CUE4Parse's own converter
 * writes the rest, so the fields that are left keep their names. */
public sealed class LeanStaticMeshLodConverter : JsonConverter<FStaticMeshLODResources>
{
    public override void WriteJson(JsonWriter writer, FStaticMeshLODResources? value, JsonSerializer serializer)
    {
        if (value is null)
        {
            writer.WriteNull();
            return;
        }

        writer.WriteStartObject();

        writer.WritePropertyName("Sections");
        serializer.Serialize(writer, value.Sections);

        writer.WritePropertyName("MaxDeviation");
        writer.WriteValue(value.MaxDeviation);

        /* How big the left out buffers were, for anyone reading the answer by hand */
        writer.WritePropertyName("NumVertices");
        writer.WriteValue(value.PositionVertexBuffer?.NumVertices ?? 0);

        if (value.CardRepresentationData != null)
        {
            writer.WritePropertyName("CardRepresentationData");
            serializer.Serialize(writer, value.CardRepresentationData);
        }

        writer.WriteEndObject();
    }

    public override FStaticMeshLODResources ReadJson(JsonReader reader, Type objectType, FStaticMeshLODResources? existingValue,
        bool hasExistingValue, JsonSerializer serializer) => throw new NotSupportedException();
}
