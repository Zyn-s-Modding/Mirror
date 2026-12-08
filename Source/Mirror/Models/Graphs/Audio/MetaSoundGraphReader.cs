using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia.Media;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Audio;

/* A MetaSound's graph, from its frontend document.
 *
 * The document is the MetaSound: every node with its inputs and outputs, every edge between them,
 * the classes the nodes are made from, and the literals set on unconnected inputs. What it doesn't
 * keep once cooked is the editor's style for each node, where it sat, so the graph is laid out left
 * to right the way the MetaSound editor reads. Each page of a paged graph is a graph of its own. */
internal static class MetaSoundGraphReader
{
    private static readonly string[] Types = ["MetaSoundSource", "MetaSoundPatch", "MetaSound"];

    public static bool CanRead(ExportTable table) =>
        table.Exports.Any(export => Types.Contains(ExportTable.TypeOf(export)) && ExportTable.Property(export, "RootMetasoundDocument") is JObject);

    public static GraphDocument Read(ExportTable table)
    {
        var asset = table.Exports.First(export => Types.Contains(ExportTable.TypeOf(export)) && ExportTable.Property(export, "RootMetasoundDocument") is JObject);
        var documentJson = (JObject) ExportTable.Property(asset, "RootMetasoundDocument")!;
        var isPatch = ExportTable.TypeOf(asset) == "MetaSoundPatch";

        var classes = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);

        foreach (var dependency in (documentJson["Dependencies"] as JArray ?? []).OfType<JObject>())
        {
            if ((string?) dependency["ID"] is { } id) classes[id] = dependency;
        }

        var rootGraph = documentJson["RootGraph"] as JObject;
        var pages = rootGraph?["PagedGraphs"] as JArray ?? (rootGraph?["Graph"] is JObject single ? new JArray(single) : []);

        var document = new GraphDocument
        {
            Notice = "Laid out by Mirror: the cook keeps the nodes and connections, not where they sat."
        };

        var section = document.Section(isPatch ? "METASOUND PATCH" : "METASOUND");

        for (var at = 0; at < pages.Count; at++)
        {
            if (pages[at] is not JObject page) continue;

            var name = pages.Count == 1 ? table.AssetName : at == 0 ? "Default" : $"Page {at}";
            var captured = page;

            section.Entries.Add(new GraphEntry(name, EGraphKind.Sound, () => BuildPage(captured, classes))
            {
                Detail = isPatch ? "Patch" : "Source"
            });
        }

        document.Initial = document.AllEntries.FirstOrDefault();

