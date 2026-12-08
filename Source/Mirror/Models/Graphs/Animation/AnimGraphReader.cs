using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Media;

using Newtonsoft.Json.Linq;

using Mirror.Models.Graphs.Blueprints;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Animation;

/* An animation blueprint's anim graph, from the anim nodes the cook keeps.
 *
 * Every node of an anim graph compiles into a struct property on the generated class
 * ("AnimGraphNode_SequencePlayer_2"), and its value on the class default object holds the node's
 * settings and its pose inputs, each an FPoseLink whose LinkID is the index of the node feeding it
 * among those properties. So the anim graph is the tree under the Root node. State machines are
 * baked into BakedStateMachines: their states, the node each state's pose comes out of, and the
 * transitions between them, with node indices counted from the other end of the same list.
 *
 * The rest of the blueprint (its event graph and functions) is bytecode like any other blueprint's. */
internal static class AnimGraphReader
{
    public static bool CanRead(ExportTable table) => table.FirstOfType("AnimBlueprintGeneratedClass") is not null;

    private sealed class AnimNode
    {
        public required int Index { get; init; }
        public required string Name { get; init; }
        public required string Type { get; init; }
        public required JObject Value { get; init; }
        public List<(string Label, int Link, bool ComponentSpace)> Inputs { get; } = [];
    }

    public static GraphDocument Read(ExportTable table)
    {
        var document = new GraphDocument { Notice = "Rebuilt from the compiled anim nodes and bytecode the way Reflection does. Laid out by Mirror." };

        var generated = table.FirstOfType("AnimBlueprintGeneratedClass")!;
        var defaults = table.Resolve(generated["ClassDefaultObject"])
                       ?? table.Exports.FirstOrDefault(export => ExportTable.NameOfExport(export).StartsWith("Default__", StringComparison.Ordinal));
        var values = ExportTable.Properties(defaults) ?? new JObject();

        /* The anim nodes in the order their LinkIDs count them */
        var nodes = new List<AnimNode>();

        foreach (var property in (generated["ChildProperties"] as JArray ?? []).OfType<JObject>())
        {
            var name = (string?) property["Name"] ?? string.Empty;
            if ((string?) property["Type"] != "StructProperty" || !name.StartsWith("AnimGraphNode_", StringComparison.Ordinal)) continue;

            var structType = ExportTable.NameOf(property["Struct"]) ?? name;
            var node = new AnimNode { Index = nodes.Count, Name = name, Type = structType, Value = values[name] as JObject ?? new JObject() };

            CollectPoseLinks(node);
            nodes.Add(node);
        }

        var machines = (ExportTable.Property(generated, "BakedStateMachines") as JArray ?? []).OfType<JObject>().ToList();

        int Reversed(int index) => nodes.Count - 1 - index;

        var section = document.Section("GRAPHS");

        if (nodes.Count > 0)
        {
            var root = nodes.FirstOrDefault(node => node.Name.StartsWith("AnimGraphNode_Root", StringComparison.Ordinal)) ?? nodes[0];

            var animGraph = new GraphEntry("AnimGraph", EGraphKind.AnimGraph, PoseGraph(table, nodes, root, machines, Reversed)) { Detail = "Anim Graph" };

            /* Each state machine in the anim graph, and each state's own pose graph inside it */
            foreach (var machineNode in nodes.Where(node => node.Type.Contains("StateMachine")))
            {
                var machineIndex = Integer(machineNode.Value["StateMachineIndexInClass"], -1);
                if (machineIndex < 0 || machineIndex >= machines.Count) continue;

                var machine = machines[machineIndex];
                var machineName = (string?) machine["MachineName"] ?? "State Machine";
                var machineEntry = new GraphEntry(machineName, EGraphKind.StateMachine, StateMachineGraph(machine)) { Detail = "State Machine" };

                foreach (var state in (machine["States"] as JArray ?? []).OfType<JObject>())
                {
                    var stateName = (string?) state["StateName"] ?? "State";
                    var rootIndex = Reversed(Integer(state["StateRootNodeIndex"], -1));

                    if (rootIndex < 0 || rootIndex >= nodes.Count) continue;

                    var stateRoot = nodes[rootIndex];
                    var stateEntry = new GraphEntry(stateName, Bool(state["bIsAConduit"]) ? EGraphKind.Transition : EGraphKind.State,
                        () => PoseGraph(table, nodes, stateRoot, machines, Reversed)) { Detail = Bool(state["bIsAConduit"]) ? "Conduit" : "State" };

                    machineEntry.Children.Add(stateEntry);
                }

                animGraph.Children.Add(machineEntry);
            }

            section.Entries.Add(animGraph);
            document.Initial = animGraph;
        }

        /* The event graph and functions, from the bytecode */
        BlueprintGraphReader.Read(table, document);

        document.Initial ??= document.AllEntries.FirstOrDefault();

        return document;
    }

