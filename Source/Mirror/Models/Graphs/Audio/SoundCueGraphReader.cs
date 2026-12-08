using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Media;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Audio;

/* A sound cue's graph, from the tree of sound nodes the cook keeps.
 *
 * The cue plays its FirstNode, and each node plays its ChildNodes, so the tree is all there. Where
 * the editor had put each node lives on the editor-only graph node and is gone, so the graph is laid
 * out the way the sound cue editor flows: waves on the left, the cue's Output on the right. */
internal static class SoundCueGraphReader
{
    public static bool CanRead(ExportTable table) => table.FirstOfType("SoundCue") is not null;

    public static GraphDocument Read(ExportTable table)
    {
        var cue = table.Main is { } main && ExportTable.TypeOf(main) == "SoundCue" ? main : table.FirstOfType("SoundCue")!;

        var graph = new GraphData { Layout = ELayoutFlow.LeftToRight };
        var nodes = new Dictionary<int, GraphNode>();

        var output = graph.Add(new GraphNode
        {
            Title = "Output",
            TitleColor = UnrealColors.ResultTitle,
            Kind = "Sound Cue Output",
            ExportIndex = table.IndexOf(cue)
        });

        var outputPin = output.AddInput(string.Empty, SoundPin);

        GraphNode? Visit(JToken? reference, int depth)
        {
            var index = table.IndexOf(reference);
            if (index < 0 || depth > 64) return null;

            if (nodes.TryGetValue(index, out var known)) return known;

            var export = table.Exports[index];
            var type = ExportTable.TypeOf(export);
            var properties = ExportTable.Properties(export) ?? new JObject();

            var node = new GraphNode
            {
                Title = Title(type, properties),
                Kind = Friendly(type),
                ExportIndex = index,
                TitleColor = type == "SoundNodeWavePlayer" ? UnrealColors.Linear(0.0, 0.3, 0.5) : null
            };

            nodes[index] = node;
            graph.Add(node);

            var result = node.AddOutput(string.Empty, SoundPin);

            var children = properties["ChildNodes"] as JArray ?? [];
            var labels = InputLabels(type, properties, children.Count);

            for (var at = 0; at < Math.Max(children.Count, MinimumInputs(type)); at++)
            {
                var pin = node.AddInput(labels.ElementAtOrDefault(at) ?? string.Empty, SoundPin);

                if (at < children.Count && Visit(children[at], depth + 1) is { } child)
                {
                    graph.Link(child.Outputs[0], pin);
                }
            }

            _ = result;

            return node;
        }

        if (Visit(ExportTable.Property(cue, "FirstNode"), 0) is { } first) graph.Link(first.Outputs[0], outputPin);

        /* Nodes the cue holds that nothing plays, which the editor still shows */
        foreach (var export in table.Exports.Where(export => ExportTable.TypeOf(export).StartsWith("SoundNode", StringComparison.Ordinal)))
        {
            Visit(new JObject { ["ObjectPath"] = $"{table.PackageName}.{table.IndexOf(export)}" }, 0);
        }

        var document = new GraphDocument
        {
            Notice = "Laid out by Mirror: the cook keeps the nodes and connections, not where they sat."
        };

        var entry = new GraphEntry(table.AssetName, EGraphKind.Sound, graph) { Detail = "Sound Cue" };
        document.Section("SOUND CUE").Entries.Add(entry);
        document.Initial = entry;

        return document;
    }

    private static readonly Color SoundPin = Colors.White;

    private static string Title(string type, JObject properties)
    {
        switch (type)
        {
            case "SoundNodeWavePlayer":
            {
                var path = (string?) properties["SoundWaveAssetPtr"]?["AssetPathName"] ?? ExportTable.NameOf(properties["SoundWave"]);
                var name = path is null ? null : path[(Math.Max(path.LastIndexOf('.'), path.LastIndexOf('/')) + 1)..];

                return name is null ? "Wave Player" : $"Wave Player : {name}";
            }

            case "SoundNodeDialoguePlayer": return "Dialogue Player";
            case "SoundNodeSoundClass": return "Sound Class";
            case "SoundNodeDistanceCrossFade": return "Crossfade by Distance";
            case "SoundNodeParamCrossFade": return "Crossfade by Param";
            case "SoundNodeQualityLevel": return "Quality Level";
            case "SoundNodeModulatorContinuous": return "Continuous Modulator";
            case "SoundNodeGroupControl": return "Group Control";
        }

        return Friendly(type.StartsWith("SoundNode", StringComparison.Ordinal) ? type[9..] : type);
    }

    private static int MinimumInputs(string type) => type switch
    {
        "SoundNodeWavePlayer" or "SoundNodeDialoguePlayer" => 0,
        "SoundNodeBranch" => 3,
        _ => 1
    };

    private static List<string> InputLabels(string type, JObject properties, int count) => type switch
    {
        "SoundNodeBranch" => ["True", "False", "Parameter Unset"],
        "SoundNodeSwitch" => [.. new[] { "Parameter Unset" }.Concat(Enumerable.Range(0, Math.Max(count - 1, 0)).Select(at => at.ToString()))],
        "SoundNodeQualityLevel" => ["Low", "Medium", "High", "Epic", "Cinematic"],
        "SoundNodeDistanceCrossFade" or "SoundNodeParamCrossFade" or "SoundNodeConcatenator" =>
            [.. Enumerable.Range(0, count).Select(at => $"Input {at}")],
        _ => []
    };
}
