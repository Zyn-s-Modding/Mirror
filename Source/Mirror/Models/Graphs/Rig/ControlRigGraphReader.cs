using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia.Media;

using CUE4Parse.MappingsProvider;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Rig;

/* A control rig's graphs rebuilt from its RigVM, the way Reflection's RigVMGraph rebuilds them.
 *
 * Every node that runs is an Execute instruction naming the unit it runs and the memory registers
 * it is passed. The compiler names each register after the node and pin it belongs to
 * ("RigVMModel___SlideChain_StartBone__Const"; inside a function "Hash…____Function_Node_Pin"), so
 * a node's pins and literal values come out of the names of its registers, a register one node owns
 * and another is passed is a wire between them, and so is a Copy from one register to another.
 *
 * Functions compile into callables: an instruction range with an argument list, invoked from the rig
 * graph by ExecuteCallable. Each is rebuilt as a graph of its own between an entry and a return node.
 * Events (Forwards Solve, Backwards Solve, Construction) start the rig graph's execution chains, and
 * branches record the instruction range each of their outputs runs. */
internal static class ControlRigGraphReader
{
    private const int CopyOp = 68;
    private const int ExecuteOp = 101;
    private const int ExecuteCallableOp = 104;

    public static bool CanRead(ExportTable table) =>
        table.Exports.Any(export => ExportTable.TypeOf(export) is "RigVM" && export["ByteCodeStorage"] is JObject);

    /* A register's name taken apart: the node it belongs to and the pin it is */
    private readonly record struct RegisterName(string Full, string Node, string Pin, bool IsConst);

    private static RegisterName Parse(string full)
    {
        var rest = full;
        var isConst = false;

        foreach (var suffix in new[] { "__Const", "__IO", "_ForwardedHandle" })
        {
            if (!rest.EndsWith(suffix, StringComparison.Ordinal)) continue;

            isConst |= suffix == "__Const";
            rest = rest[..^suffix.Length];
        }

        var split = rest.LastIndexOf('_');

        return split <= 0 ? new RegisterName(full, rest, rest, isConst) : new RegisterName(full, rest[..split], rest[(split + 1)..], isConst);
    }

    /* The part of a node key after its scope ("Hash…____" or "RigVMModel___") */
    private static string Local(string node)
    {
        var at = node.LastIndexOf("___", StringComparison.Ordinal);

        return at >= 0 ? node[(at + 3)..].TrimStart('_') : node;
    }

    private sealed class Unit
    {
        public required int Instruction { get; init; }
        public required string Name { get; init; }
        public required string NodeKey { get; init; }
        public required GraphNode Node { get; init; }
        public required bool Runs { get; init; }
        public required List<JObject> Arguments { get; init; }
        public List<string>? ArgumentNames { get; init; }
        public List<bool>? ArgumentOutputs { get; init; }
        public GraphPin? ExecIn { get; set; }
        public GraphPin? ExecOut { get; set; }
    }

    private sealed class Callable
    {
        public required int Index { get; init; }
        public required string Name { get; init; }
        public required int First { get; init; }
        public required int Last { get; init; }
        public required List<(string Name, string Type, bool IsOutput)> Arguments { get; init; }
    }