    /* The pose inputs of a node: every FPoseLink in its value, in the order its fields are written */
    private static void CollectPoseLinks(AnimNode node)
    {
        foreach (var field in node.Value.Properties())
        {
            switch (field.Value)
            {
                case JObject link when link.ContainsKey("LinkID") && link.Count <= 3:
                    node.Inputs.Add((PoseLabel(node.Type, field.Name, -1), Integer(link["LinkID"], -1), field.Name.Contains("Component") || node.Type.Contains("SkeletalControl")));
                    break;

                case JArray links when links.Count > 0 && links.All(item => item is JObject entry && entry.ContainsKey("LinkID")):
                    for (var at = 0; at < links.Count; at++)
                    {
                        node.Inputs.Add((PoseLabel(node.Type, field.Name, at), Integer(links[at]["LinkID"], -1), false));
                    }

                    break;
            }
        }
    }

    private static string PoseLabel(string type, string field, int index)
    {
        var label = (type, field) switch
        {
            (_, "Result") => "Result",
            ("AnimNode_Slot", "Source") => "Source",
            ("AnimNode_LayeredBoneBlend", "BasePose") => "Base Pose",
            ("AnimNode_LayeredBoneBlend", "BlendPoses") => "Blend Poses",
            ("AnimNode_BlendListByBool", "BlendPose") => index == 0 ? "True Pose" : index == 1 ? "False Pose" : "Blend Pose",
            ("AnimNode_ApplyAdditive", "Base") => "Base",
            ("AnimNode_ApplyAdditive", "Additive") => "Additive",
            (_, "ComponentPose") => "Component Pose",
            (_, "SamplePoseLinks") => "Sample",
            _ => Friendly(field)
        };

        return index >= 0 && label != "True Pose" && label != "False Pose" ? $"{label} {index}" : label;
    }

    /* The pose tree under a result node, flowing left to right into it */
    private static GraphData PoseGraph(ExportTable table, List<AnimNode> nodes, AnimNode root, List<JObject> machines, Func<int, int> reversed)
    {
        var graph = new GraphData { Layout = ELayoutFlow.LeftToRight };
        var built = new Dictionary<int, GraphNode>();

        GraphNode Build(AnimNode node, int depth)
        {
            if (built.TryGetValue(node.Index, out var existing)) return existing;

            var graphNode = new GraphNode { Kind = Friendly(node.Type) };
            Describe(graphNode, node, table, machines);
            built[node.Index] = graphNode;
            graph.Add(graphNode);

            var isResult = node.Type is "AnimNode_Root" or "AnimNode_StateResult" or "AnimNode_TransitionResult" or "AnimNode_BlendSpaceSampleResult"
                           || node.Name.StartsWith("AnimGraphNode_Root", StringComparison.Ordinal) || node.Name.StartsWith("AnimGraphNode_StateResult", StringComparison.Ordinal);

            /* A cached pose is read without a wire, the way the editor shows "use cached pose" */
            var inputs = node.Type.Contains("UseCachedPose") ? [] : node.Inputs;

            foreach (var (label, link, componentSpace) in inputs)
            {
                var pin = graphNode.AddInput(label, componentSpace ? ComponentPose : LocalPose);

                if (depth < 200 && link >= 0 && link < nodes.Count && link != node.Index)
                {
                    var source = Build(nodes[link], depth + 1);
                    if (source.Outputs.FirstOrDefault() is { } output) graph.Link(output, pin);
                }
            }

            if (!isResult) graphNode.AddOutput(string.Empty, node.Type.Contains("SkeletalControl") || node.Type.Contains("ComponentSpace") || node.Type.Contains("LocalToComponent") ? ComponentPose : LocalPose);

            if (node.Type.Contains("TransitionResult"))
            {
                graphNode.AddInput("Can Enter Transition", UnrealColors.Boolean).DefaultValue = Bool(node.Value["bCanEnterTransition"]) ? "true" : "false";
            }

            return graphNode;
        }

        Build(root, 0);

        return graph;
    }

