using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Media;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.EdGraphs;

/* Graphs the editor saved as graphs: a UEdGraph (or one built on it, a Niagara graph) holding its
 * nodes, each node holding its pins and every pin the pins it is wired to.
 *
 * Nothing has to be worked out here. Each node sits at the NodePosX/NodePosY it was saved at and
 * each wire is one LinkedTo entry, matched to the pin it names by that pin's id. Only the title and
 * colour of a node aren't saved, since the editor asks the node's class for them, so those come
 * from what each family of node is known to show. */
internal static class EdGraphReader
{
    public static bool CanRead(ExportTable table) => Graphs(table).Any();

    /* Exports that are graphs: they list their nodes, and their nodes have pins */
    private static IEnumerable<JObject> Graphs(ExportTable table) =>
        table.Exports.Where(export => ExportTable.Property(export, "Nodes") is JArray nodes
                                      && nodes.Any(node => table.Resolve(node) is { } resolved && resolved["Pins"] is JArray));

    public static GraphDocument Read(ExportTable table)
    {
        var document = new GraphDocument();

        foreach (var graph in Graphs(table))
        {
            var name = GraphName(table, graph);
            var type = ExportTable.TypeOf(graph);
            var kind = type.Contains("Niagara") ? EGraphKind.Graph : name == "EventGraph" ? EGraphKind.EventGraph : EGraphKind.Graph;

            var data = BuildGraph(table, graph, out var bookmarks);
            var entry = new GraphEntry(name, kind, data) { Detail = Friendly(type.Replace("EdGraph", "Graph")) };

            foreach (var bookmark in bookmarks) entry.Bookmarks.Add(bookmark);

            var section = type.Contains("Niagara") ? "SCRIPTS" : "GRAPHS";
            document.Section(section).Entries.Add(entry);
        }

        document.Initial = document.AllEntries.FirstOrDefault();

        return document;
    }

    /* What a graph is called: its own name, or for a generic one ("NiagaraGraph_0") the object it
     * belongs to */
    private static string GraphName(ExportTable table, JObject graph)
    {
        var name = ExportTable.NameOfExport(graph);
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z]+Graph(_\d+)?$")) return name;

        var outer = table.Resolve(graph["Outer"]);

        for (var depth = 0; outer is not null && depth < 4; depth++)
        {
            var type = ExportTable.TypeOf(outer);
            if (!type.EndsWith("ScriptSource", StringComparison.Ordinal) && !type.EndsWith("Source", StringComparison.Ordinal))
            {
                return ExportTable.NameOfExport(outer);
            }

            outer = table.Resolve(outer["Outer"]);
        }