    public static GraphDocument Read(ExportTable table, TypeMappings? types)
    {
        var vm = table.Exports.First(export => ExportTable.TypeOf(export) is "RigVM" && export["ByteCodeStorage"] is JObject);
        var functions = (vm["FunctionNamesStorage"] as JArray ?? []).Select(name => (string?) name ?? "Function").ToList();
        var byteCode = (JObject) vm["ByteCodeStorage"]!;
        var instructions = (byteCode["Instructions"] as JArray ?? []).OfType<JObject>().ToList();
        var branches = (byteCode["BranchInfos"] as JArray ?? []).OfType<JObject>().ToList();
        var callables = Callables(byteCode);

        var registers = Registers(table, vm);
        var literals = LiteralValues(table, vm);

        string NameOf(JToken? operand) =>
            operand is JObject value && registers.TryGetValue(Integer(value["MemoryType"]), out var list)
            && Integer(value["RegisterIndex"]) is var index && index >= 0 && index < list.Count ? list[index] : string.Empty;

        (int, int) Key(JToken? operand) => operand is JObject value ? (Integer(value["MemoryType"]), Integer(value["RegisterIndex"])) : (-1, -1);

        /* Pass one: each running instruction is a unit, owned by the node most of its registers name */
        var units = new List<Unit>();

        for (var at = 0; at < instructions.Count; at++)
        {
            var instruction = instructions[at];
            var op = Integer(instruction["OpCode"]);
            var arguments = (instruction["Arguments"] as JArray ?? instruction["Operands"] as JArray ?? []).OfType<JObject>().ToList();

            string unitName;
            List<string>? argumentNames = null;
            List<bool>? argumentOutputs = null;

            if (op == ExecuteCallableOp)
            {
                var callable = callables.FirstOrDefault(candidate => candidate.Index == Integer(instruction["CallableIndex"], -1));
                unitName = callable?.Name ?? "Function";
                argumentNames = callable?.Arguments.Select(argument => argument.Name).ToList();
                argumentOutputs = callable?.Arguments.Select(argument => argument.IsOutput).ToList();
            }
            else if (op == ExecuteOp || op <= 64)
            {
                var functionIndex = Integer(instruction["FunctionIndex"], -1);
                unitName = UnitName(functionIndex >= 0 && functionIndex < functions.Count ? functions[functionIndex] : "Unknown");
            }
            else
            {
                continue;
            }

            var names = arguments.Select(argument => Parse(NameOf(argument))).ToList();
            var nodeKey = ChooseNode(names, unitName) ?? $"{unitName}#{at}";

            var isEvent = unitName is "BeginExecution" or "InverseExecution" or "PrepareForExecution" or "UserDefinedEvent" or "InteractionExecution";
            var runs = isEvent || op == ExecuteCallableOp || Runs(unitName, types);

            var node = new GraphNode
            {
                Title = op == ExecuteCallableOp ? Friendly(unitName) : Title(unitName, nodeKey, literals),
                Kind = op == ExecuteCallableOp ? "Rig Function Call" : unitName,
                TitleColor = op == ExecuteCallableOp ? UnrealColors.FunctionCallTitle : TitleColor(unitName, isEvent),
                Glyph = isEvent ? "◆" : op == ExecuteCallableOp ? "ƒ" : null
            };

            var unit = new Unit
            {
                Instruction = at, Name = unitName, NodeKey = nodeKey, Node = node, Runs = runs, Arguments = arguments,
                ArgumentNames = argumentNames, ArgumentOutputs = argumentOutputs
            };

            if (runs && !isEvent) unit.ExecIn = node.AddInput(string.Empty, Colors.White, EPinShape.Exec);
            if (runs) unit.ExecOut = node.AddOutput(string.Empty, Colors.White, EPinShape.Exec);

            units.Add(unit);
        }

        /* Which registers are read by something other than the node they are named after */
        var readElsewhere = new HashSet<(int, int)>();

        foreach (var instruction in instructions.Where(instruction => Integer(instruction["OpCode"]) == CopyOp)) readElsewhere.Add(Key(instruction["Source"]));

        foreach (var unit in units)
        {
            foreach (var argument in unit.Arguments)
            {
                if (Parse(NameOf(argument)).Node != unit.NodeKey) readElsewhere.Add(Key(argument));
            }
        }

        /* Pass two: pins, and who owns each register that comes out of a node */
        var owners = new Dictionary<(int, int), GraphPin>();
        var inputs = new List<(Unit Unit, GraphPin Pin, (int, int) Register)>();
        var pinsByName = new Dictionary<string, GraphPin>(StringComparer.Ordinal);

        foreach (var unit in units)
        {
            var declared = DeclaredPins(unit.Name, types);

            for (var index = 0; index < unit.Arguments.Count; index++)
            {
                var argument = unit.Arguments[index];
                var key = Key(argument);
                var full = NameOf(argument);
                var parsed = Parse(full);
                var isOwn = parsed.Node == unit.NodeKey;

                var label = unit.ArgumentNames?.ElementAtOrDefault(index) ?? (isOwn ? parsed.Pin : declared?.ElementAtOrDefault(index) ?? parsed.Pin);
                if (NativeHidden(label)) continue;

                var isOutput = unit.ArgumentOutputs?.ElementAtOrDefault(index)
                               ?? isOwn && !parsed.IsConst && key.Item1 == 0 && (readElsewhere.Contains(key) || IsOutputName(label, unit.Name));

                var pin = isOutput ? unit.Node.AddOutput(Friendly(label)) : unit.Node.AddInput(Friendly(label));
                Style(pin, literals.GetValueOrDefault(full));

                if (isOutput)
                {
                    owners[key] = pin;
                }
                else
                {
                    if (literals.TryGetValue(full, out var literal)) pin.DefaultValue = literal;
                    inputs.Add((unit, pin, key));
                }

                if (full.Length > 0) pinsByName[full] = pin;
            }
        }

        var document = new GraphDocument { Notice = "Rebuilt from the rig's RigVM the way Reflection does. Laid out by Mirror." };

        /* The rig graph: everything outside a function's instructions */
        var rigUnits = units.Where(unit => !callables.Any(callable => unit.Instruction >= callable.First && unit.Instruction <= callable.Last)).ToList();
        var rigGraph = BuildGraph(rigUnits, instructions, branches, owners, inputs, pinsByName, NameOf, Key, null, out var bookmarks);

        var rigEntry = new GraphEntry("RigGraph", EGraphKind.Rig, rigGraph) { Detail = $"{bookmarks.Count} event{(bookmarks.Count == 1 ? "" : "s")}" };
        foreach (var bookmark in bookmarks) rigEntry.Bookmarks.Add(bookmark);

        document.Section("GRAPHS").Entries.Add(rigEntry);

        foreach (var callable in callables.OrderBy(callable => callable.Name, StringComparer.OrdinalIgnoreCase))
        {
            var captured = callable;
            var body = units.Where(unit => unit.Instruction >= captured.First && unit.Instruction <= captured.Last).ToList();

            document.Section("FUNCTIONS").Entries.Add(new GraphEntry(callable.Name, EGraphKind.Function,
                () => BuildGraph(body, instructions, branches, owners, inputs, pinsByName, NameOf, Key, captured, out _)));
        }

        document.Initial = rigEntry;

        return document;
    }

