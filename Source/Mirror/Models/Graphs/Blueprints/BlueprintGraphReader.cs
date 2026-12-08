using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Newtonsoft.Json.Linq;

using Mirror.Models.Graphs.EdGraphs;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Blueprints;

/* A blueprint's graphs rebuilt from its compiled bytecode, the way Reflection rebuilds them.
 *
 * Everything an event graph holds compiles into one function, the ubergraph, and each event is a
 * small function that copies its parameters into the ubergraph's frame and calls it at that
 * event's entry point. So the events are found from those calls, and the event graph is the
 * ubergraph read from every entry point at once. Every other function is a graph of its own. */
internal static class BlueprintGraphReader
{
    public const string Notice =
        "Rebuilt from compiled bytecode the way Reflection does. Laid out by Mirror; macros appear expanded.";

    public static bool CanRead(ExportTable table) =>
        GeneratedClass(table) is not null && table.Exports.Any(export => ExportTable.TypeOf(export) == "Function" && export["ScriptBytecode"] is JArray { Count: > 0 });

    private static JObject? GeneratedClass(ExportTable table) =>
        table.Exports.FirstOrDefault(export => ExportTable.TypeOf(export).EndsWith("GeneratedClass", StringComparison.Ordinal));

    public static GraphDocument Read(ExportTable table) => Read(table, new GraphDocument { Notice = Notice });

    public static GraphDocument Read(ExportTable table, GraphDocument document)
    {
        var functions = new BlueprintFunctions(table);
        var ubergraph = functions.All.FirstOrDefault(function => ExportTable.NameOfExport(function).StartsWith("ExecuteUbergraph_", StringComparison.Ordinal));
        var ubergraphName = ubergraph is null ? null : ExportTable.NameOfExport(ubergraph);

        /* Events: the functions whose bytecode is a call into the ubergraph at an entry point */
        var events = new List<(JObject Function, int Entry)>();

        foreach (var function in functions.All)
        {
            if (ReferenceEquals(function, ubergraph) || ubergraphName is null) continue;

            /* The anim graph's exposed-input plumbing enters the ubergraph too, but isn't an event */
            if (ExportTable.NameOfExport(function).StartsWith("EvaluateGraphExposedInputs_", StringComparison.Ordinal)) continue;

            if (EntryPoint(function, ubergraphName) is { } entry) events.Add((function, entry));
        }

        if (ubergraph is not null && events.Count > 0)
        {
            var graph = new GraphData { Layout = ELayoutFlow.LeftToRight };
            var builder = new BytecodeGraphBuilder(table, functions, graph);
            var entries = new List<(GraphPin, int)>();
            var bookmarks = new List<GraphBookmark>();

            foreach (var (function, entry) in events.OrderBy(pair => pair.Entry))
            {
                var node = EventNode(table, function, builder);
                graph.Add(node);

                entries.Add((node.Outputs[0], entry));
                bookmarks.Add(new GraphBookmark(node.Title, node));
            }

            builder.BuildUbergraph(ubergraph, entries);

            var eventGraph = new GraphEntry("EventGraph", EGraphKind.EventGraph, graph) { Detail = $"{events.Count} event{(events.Count == 1 ? "" : "s")}" };
            foreach (var bookmark in bookmarks) eventGraph.Bookmarks.Add(bookmark);

            document.Section("GRAPHS").Entries.Add(eventGraph);
            document.Initial ??= eventGraph;
        }

        var stubs = events.Select(pair => pair.Function).ToHashSet();
        var section = document.Section("FUNCTIONS");

        foreach (var function in functions.All.OrderBy(function => ExportTable.NameOfExport(function) == "UserConstructionScript" ? 0 : 1)
                     .ThenBy(ExportTable.NameOfExport, StringComparer.OrdinalIgnoreCase))
        {
            var name = ExportTable.NameOfExport(function);
            var flags = (string?) function["FunctionFlags"] ?? string.Empty;

            if (ReferenceEquals(function, ubergraph) || stubs.Contains(function)) continue;
            if (function["ScriptBytecode"] is not JArray { Count: > 0 }) continue;
            if (flags.Contains("Delegate") || name.EndsWith("__DelegateSignature", StringComparison.Ordinal)) continue;

            /* The anim graph's own plumbing, which the editor never shows as functions */
            if (name == "AnimGraph" || name.StartsWith("EvaluateGraphExposedInputs_", StringComparison.Ordinal)) continue;

            var isConstruction = name == "UserConstructionScript";
            var display = isConstruction ? "ConstructionScript" : name;
            var captured = function;

            section.Entries.Add(new GraphEntry(display, EGraphKind.Function, () =>
            {
                var graph = new GraphData { Layout = ELayoutFlow.LeftToRight };
                new BytecodeGraphBuilder(table, functions, graph).BuildFunction(captured, Friendly(name), isConstruction);

                return graph;
            })
            {
                Detail = flags.Contains("BlueprintPure") ? "Pure" : null
            });
        }

        /* Delegates declared on the class: the event dispatchers */
        var dispatchers = functions.All
            .Where(function => ExportTable.NameOfExport(function).EndsWith("__DelegateSignature", StringComparison.Ordinal) && !ExportTable.NameOfExport(function).StartsWith("BndEvt", StringComparison.Ordinal))
            .ToList();

        if (dispatchers.Count > 0)
        {
            var dispatcherSection = document.Section("EVENT DISPATCHERS");

            foreach (var dispatcher in dispatchers)
            {
                var name = ExportTable.NameOfExport(dispatcher)[..^"__DelegateSignature".Length];
                var captured = dispatcher;

                dispatcherSection.Entries.Add(new GraphEntry(name, EGraphKind.Delegate, () => DispatcherGraph(table, captured, name)));
            }
        }

        document.Initial ??= document.AllEntries.FirstOrDefault();

        return document;
    }

