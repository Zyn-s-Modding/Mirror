using System;
using System.Linq;

using Avalonia.Media;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.EdGraphs;

/* What the editor writes on a node of each family and what colour its title bar is. A node class
 * decides both in code (GetNodeTitle, GetNodeTitleColor), so they are known here by family. */
internal static class NodeTitles
{
    public static void Describe(GraphNode node, string type, JObject properties, ExportTable table)
    {
        if (type.StartsWith("NiagaraNode", StringComparison.Ordinal))
        {
            Niagara(node, type, properties);
            return;
        }

        if (type.StartsWith("K2Node", StringComparison.Ordinal))
        {
            K2(node, type, properties);
            return;
        }

        node.Title = Friendly(StripPrefixes(type));
    }

    /* Something worth jumping to from the sidebar */
    public static string? Bookmark(string type, JObject properties, GraphNode node) => type switch
    {
        "NiagaraNodeOutput" => node.Title,
        "K2Node_Event" or "K2Node_CustomEvent" or "K2Node_ComponentBoundEvent" or "K2Node_ActorBoundEvent" or "K2Node_InputAction"
            or "K2Node_InputKey" or "K2Node_EnhancedInputAction" => node.Title,
        _ => null
    };

    private static string StripPrefixes(string type)
    {
        foreach (var prefix in new[] { "K2Node_", "NiagaraNode", "AnimGraphNode_", "SoundCueGraphNode", "EdGraphNode_", "MaterialGraphNode", "RigVMEdGraphNode", "ControlRigGraphNode" })
        {
            if (type.StartsWith(prefix, StringComparison.Ordinal) && type.Length > prefix.Length) return type[prefix.Length..];
        }

        return type;
    }

    /* UEdGraphSchema_Niagara's title colours */
    private static void Niagara(GraphNode node, string type, JObject properties)
    {
        switch (type)
        {
            case "NiagaraNodeOp":
            {
                var op = (string?) properties["OpName"] ?? "Op";
                var split = op.LastIndexOf("::", StringComparison.Ordinal);
                node.Title = Friendly(split >= 0 ? op[(split + 2)..] : op);
                break;
            }

            case "NiagaraNodeFunctionCall":
            case "NiagaraNodeAssignment":
            {
                var name = Text(properties["FunctionDisplayName"]) ?? ExportTable.NameOf(properties["FunctionScript"]) ?? "Function";
                node.Title = Friendly(name);
                node.TitleColor = UnrealColors.Linear(0, 0, 1);
                break;
            }

            case "NiagaraNodeInput":
            {
                var input = properties["Input"] as JObject;
                node.Title = Text(input?["Name"]) ?? "Input";
                var usage = EnumValue(properties["Usage"]) ?? "Parameter";
                node.TitleColor = usage switch
                {
                    "SystemConstant" => Colors.White,
                    "Attribute" => UnrealColors.Linear(0, 1, 0),
                    "TranslatorConstant" => Colors.Gray,
                    "RapidIterationParameter" => UnrealColors.Linear(0.05, 0.05, 0.05),
                    _ => UnrealColors.Linear(1, 0, 0)
                };
                break;
            }

            case "NiagaraNodeOutput":
            {
                var usage = EnumValue(properties["ScriptType"]) ?? "Function";
                node.Title = "Output " + Friendly(usage.Replace("Script", ""));
                node.TitleColor = UnrealColors.ResultTitle;
                break;
            }

            case "NiagaraNodeParameterMapGet": node.Title = "Map Get"; break;
            case "NiagaraNodeParameterMapSet": node.Title = "Map Set"; break;
            case "NiagaraNodeParameterMapFor": node.Title = "Map For"; break;
            case "NiagaraNodeCustomHlsl":
                node.Title = Text(properties["Signature"]?["Name"]) ?? "Custom Hlsl";
                node.TitleColor = UnrealColors.Linear(1, 1, 0);
                break;
            case "NiagaraNodeReroute": node.Style = ENodeStyle.Knot; break;
            case "NiagaraNodeIf": node.Title = "If"; break;
            case "NiagaraNodeSelect": node.Title = "Select"; break;
            case "NiagaraNodeStaticSwitch":
                node.Title = "Static Switch";
                if (Text(properties["InputParameterName"]) is { } switchName) node.Subtitles.Add(switchName);
                break;
            case "NiagaraNodeConvert": node.Title = Text(properties["Title"]) ?? "Convert"; break;
            case "NiagaraNodeSimTargetSelector": node.Title = "Select by Simulation Target"; break;
            case "NiagaraNodeUsageSelector": node.Title = "Select by Usage"; break;
            default: node.Title = Friendly(StripPrefixes(type)); break;
        }
    }