    /* One graph out of a set of units: the wires between them, and its execution chains */
    private static GraphData BuildGraph(List<Unit> units, List<JObject> instructions, List<JObject> branches,
        Dictionary<(int, int), GraphPin> owners, List<(Unit Unit, GraphPin Pin, (int, int) Register)> inputs, Dictionary<string, GraphPin> pinsByName,
        Func<JToken?, string> nameOf, Func<JToken?, (int, int)> keyOf, Callable? function, out List<GraphBookmark> bookmarks)
    {
        var graph = new GraphData { Layout = ELayoutFlow.LeftToRight };
        var members = units.Select(unit => unit.Node).ToHashSet();
        bookmarks = [];

        foreach (var unit in units)
        {
            graph.Add(unit.Node);
            if (unit.Node.Glyph == "◆") bookmarks.Add(new GraphBookmark(unit.Node.Title, unit.Node));
        }

        /* A function's entry and return, whose pins are its arguments' forwarded registers */
        GraphNode? entry = null;
        GraphNode? result = null;
        var entryPins = new Dictionary<string, GraphPin>(StringComparer.OrdinalIgnoreCase);
        var returnPins = new Dictionary<string, GraphPin>(StringComparer.OrdinalIgnoreCase);

        if (function is not null)
        {
            entry = graph.Add(new GraphNode { Title = Friendly(function.Name), TitleColor = UnrealColors.FunctionTerminatorTitle, Kind = "Entry", Glyph = "ƒ" });
            entry.AddOutput(string.Empty, Colors.White, EPinShape.Exec);

            result = graph.Add(new GraphNode { Title = "Return", TitleColor = UnrealColors.FunctionTerminatorTitle, Kind = "Return" });
            result.AddInput(string.Empty, Colors.White, EPinShape.Exec);

            foreach (var (name, type, isOutput) in function.Arguments)
            {
                var pin = isOutput ? result.AddInput(Friendly(name)) : entry.AddOutput(Friendly(name));
                pin.Color = CppColor(type);
                pin.TypeName = type;

                (isOutput ? returnPins : entryPins)[name] = pin;
            }
        }

        GraphPin? Pseudo(string registerName)
        {
            var parsed = Parse(registerName);
            var local = Local(parsed.Node);

            if (local.EndsWith("Entry", StringComparison.Ordinal) && entryPins.TryGetValue(parsed.Pin, out var entryPin)) return entryPin;
            if (local.EndsWith("Return", StringComparison.Ordinal) && returnPins.TryGetValue(parsed.Pin, out var returnPin)) return returnPin;

            return null;
        }

        /* Registers passed straight to another node */
        foreach (var (unit, pin, register) in inputs)
        {
            if (!members.Contains(unit.Node)) continue;

            if (owners.TryGetValue(register, out var output) && members.Contains(output.Node) && !ReferenceEquals(output.Node, unit.Node))
            {
                graph.Link(output, pin);
                continue;
            }

            var name = unit.Arguments.Where(argument => keyOf(argument) == register).Select(nameOf).FirstOrDefault();
            if (name is not null && Pseudo(name) is { IsOutput: true } forwarded) graph.Link(forwarded, pin);
        }

        /* Copies from one register into another */
        var first = units.Count == 0 ? 0 : units.Min(unit => unit.Instruction);
        var last = function?.Last ?? (units.Count == 0 ? -1 : units.Max(unit => unit.Instruction) + 8);

        for (var at = Math.Max(0, function?.First ?? 0); at <= Math.Min(instructions.Count - 1, Math.Max(last, first)); at++)
        {
            var instruction = instructions[at];
            if (Integer(instruction["OpCode"]) != CopyOp) continue;

            var sourceName = nameOf(instruction["Source"]);
            var targetName = nameOf(instruction["Target"]);

            var from = owners.TryGetValue(keyOf(instruction["Source"]), out var owned) && members.Contains(owned.Node) ? owned : Pseudo(sourceName);
            var to = pinsByName.TryGetValue(targetName, out var named) && members.Contains(named.Node) && !named.IsOutput ? named : Pseudo(targetName);

            if (from is null || to is null || !from.IsOutput || to.IsOutput || ReferenceEquals(from.Node, to.Node)) continue;
            if (to.Links.Contains(from)) continue;

            graph.Link(from, to);
        }

        ChainExecution(graph, units, branches, entry, result);

        return graph;
    }