    /* The entry point an event stub calls the ubergraph at */
    private static int? EntryPoint(JObject function, string ubergraphName)
    {
        foreach (var statement in (function["ScriptBytecode"] as JArray ?? []).OfType<JObject>())
        {
            var call = Bytecode.IsContext(Bytecode.Token(statement)) ? statement["ContextExpression"] as JObject : statement;
            if (call is null || !Bytecode.IsCall(Bytecode.Token(call))) continue;

            var (name, _) = Bytecode.Function(call);
            if (name != ubergraphName) continue;

            var argument = (call["Parameters"] as JArray)?.OfType<JObject>().FirstOrDefault();
            if (argument is not null && Bytecode.Token(argument) is "EX_IntConst" or "EX_SkipOffsetConst") return Integer(argument["Value"]);
        }

        return null;
    }

    /* An event's node, with its parameters as outputs, which the ubergraph reads from the variables
     * the stub copied them into */
    private static GraphNode EventNode(ExportTable table, JObject function, BytecodeGraphBuilder builder)
    {
        var name = ExportTable.NameOfExport(function);
        var node = new GraphNode
        {
            TitleColor = UnrealColors.EventTitle,
            Glyph = "◆",
            Kind = "Event",
            ExportIndex = table.IndexOf(function)
        };

        var flags = (string?) function["FunctionFlags"] ?? string.Empty;

        /* An event the parent class declares carries FUNC_Event; a custom event is only callable */
        var isOverride = function["SuperStruct"] is JObject || flags.Contains("FUNC_Event");
        var bound = Regex.Match(name, @"^BndEvt__(.+?)_K2Node_(?:Component|Actor)BoundEvent_\d+_(.+?)__DelegateSignature$");
        var input = Regex.Match(name, @"^InpActEvt_(.+?)_K2Node_InputAction(?:Event)?_\d+$");

        if (bound.Success)
        {
            var signature = bound.Groups[2].Value.Replace("Signature", "");
            node.Title = $"On {Friendly(signature)} ({bound.Groups[1].Value})";
        }
        else if (input.Success)
        {
            node.Title = $"InputAction {input.Groups[1].Value}";
        }
        else if (isOverride)
        {
            node.Title = "Event " + BlueprintNames.Event(name);
        }
        else
        {
            node.Title = name;
            node.Subtitles.Add("Custom Event");
        }

        if (flags.Contains("NetMulticast")) node.Subtitles.Add("Executes On All");
        else if (flags.Contains("NetServer")) node.Subtitles.Add("Executes On Server");
        else if (flags.Contains("NetClient")) node.Subtitles.Add("Executes On Owning Client");

        node.AddOutput(string.Empty, UnrealColors.Exec, EPinShape.Exec);

        var pins = new Dictionary<string, GraphPin>(StringComparer.OrdinalIgnoreCase);

        foreach (var parameter in BlueprintFunctions.Signature(function).Where(parameter => !parameter.IsOutput))
        {
            var pin = node.AddOutput(Friendly(parameter.Name));
            var (color, shape, type) = Bytecode.PinStyle(parameter.Property);

            pin.Color = color;
            pin.Shape = shape;
            pin.TypeName = type;

            pins[parameter.Name] = pin;
        }

        /* "K2Node_Event_OtherActor = OtherActor": the ubergraph reads the left side */
        foreach (var statement in (function["ScriptBytecode"] as JArray ?? []).OfType<JObject>())
        {
            if (Bytecode.Token(statement) != "EX_LetValueOnPersistentFrame") continue;

            var destination = Bytecode.VariableName(statement["DestinationProperty"]);
            var source = Bytecode.VariableName(statement["AssignmentExpression"]?["Variable"]);

            if (destination is not null && source is not null && pins.TryGetValue(source, out var pin)) builder.Provide(destination, pin);
        }

        return node;
    }

    /* A dispatcher has no graph; what it carries is its signature, shown as the node that calls it */
    private static GraphData DispatcherGraph(ExportTable table, JObject signature, string name)
    {
        var graph = new GraphData { Layout = ELayoutFlow.LeftToRight };
        var node = graph.Add(new GraphNode
        {
            Title = $"Call {name}",
            TitleColor = UnrealColors.Delegate,
            Kind = "Event Dispatcher",
            ExportIndex = table.IndexOf(signature)
        });

        node.AddInput(string.Empty, UnrealColors.Exec, EPinShape.Exec);
        node.AddInput("Target", UnrealColors.Object).DefaultValue = "self";

        foreach (var parameter in BlueprintFunctions.Signature(signature).Where(parameter => !parameter.IsOutput))
        {
            var pin = node.AddInput(Friendly(parameter.Name));
            var (color, shape, type) = Bytecode.PinStyle(parameter.Property);

            pin.Color = color;
            pin.Shape = shape;
            pin.TypeName = type;
        }

        node.AddOutput(string.Empty, UnrealColors.Exec, EPinShape.Exec);

        return graph;
    }
}