    private static readonly Color LocalPose = Colors.White;
    private static readonly Color ComponentPose = UnrealColors.Linear(0.2, 0.7, 1.0);

    /* UAnimGraphNode_*::GetNodeTitle and GetNodeTitleColor, by node type */
    private static void Describe(GraphNode node, AnimNode anim, ExportTable table, List<JObject> machines)
    {
        var value = anim.Value;
        string? Asset(string field)
        {
            if (ExportTable.NameOf(value[field]) is { } name) return name;

            return value[field] is JObject soft && (string?) soft["AssetPathName"] is { } path ? path[(path.LastIndexOf('.') + 1)..] : null;
        }

        node.ExportIndex = -1;

        switch (anim.Type)
        {
            case "AnimNode_Root":
                node.Title = "Output Pose";
                node.TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7);
                break;

            case "AnimNode_StateResult":
                node.Title = "Output Animation Pose";
                node.TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7);
                break;

            case "AnimNode_TransitionResult":
                node.Title = "Result";
                node.TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7);
                break;

            case "AnimNode_BlendSpaceSampleResult":
                node.Title = "Output Animation Pose";
                node.Subtitles.Add("Blend Space Sample");
                node.TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7);
                break;

            case "AnimNode_SequencePlayer":
            case "AnimNode_SequencePlayer_Standalone":
                node.Title = Asset("Sequence") is { } sequence ? $"Play {sequence}" : "Sequence Player";
                node.TitleColor = UnrealColors.Linear(0.10, 0.60, 0.12);
                break;

            case "AnimNode_SequenceEvaluator":
            case "AnimNode_SequenceEvaluator_Standalone":
                node.Title = Asset("Sequence") is { } evaluated ? $"Evaluate {evaluated}" : "Sequence Evaluator";
                node.TitleColor = UnrealColors.Linear(0.10, 0.60, 0.12);
                break;

            case "AnimNode_BlendSpacePlayer":
            case "AnimNode_BlendSpacePlayer_Standalone":
            case "AnimNode_BlendSpaceGraph":
            case "AnimNode_BlendSpaceEvaluator":
                node.Title = Asset("BlendSpace") is { } blendSpace ? $"Blend Space '{blendSpace}'" : "Blend Space";
                node.TitleColor = UnrealColors.Linear(0.2, 0.8, 0.2);
                break;

            case "AnimNode_Slot":
                node.Title = $"Slot '{(string?) value["SlotName"] ?? "DefaultSlot"}'";
                node.TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7);
                break;

            case "AnimNode_StateMachine":
            {
                var index = Integer(value["StateMachineIndexInClass"], -1);
                node.Title = index >= 0 && index < machines.Count ? (string?) machines[index]["MachineName"] ?? "State Machine" : "State Machine";
                node.Subtitles.Add("State Machine");
                node.TitleColor = UnrealColors.Linear(0.8, 0.8, 0.8);
                break;
            }

            case "AnimNode_LayeredBoneBlend": node.Title = "Layered blend per bone"; break;
            case "AnimNode_TwoWayBlend": node.Title = "Blend"; break;
            case "AnimNode_ApplyAdditive": node.Title = "Apply Additive"; break;
            case "AnimNode_ApplyMeshSpaceAdditive": node.Title = "Apply Mesh Space Additive"; break;
            case "AnimNode_BlendListByBool": node.Title = "Blend Poses (bool)"; break;
            case "AnimNode_BlendListByInt": node.Title = "Blend Poses (int)"; break;
            case "AnimNode_BlendListByEnum": node.Title = "Blend Poses (enum)"; break;
            case "AnimNode_SaveCachedPose": node.Title = "Save cached pose"; node.TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7); break;
            case "AnimNode_UseCachedPose": node.Title = "Use cached pose"; node.TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7); break;
            case "AnimNode_LinkedAnimLayer": node.Title = (string?) value["Layer"] ?? "Linked Anim Layer"; node.TitleColor = UnrealColors.Linear(0.2, 0.4, 0.8); break;
            case "AnimNode_LinkedAnimGraph": node.Title = "Linked Anim Graph"; node.TitleColor = UnrealColors.Linear(0.2, 0.4, 0.8); break;
            case "AnimNode_LinkedInputPose": node.Title = "Input Pose"; break;
            case "AnimNode_ConvertLocalToComponentSpace": node.Title = "Local To Component"; break;
            case "AnimNode_ConvertComponentToLocalSpace": node.Title = "Component To Local"; break;
            case "AnimNode_Inertialization": node.Title = "Inertialization"; break;
            case "AnimNode_DeadBlending": node.Title = "Dead Blending"; break;
            case "AnimNode_RefPose": node.Title = "Reference Pose"; break;
            case "AnimNode_ModifyBone": node.Title = "Transform (Modify) Bone"; node.TitleColor = UnrealColors.Linear(0.75, 0.75, 0.10); break;
            case "AnimNode_ControlRig": node.Title = Asset("ControlRigClass") is { } rig ? $"Control Rig '{rig}'" : "Control Rig"; node.TitleColor = UnrealColors.Linear(0.75, 0.75, 0.10); break;

            default:
            {
                var name = anim.Type.StartsWith("AnimNode_", StringComparison.Ordinal) ? anim.Type[9..] : anim.Type;
                node.Title = Friendly(name);

                if (anim.Type.Contains("SkeletalControl") || anim.Inputs.Any(input => input.ComponentSpace)) node.TitleColor = UnrealColors.Linear(0.75, 0.75, 0.10);
                break;
            }
        }

        _ = table;
    }

    /* A state machine: its entry, its states, and the transitions between them */
    private static GraphData StateMachineGraph(JObject machine)
    {
        var graph = new GraphData { Layout = ELayoutFlow.LeftToRight, StraightLinks = true };
        var states = (machine["States"] as JArray ?? []).OfType<JObject>().ToList();
        var stateNodes = new List<GraphNode>();

        var entry = graph.Add(new GraphNode { Title = "Entry", Style = ENodeStyle.Pill, TitleColor = UnrealColors.Linear(0.7, 0.7, 0.7), Kind = "State Machine Entry" });
        entry.AddOutput(string.Empty).IsHidden = true;

        foreach (var state in states)
        {
            var isConduit = Bool(state["bIsAConduit"]);
            var node = graph.Add(new GraphNode
            {
                Title = (string?) state["StateName"] ?? "State",
                Style = ENodeStyle.Pill,
                TitleColor = isConduit ? UnrealColors.Linear(0.38, 0.45, 0.21) : UnrealColors.Linear(0.15, 0.35, 0.6),
                Kind = isConduit ? "Conduit" : "State"
            });

            /* States show no pins; transitions run between their edges */
            node.AddInput(string.Empty).IsHidden = true;
            node.AddOutput(string.Empty).IsHidden = true;
            stateNodes.Add(node);
        }

        var initial = Integer(machine["InitialState"], 0);
        if (initial >= 0 && initial < stateNodes.Count) graph.Link(entry.Outputs[0], stateNodes[initial].Inputs[0]);

        foreach (var transition in (machine["Transitions"] as JArray ?? []).OfType<JObject>())
        {
            var from = Integer(transition["PreviousState"], -1);
            var to = Integer(transition["NextState"], -1);

            if (from < 0 || to < 0 || from >= stateNodes.Count || to >= stateNodes.Count || from == to) continue;

            graph.Link(stateNodes[from].Outputs[0], stateNodes[to].Inputs[0]);
        }

        return graph;
    }
}