    private static List<Callable> Callables(JObject byteCode)
    {
        var callables = new List<Callable>();

        foreach (var info in (byteCode["CallableInfos"] as JArray ?? []).OfType<JObject>())
        {
            var path = (string?) info["Name"] ?? "Function";
            var name = path[(Math.Max(path.LastIndexOf(':'), path.LastIndexOf('.')) + 1)..];

            callables.Add(new Callable
            {
                Index = Integer(info["Index"]),
                Name = name,
                First = Integer(info["FirstInstruction"]),
                Last = Integer(info["LastInstruction"]),
                Arguments = (info["Arguments"] as JArray ?? []).OfType<JObject>()
                    .Select(argument => ((string?) argument["Name"] ?? "Arg", (string?) argument["TypeString"] ?? string.Empty, Integer(argument["Direction"]) == 1))
                    .ToList()
            });
        }

        return callables;
    }

    /* The node an instruction belongs to: the one its registers are named after, preferring one named
     * for the unit it runs over a function's entry or return it reads from */
    private static string? ChooseNode(List<RegisterName> names, string unitName)
    {
        var stem = unitName.EndsWith("V2", StringComparison.Ordinal) ? unitName[..^2] : unitName;

        return names.Where(name => name.Node.Length > 0)
            .GroupBy(name => name.Node)
            .Select(group =>
            {
                var local = Local(group.Key);
                var last = local[(local.LastIndexOf('_') + 1)..];
                var score = group.Count();

                if (local.Contains(stem, StringComparison.Ordinal)) score += 10;
                if (local.EndsWith("Entry", StringComparison.Ordinal) || local.EndsWith("Return", StringComparison.Ordinal)) score -= 20;
                if (int.TryParse(last, out _)) score += 1;

                return (group.Key, score);
            })
            .OrderByDescending(pair => pair.score)
            .Select(pair => pair.Key)
            .FirstOrDefault();
    }

