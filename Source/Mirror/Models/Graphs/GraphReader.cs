using CUE4Parse.MappingsProvider;

using Newtonsoft.Json.Linq;

using Mirror.Models.Graphs.Animation;
using Mirror.Models.Graphs.Audio;
using Mirror.Models.Graphs.Blueprints;
using Mirror.Models.Graphs.EdGraphs;
using Mirror.Models.Graphs.Materials;
using Mirror.Models.Graphs.Rig;

namespace Mirror.Models.Graphs;

/* Which reader an asset's graphs come out of, by what its exports are. Graphs the editor saved come
 * first, since nothing about them has to be worked out; the rest are rebuilt from what the cook kept. */
public static class GraphReader
{
    /* The asset's graphs, or nothing for an asset that has none */
    public static GraphDocument? Read(JArray exports, string assetName, TypeMappings? editorTypes)
    {
        var table = new ExportTable(exports, assetName);

        if (MaterialGraphReader.CanRead(table)) return MaterialGraphReader.Read(table, editorTypes);
        if (EdGraphReader.CanRead(table)) return EdGraphReader.Read(table);
        if (MetaSoundGraphReader.CanRead(table)) return MetaSoundGraphReader.Read(table);
        if (SoundCueGraphReader.CanRead(table)) return SoundCueGraphReader.Read(table);
        if (ControlRigGraphReader.CanRead(table)) return ControlRigGraphReader.Read(table, editorTypes);
        if (AnimGraphReader.CanRead(table)) return AnimGraphReader.Read(table);
        if (BlueprintGraphReader.CanRead(table)) return BlueprintGraphReader.Read(table);

        return null;
    }
}