        return ExportTable.NameOf(graph["Outer"]) ?? name;
    }

    private static GraphData BuildGraph(ExportTable table, JObject graph, out List<GraphBookmark> bookmarks)
    {
        var data = new GraphData();
        bookmarks = [];

        var pinsById = new Dictionary<(int Node, string Pin), GraphPin>();
        var pending = new List<(GraphPin Pin, JArray Links)>();

        foreach (var reference in (JArray) ExportTable.Property(graph, "Nodes")!)
        {
            var index = table.IndexOf(reference);
            if (index < 0) continue;

            var export = table.Exports[index];
            var type = ExportTable.TypeOf(export);
            var properties = ExportTable.Properties(export) ?? new JObject();

            if (type.Contains("Comment"))
            {
                data.Comments.Add(new GraphComment
                {
                    Text = Text(properties["NodeComment"]) ?? string.Empty,
                    Bounds = new Rect(Number(properties["NodePosX"]), Number(properties["NodePosY"]),
                        Math.Max(Number(properties["NodeWidth"], 400), 32), Math.Max(Number(properties["NodeHeight"], 100), 32)),
                    Color = LinearColor(properties["CommentColor"], Colors.White),
                    FontSize = Number(properties["FontSize"], 18)
                });

                continue;
            }

            var node = new GraphNode
            {
                X = Number(properties["NodePosX"]),
                Y = Number(properties["NodePosY"]),
                Kind = Friendly(type),
                ExportIndex = index,
                Comment = Text(properties["NodeComment"]),
                ShowCommentBubble = Bool(properties["bCommentBubbleVisible"])
            };

            NodeTitles.Describe(node, type, properties, table);

            if (export["Pins"] is JArray pins)
            {
                foreach (var pinToken in pins.OfType<JObject>())
                {
                    var direction = (string?) pinToken["Direction"];
                    var isOutput = direction == "EGPD_Output";

                    var pinType = pinToken["PinType"] as JObject;
                    var category = (string?) pinType?["PinCategory"];
                    var subCategory = (string?) pinType?["PinSubCategory"];
                    var subObject = ExportTable.NameOf(pinType?["PinSubCategoryObject"]);
                    var container = (string?) pinType?["ContainerType"];

                    var label = Text(pinToken["PinFriendlyName"]) ?? (string?) pinToken["PinName"] ?? string.Empty;
                    label = PinLabel(label, category, node.Style);

                    var pin = isOutput ? node.AddOutput(label) : node.AddInput(label);

                    pin.Color = PinColors.For(category, subCategory, subObject);
                    pin.Shape = category == "exec" ? EPinShape.Exec : container switch
                    {
                        "Array" => EPinShape.Array,
                        "Set" => EPinShape.Set,
                        "Map" => EPinShape.Map,
                        _ => category is "delegate" or "mcdelegate" ? EPinShape.Delegate : EPinShape.Circle
                    };
                    pin.TypeName = subObject ?? category;

                    var bits = (uint) Number(pinToken["BitField"]);
                    pin.IsHidden = (bits & 1) != 0 || (bits & 16) != 0 && !Bool(properties["AdvancedPinDisplay"]);

                    var value = (string?) pinToken["DefaultValue"];
                    if (string.IsNullOrEmpty(value)) value = Text(pinToken["DefaultTextValue"]);
                    if (string.IsNullOrEmpty(value) && pinToken["DefaultObject"] is JObject defaultObject) value = ExportTable.NameOf(defaultObject);
                    if (!isOutput && !string.IsNullOrEmpty(value) && category is not "exec") pin.DefaultValue = Shorten(value!);

                    if ((string?) pinToken["PinId"] is { } id) pinsById[(index, id)] = pin;
                    if (isOutput && pinToken["LinkedTo"] is JArray links && links.Count > 0) pending.Add((pin, links));
                }
            }

            /* A knot shows no pins of its own; wires meet at its middle */
            if (node.Style == ENodeStyle.Knot)
            {
                foreach (var pin in node.Pins) pin.IsHidden = false;
            }

            data.Add(node);

            if (NodeTitles.Bookmark(type, properties, node) is { } name) bookmarks.Add(new GraphBookmark(name, node));
        }

        foreach (var (pin, links) in pending)
        {
            foreach (var link in links.OfType<JObject>())
            {
                var owner = table.IndexOf(link["OwningNode"]);

                if ((string?) link["PinId"] is { } id && pinsById.TryGetValue((owner, id), out var other))
                {
                    data.Link(pin, other);
                }
            }
        }

        return data;
    }

    private static string PinLabel(string label, string? category, ENodeStyle style)
    {
        /* Exec pins called "execute" and "then" go unlabelled, the way the editor shows them */
        if (category == "exec" && label is "execute" or "then" or "Exec" or "Then") return string.Empty;
        if (style == ENodeStyle.Knot) return string.Empty;

        return label == "self" ? "Target" : Friendly(label);
    }

    private static string Shorten(string value) => value.Length > 28 ? value[..27] + "…" : value;
}

/* The colours a pin's type gives it, in the graph editors that save their graphs */
internal static class PinColors
{
    public static Color For(string? category, string? subCategory, string? subObject)
    {
        switch (category)
        {
            /* Niagara types its pins by a type object rather than a category */
            case "Type" or "Enum" or "Class" or "StaticType" or "StaticEnum" or "Misc":
                return subObject switch
                {
                    "NiagaraFloat" or "NiagaraHalf" => UnrealColors.Float,
                    "NiagaraInt32" => UnrealColors.Int,
                    "NiagaraBool" => UnrealColors.Boolean,
                    "Vector" or "Vector3f" or "NiagaraPosition" or "Vector2D" or "Vector2f" or "Vector4" or "Vector4f" => UnrealColors.Vector,
                    "LinearColor" => UnrealColors.Linear(0.0, 0.1, 0.6),
                    "Quat" or "Quat4f" => UnrealColors.Rotator,
                    "Matrix" or "Matrix44f" => UnrealColors.Transform,
                    "NiagaraParameterMap" => UnrealColors.Linear(0.1, 0.4, 1.0),
                    "NiagaraID" => UnrealColors.Int64,
                    _ when category == "Enum" || category == "StaticEnum" => UnrealColors.Byte,
                    _ when category == "Class" => UnrealColors.Object,
                    _ => UnrealColors.Struct
                };

            default:
                return UnrealColors.ForPinCategory(category, subCategory, subObject);
        }
    }
}