    /* Register names by memory type. A VM keeps them in its own property bags; an older one in the
     * memory classes it was compiled with. */
    private static Dictionary<int, List<string>> Registers(ExportTable table, JObject vm)
    {
        var registers = new Dictionary<int, List<string>>();

        foreach (var (key, type) in new[] { ("DefaultWorkMemoryStorage", 0), ("LiteralMemoryStorage", 1), ("DefaultDebugMemoryStorage", 3) })
        {
            if (vm[key]?["PropertyDescs"] is JArray { Count: > 0 } descs)
            {
                registers[type] = descs.OfType<JObject>().Select(desc => (string?) desc["Name"] ?? string.Empty).ToList();
            }
        }

        foreach (var memory in table.Exports.Where(export => ExportTable.TypeOf(export) == "RigVMMemoryStorageGeneratorClass"))
        {
            var type = EnumValue(memory["MemoryType"]) switch
            {
                "Work" => 0,
                "Literal" => 1,
                "External" => 2,
                "Debug" => 3,
                _ => Integer(memory["MemoryType"], ExportTable.NameOfExport(memory).Contains("Literal") ? 1 : 0)
            };

            if (registers.ContainsKey(type)) continue;

            registers[type] = (memory["ChildProperties"] as JArray ?? []).OfType<JObject>().Select(property => (string?) property["Name"] ?? string.Empty).ToList();
        }

        return registers;
    }

    /* Each literal register's value, the way a pin shows it */
    private static Dictionary<string, string> LiteralValues(ExportTable table, JObject vm)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        void Take(JObject? source)
        {
            if (source is null) return;

            foreach (var property in source.Properties())
            {
                var text = property.Value switch
                {
                    JValue { Value: bool flag } => flag ? "true" : "false",
                    JValue { Value: double number } => number.ToString("0.###", CultureInfo.InvariantCulture),
                    JValue scalar when scalar.Type != JTokenType.Null => scalar.ToString(CultureInfo.InvariantCulture),
                    JObject structure when structure.ContainsKey("Name") && structure.ContainsKey("Type") => (string?) structure["Name"],
                    JObject structure when structure.ContainsKey("X") && structure.ContainsKey("Y") => string.Join(", ", structure.Properties().Take(4).Select(part => Number(part.Value).ToString("0.##", CultureInfo.InvariantCulture))),
                    _ => null
                };

                if (text is not null) values[property.Name] = text.Length > 28 ? text[..27] + "…" : text;
            }
        }

        foreach (var defaults in table.Exports.Where(export => ExportTable.NameOfExport(export).StartsWith("Default__RigVMMemory", StringComparison.Ordinal)))
        {
            Take(ExportTable.Properties(defaults));
        }

        Take(vm["LiteralMemoryStorage"]?["Values"] as JObject);