    /* Blueprint nodes, for a build that keeps its blueprint graphs */
    private static void K2(GraphNode node, string type, JObject properties)
    {
        string? Member(string reference) => (string?) properties[reference]?["MemberName"] is { } name && name != "None" ? name : null;

        switch (type)
        {
            case "K2Node_Event":
            case "K2Node_ComponentBoundEvent":
            case "K2Node_ActorBoundEvent":
                node.Title = "Event " + BlueprintNames.Event(Member("EventReference") ?? Text(properties["CustomFunctionName"]) ?? "Event");
                node.TitleColor = UnrealColors.EventTitle;
                node.Glyph = "◆";
                break;

            case "K2Node_CustomEvent":
                node.Title = Text(properties["CustomFunctionName"]) ?? "Custom Event";
                node.Subtitles.Add("Custom Event");
                node.TitleColor = UnrealColors.EventTitle;
                node.Glyph = "◆";
                break;

            case "K2Node_CallFunction":
            case "K2Node_CallParentFunction":
            case "K2Node_CallArrayFunction":
            case "K2Node_CallMaterialParameterCollectionFunction":
            {
                var name = Member("FunctionReference") ?? "Function";
                node.Title = BlueprintNames.Function(name);
                node.TitleColor = Bool(properties["bIsPureFunc"]) ? UnrealColors.PureFunctionCallTitle : UnrealColors.FunctionCallTitle;
                node.Glyph = "ƒ";

                if (type == "K2Node_CallParentFunction") node.TitleColor = UnrealColors.ParentFunctionCallTitle;
                break;
            }

            case "K2Node_VariableGet":
                node.Title = Friendly(Member("VariableReference") ?? "Variable");
                node.Style = ENodeStyle.Variable;
                break;

            case "K2Node_VariableSet":
                node.Title = "Set " + Friendly(Member("VariableReference") ?? "Variable");
                node.TitleColor = UnrealColors.FunctionCallTitle;
                break;

            case "K2Node_IfThenElse":
                node.Title = "Branch";
                node.TitleColor = UnrealColors.ExecBranchTitle;
                break;

            case "K2Node_ExecutionSequence":
                node.Title = "Sequence";
                node.TitleColor = UnrealColors.ExecSequenceTitle;
                break;

            case "K2Node_DynamicCast":
            case "K2Node_ClassDynamicCast":
                node.Title = "Cast To " + BlueprintNames.Class(ExportTable.NameOf(properties["TargetType"]) ?? "Object");
                node.TitleColor = UnrealColors.Linear(0.0, 0.4, 0.6);
                break;

            case "K2Node_MacroInstance":
                node.Title = Friendly(ExportTable.NameOf(properties["MacroGraphReference"]?["MacroGraph"]) ?? "Macro");
                node.TitleColor = Colors.Gray;
                break;

            case "K2Node_FunctionEntry":
                node.Title = Friendly(Member("FunctionReference") ?? "Function");
                node.TitleColor = UnrealColors.FunctionTerminatorTitle;
                break;

            case "K2Node_FunctionResult":
                node.Title = "Return Node";
                node.TitleColor = UnrealColors.FunctionTerminatorTitle;
                break;

            case "K2Node_Knot":
                node.Style = ENodeStyle.Knot;
                break;

            case "K2Node_Self":
                node.Title = "Self";
                node.Style = ENodeStyle.Variable;
                break;

            case "K2Node_MakeStruct":
            case "K2Node_BreakStruct":
            case "K2Node_SetFieldsInStruct":
            {
                var verb = type switch { "K2Node_MakeStruct" => "Make", "K2Node_BreakStruct" => "Break", _ => "Set Members in" };
                node.Title = $"{verb} {ExportTable.NameOf(properties["StructType"]) ?? "Struct"}";
                node.TitleColor = UnrealColors.PureFunctionCallTitle;
                break;
            }

            case "K2Node_PromotableOperator":
            case "K2Node_CommutativeAssociativeBinaryOperator":
                node.Title = BlueprintNames.Operator(Member("FunctionReference") ?? "+");
                node.Style = ENodeStyle.Compact;
                break;

            case "K2Node_Timeline":
                node.Title = Text(properties["TimelineName"]) ?? "Timeline";
                node.TitleColor = UnrealColors.Linear(1.0, 0.51, 0.0);
                break;

            case "K2Node_SpawnActorFromClass":
                node.Title = "SpawnActor";
                node.TitleColor = UnrealColors.FunctionCallTitle;
                break;

            default:
                node.Title = Friendly(StripPrefixes(type));
                node.TitleColor = UnrealColors.FunctionCallTitle;
                break;
        }
    }
}

/* How the editor writes blueprint names */
internal static class BlueprintNames
{
    /* "K2_SetActorLocation" is "Set Actor Location" */
    public static string Function(string name)
    {
        if (name.StartsWith("K2_", StringComparison.Ordinal)) name = name[3..];

        return Friendly(name);
    }

    /* A blueprint class without the "_C" its generated class carries */
    public static string Class(string name) => name.EndsWith("_C", StringComparison.Ordinal) ? name[..^2] : name;

    /* "ReceiveBeginPlay" is "BeginPlay", the way an event's title reads ("Event BeginPlay") */
    public static string Event(string name)
    {
        if (name.StartsWith("K2_", StringComparison.Ordinal)) name = name[3..];
        if (name.StartsWith("Receive", StringComparison.Ordinal) && name.Length > 7 && char.IsUpper(name[7])) name = name[7..];

        return name;
    }

    /* The symbol a math node shows in place of a title */
    public static string Operator(string function)
    {
        var name = function.ToLowerInvariant();

        if (name.StartsWith("add") || name == "+") return "+";
        if (name.StartsWith("subtract")) return "-";
        if (name.StartsWith("multiply")) return "×";
        if (name.StartsWith("divide")) return "÷";
        if (name.StartsWith("percent")) return "%";
        if (name.StartsWith("greaterequal")) return "≥";
        if (name.StartsWith("lessequal")) return "≤";
        if (name.StartsWith("greater")) return ">";
        if (name.StartsWith("less")) return "<";
        if (name.StartsWith("equalequal")) return "==";
        if (name.StartsWith("notequal")) return "!=";
        if (name.StartsWith("booland")) return "AND";
        if (name.StartsWith("boolor")) return "OR";
        if (name.StartsWith("boolxor")) return "XOR";
        if (name.StartsWith("not_")) return "NOT";

        return Friendly(function.Split('_').First());
    }
}