        return document;
    }

    private static GraphData BuildPage(JObject page, Dictionary<string, JObject> classes)
    {
        var graph = new GraphData { Layout = ELayoutFlow.LeftToRight };
        var pins = new Dictionary<(string Node, string Vertex), GraphPin>(new PinKeyComparer());

        foreach (var nodeJson in (page["Nodes"] as JArray ?? []).OfType<JObject>())
        {
            var id = (string?) nodeJson["ID"] ?? Guid.NewGuid().ToString();
            var classJson = (string?) nodeJson["ClassID"] is { } classId ? classes.GetValueOrDefault(classId) : null;
            var metadata = classJson?["Metadata"] as JObject;
            var className = metadata?["ClassName"] as JObject;
            var classType = EnumValue(metadata?["Type"]) ?? "External";

            var node = new GraphNode
            {
                Kind = $"MetaSound {Friendly(classType)}"
            };

            var nodeName = (string?) nodeJson["Name"] ?? "Node";

            switch (classType)
            {
                case "Input":
                    node.Title = VertexDisplayName(nodeName);
                    node.Subtitles.Add("Input");
                    node.TitleColor = UnrealColors.Linear(0.0, 0.25, 0.08);
                    break;

                case "Output":
                    node.Title = VertexDisplayName(nodeName);
                    node.Subtitles.Add("Output");
                    node.TitleColor = UnrealColors.ResultTitle;
                    break;

                case "Variable" or "VariableAccessor" or "VariableDeferredAccessor" or "VariableMutator":
                    node.Title = Friendly(nodeName);
                    node.Subtitles.Add(Friendly(classType));
                    node.TitleColor = UnrealColors.Linear(0.3, 0.1, 0.6);
                    break;

                case "Literal":
                    node.Title = Friendly(nodeName);
                    node.Style = ENodeStyle.Variable;
                    break;

                default:
                {
                    var title = (string?) className?["Name"] ?? nodeName;
                    var variant = (string?) className?["Variant"];

                    node.Title = string.IsNullOrEmpty(variant) || variant == "None" ? title : $"{title} ({variant})";

                    var ns = (string?) className?["Namespace"];
                    if (!string.IsNullOrEmpty(ns) && ns != "None" && ns != "UE") node.Subtitles.Add(ns);
                    break;
                }
            }

            var literals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var literal in (nodeJson["InputLiterals"] as JArray ?? []).OfType<JObject>())
            {
                if ((string?) literal["VertexID"] is { } vertex && Literal(literal["Value"]) is { } value) literals[vertex] = value;
            }

            var interfaceJson = nodeJson["Interface"] as JObject;

            /* An input or output node's own vertex is named after the node; on the node it reads as the value */
            var isTerminal = classType is "Input" or "Output";

            foreach (var vertex in (interfaceJson?["Inputs"] as JArray ?? []).OfType<JObject>())
            {
                var pin = node.AddInput(isTerminal ? string.Empty : VertexDisplayName((string?) vertex["Name"] ?? string.Empty));
                Style(pin, (string?) vertex["TypeName"]);

                if ((string?) vertex["VertexID"] is { } vertexId)
                {
                    pins[(id, vertexId)] = pin;
                    if (literals.TryGetValue(vertexId, out var value)) pin.DefaultValue = value;
                }
            }

            foreach (var vertex in (interfaceJson?["Outputs"] as JArray ?? []).OfType<JObject>())
            {
                var pin = node.AddOutput(isTerminal ? string.Empty : VertexDisplayName((string?) vertex["Name"] ?? string.Empty));
                Style(pin, (string?) vertex["TypeName"]);

                if ((string?) vertex["VertexID"] is { } vertexId) pins[(id, vertexId)] = pin;
            }

            /* An input node only feeds the graph and an output node only takes from it */
            if (classType == "Input") foreach (var pin in node.Inputs) pin.IsHidden = true;
            if (classType == "Output") foreach (var pin in node.Outputs) pin.IsHidden = true;

            graph.Add(node);
        }

        foreach (var edge in (page["Edges"] as JArray ?? []).OfType<JObject>())
        {
            var from = ((string?) edge["FromNodeID"] ?? string.Empty, (string?) edge["FromVertexID"] ?? string.Empty);
            var to = ((string?) edge["ToNodeID"] ?? string.Empty, (string?) edge["ToVertexID"] ?? string.Empty);

            if (pins.TryGetValue(from, out var output) && pins.TryGetValue(to, out var input)) graph.Link(output, input);
        }

        return graph;
    }

    private sealed class PinKeyComparer : IEqualityComparer<(string Node, string Vertex)>
    {
        public bool Equals((string Node, string Vertex) a, (string Node, string Vertex) b) =>
            string.Equals(a.Node, b.Node, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Vertex, b.Vertex, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Node, string Vertex) key) =>
            HashCode.Combine(key.Node.ToUpperInvariant(), key.Vertex.ToUpperInvariant());
    }

    /* The MetaSound editor's pin colours, by data type */
    private static void Style(GraphPin pin, string? typeName)
    {
        var type = typeName ?? string.Empty;
        var isArray = type.EndsWith(":Array", StringComparison.Ordinal);
        var element = isArray ? type[..^6] : type;

        pin.TypeName = type;
        pin.Shape = isArray ? EPinShape.Array : element == "Trigger" ? EPinShape.Exec : EPinShape.Circle;
        pin.Color = element switch
        {
            "Trigger" => Colors.White,
            "Audio" => UnrealColors.Linear(0.06, 0.37, 1.0),
            "Float" => UnrealColors.Float,
            "Int32" => UnrealColors.Int,
            "Bool" => UnrealColors.Boolean,
            "Time" => UnrealColors.Linear(0.0, 0.6, 0.5),
            "String" => UnrealColors.String,
            "WaveAsset" or "UObject" or "MetasoundWaveAsset" => UnrealColors.Object,
            "Enum" => UnrealColors.Byte,
            _ when element.StartsWith("Enum:", StringComparison.Ordinal) => UnrealColors.Byte,
            _ => UnrealColors.Struct
        };
    }

    /* "UE.Source.OnPlay" is "On Play"; a stereo output's two channels are its left and right */
    private static string VertexDisplayName(string name)
    {
        if (name.StartsWith("UE.OutputFormat.", StringComparison.Ordinal))
        {
            var channel = name[(name.LastIndexOf(':') + 1)..];
            var format = name.Split('.').ElementAtOrDefault(2) ?? string.Empty;

            return (format, channel) switch
            {
                ("Mono", _) => "Out Mono",
                ("Stereo", "0") => "Out Left",
                ("Stereo", "1") => "Out Right",
                ("Quad", "0") => "Out Front Left",
                ("Quad", "1") => "Out Front Right",
                ("Quad", "2") => "Out Side Left",
                ("Quad", "3") => "Out Side Right",
                _ => $"Out {channel}"
            };
        }

        var dot = name.LastIndexOf('.');
        var last = dot >= 0 ? name[(dot + 1)..] : name;

        return name.Contains(' ') ? name : Friendly(last);
    }

    /* A literal the way the editor shows it on the pin */
    private static string? Literal(JToken? value)
    {
        if (value is not JObject literal) return null;

        var type = EnumValue(literal["Type"]) ?? string.Empty;

        JToken? First(string key) => literal[key] is JArray { Count: > 0 } values ? values[0] : null;

        return type switch
        {
            "Boolean" => First("AsBoolean") is { } boolean ? (boolean.Value<bool>() ? "true" : "false") : null,
            "Integer" => First("AsInteger")?.ToString(),
            "Float" => First("AsFloat") is { } number ? number.Value<double>().ToString("0.###", CultureInfo.InvariantCulture) : null,
            "String" => (string?) First("AsString"),
            "UObject" => ExportTable.NameOf(First("AsUObject")),
            "BooleanArray" or "IntegerArray" or "FloatArray" or "StringArray" or "UObjectArray" => "[…]",
            _ => null
        };
    }
}