        return values;
    }

    /* "FRigUnit_SlideChain::Execute" is "SlideChain" */
    private static string UnitName(string function)
    {
        var name = function.Replace("::Execute", "");

        foreach (var prefix in new[] { "FRigUnit_", "FRigVMFunction_", "FControlRigUnit_", "FRigDispatch_", "F" })
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length) return name[prefix.Length..];
        }

        return name;
    }

    private static string Title(string unit, string node, Dictionary<string, string> literals) => unit switch
    {
        "BeginExecution" => "Forwards Solve",
        "InverseExecution" => "Backwards Solve",
        "PrepareForExecution" => "Construction Event",
        "InteractionExecution" => "Interaction",
        "UserDefinedEvent" => literals.FirstOrDefault(pair => pair.Key.StartsWith(node + "_EventName", StringComparison.Ordinal)).Value ?? "Event",
        "ControlFlowBranch" => "Branch",
        "Sequence" => "Sequence",
        _ => Friendly(unit.EndsWith("V2", StringComparison.Ordinal) ? unit[..^2] : unit)
    };

    private static Color? TitleColor(string unit, bool isEvent)
    {
        if (isEvent) return UnrealColors.EventTitle;
        if (unit.StartsWith("Math", StringComparison.Ordinal)) return UnrealColors.PureFunctionCallTitle;
        if (unit.StartsWith("Get", StringComparison.Ordinal)) return UnrealColors.Linear(0.0, 0.3, 0.5);
        if (unit is "ControlFlowBranch" or "Sequence") return UnrealColors.ExecSequenceTitle;

        return UnrealColors.FunctionCallTitle;
    }

    /* Whether a unit runs in the execution chain or is only evaluated for its outputs */
    private static bool Runs(string unit, TypeMappings? types)
    {
        if (types is not null)
        {
            foreach (var name in new[] { "RigUnit_" + unit, "RigVMFunction_" + unit, unit })
            {
                if (!types.Types.TryGetValue(name, out var structure)) continue;

                for (var current = structure; current is not null; current = current.Super.Value)
                {
                    if (current.Name is "RigUnitMutable" or "RigVMStructMutable" or "RigUnit_HighlevelBaseMutable" or "RigUnit_DynamicHierarchyBaseMutable") return true;
                    if (current.Properties.Values.Any(property => property.MappingType.StructType?.Contains("ExecuteContext") == true)) return true;
                }

                return false;
            }
        }

        if (unit.StartsWith("Math", StringComparison.Ordinal) || unit.StartsWith("Get", StringComparison.Ordinal)) return false;

        return unit.StartsWith("Set", StringComparison.Ordinal) || unit.Contains("Constraint") || unit.StartsWith("Modify", StringComparison.Ordinal)
               || unit is "Sequence" or "ControlFlowBranch" || unit.Contains("ForLoop") || unit.Contains("ForEach") || unit.Contains("Solve")
               || unit.Contains("IK") || unit.StartsWith("Add", StringComparison.Ordinal) || unit.StartsWith("Spawn", StringComparison.Ordinal)
               || unit.Contains("PoseReader");
    }

    /* A unit's pins in the order its arguments are passed, from its struct, for registers that
     * don't carry the node's own name */
    private static List<string>? DeclaredPins(string unit, TypeMappings? types)
    {
        if (types is null) return null;

        foreach (var name in new[] { "RigUnit_" + unit, "RigVMFunction_" + unit, unit })
        {
            if (!types.Types.TryGetValue(name, out var structure)) continue;

            var chain = new List<Struct>();
            for (var current = structure; current is not null; current = current.Super.Value) chain.Add(current);
            chain.Reverse();

            return chain.SelectMany(current => current.Properties.OrderBy(pair => pair.Key).Select(pair => pair.Value))
                .Where(property => property.MappingType.StructType?.Contains("ExecuteContext") != true)
                .Select(property => property.Name)
                .Distinct()
                .ToList();
        }

        return null;
    }

    /* Pins the rig editor never shows: a branch's block bookkeeping, caches and work data */
    private static bool NativeHidden(string pin) =>
        pin is "BlockToRun" or "WorkData" or "Cache" or "CachedIndex" or "CachedItem" or "CachedItems"
        || pin.StartsWith("Cached", StringComparison.Ordinal) || pin.EndsWith("Cache", StringComparison.Ordinal) || pin.EndsWith("Caches", StringComparison.Ordinal);

    private static bool IsOutputName(string pin, string unit) =>
        pin is "Result" or "Output" or "Success" or "Count" or "Index" or "Ratio" or "Item" or "Element" or "Found" or "Valid"
        || (unit.StartsWith("Get", StringComparison.Ordinal) && pin is "Transform" or "Translation" or "Rotation" or "Scale" or "Value" or "Vector" or "Items" or "Curve");

    private static void Style(GraphPin pin, string? literal)
    {
        pin.Color = literal switch
        {
            "true" or "false" => UnrealColors.Boolean,
            not null when double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out _) => UnrealColors.Double,
            not null when literal.Contains(',') => UnrealColors.Vector,
            not null => UnrealColors.Name,
            _ => Color.FromRgb(0x9A, 0x9A, 0xA3)
        };
    }

    private static Color CppColor(string? type) => type switch
    {
        "bool" => UnrealColors.Boolean,
        "float" or "double" => UnrealColors.Double,
        "int32" => UnrealColors.Int,
        "FName" => UnrealColors.Name,
        "FString" => UnrealColors.String,
        "FVector" => UnrealColors.Vector,
        "FRotator" => UnrealColors.Rotator,
        "FTransform" or "FEulerTransform" => UnrealColors.Transform,
        "FQuat" => UnrealColors.Rotator,
        _ => UnrealColors.Struct
    };

    /* Execution: each event's chain in instruction order, with a branch's outputs leading into the
     * instructions each one runs */
    private static void ChainExecution(GraphData graph, List<Unit> units, List<JObject> branches, GraphNode? entry, GraphNode? result)
    {
        var running = units.Where(unit => unit.Runs).OrderBy(unit => unit.Instruction).ToList();

        JObject? BlockOf(int instruction) => branches
            .Where(branch => Integer(branch["FirstInstruction"]) <= instruction && instruction <= Integer(branch["LastInstruction"]))
            .OrderBy(branch => Integer(branch["LastInstruction"]) - Integer(branch["FirstInstruction"]))
            .FirstOrDefault();

        var lastInBlock = new Dictionary<string, Unit>();
        var branchOutputs = new Dictionary<JObject, GraphPin>(ReferenceEqualityComparer.Instance);

        var flow = running.Where(unit => unit.Name is "ControlFlowBranch" or "Sequence" || unit.Name.Contains("ForLoop") || unit.Name.Contains("ForEach")).ToList();

        /* A branch info names the JumpToBranch after its node, so it belongs to the flow node just before it */
        Unit? FlowNodeOf(JObject branch)
        {
            var at = Integer(branch["InstructionIndex"]);
            return flow.Where(unit => unit.Instruction <= at).MaxBy(unit => unit.Instruction);
        }

        foreach (var unit in flow)
        {
            foreach (var branch in branches.Where(branch => ReferenceEquals(FlowNodeOf(branch), unit)))
            {
                var label = (string?) branch["Label"] ?? "Then";

                if (label == "Completed" && unit.ExecOut is not null)
                {
                    unit.ExecOut.Name = "Completed";
                    branchOutputs[branch] = unit.ExecOut;
                    continue;
                }

                branchOutputs[branch] = unit.Node.AddOutput(label, Colors.White, EPinShape.Exec);
            }
        }

        var startOut = entry?.Outputs.FirstOrDefault();
        GraphPin? lastTopOut = startOut;
        Unit? lastTop = null;

        foreach (var unit in running)
        {
            var block = BlockOf(unit.Instruction);
            var key = block is null ? "top" : $"{Integer(block["InstructionIndex"])}:{(string?) block["Label"]}";

            if (unit.ExecIn is not null)
            {
                if (lastInBlock.TryGetValue(key, out var previous) && previous.ExecOut is { IsConnected: false } previousOut)
                {
                    graph.Link(previousOut, unit.ExecIn);
                }
                else if (block is not null && branchOutputs.TryGetValue(block, out var output) && !output.IsConnected)
                {
                    graph.Link(output, unit.ExecIn);
                }
                else if (block is null && lastTopOut is { IsConnected: false })
                {
                    graph.Link(lastTopOut, unit.ExecIn);
                }
            }

            lastInBlock[key] = unit;

            if (block is null)
            {
                lastTop = unit;
                lastTopOut = unit.ExecOut;
            }
        }

        if (result?.Inputs.FirstOrDefault() is { } returnIn && (lastTop?.ExecOut ?? startOut) is { IsConnected: false } tail) graph.Link(tail, returnIn);
    }
}
