using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia;
using Avalonia.Media;

using CUE4Parse.MappingsProvider;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Materials;

/* A material's or a material function's graph, read from the expressions the editor saved.
 *
 * Everything the editor drew is there: where each expression sat, what fed each of its inputs and
 * from which output, and the comment boxes. The material's own node, the one its outputs go into,
 * is never saved as an expression; the editor builds it from the material each time it opens, so it
 * is built here the same way, with the pins the blend mode and shading model leave unused dimmed. */
internal static class MaterialGraphReader
{
    private static readonly string[] MaterialTypes = ["Material"];

    private static readonly string[] FunctionTypes =
        ["MaterialFunction", "MaterialFunctionMaterialLayer", "MaterialFunctionMaterialLayerBlend"];

    public static bool CanRead(ExportTable table) =>
        table.FirstOfType([.. MaterialTypes, .. FunctionTypes]) is not null;

    private sealed class Pending
    {
        public required GraphNode Node { get; init; }
        public List<(GraphPin Pin, JToken Input)> Inputs { get; } = [];
    }

    public static GraphDocument Read(ExportTable table, TypeMappings? editorTypes)
    {
        var main = table.Main is { } named && (MaterialTypes.Contains(ExportTable.TypeOf(named)) || FunctionTypes.Contains(ExportTable.TypeOf(named)))
            ? named
            : table.FirstOfType([.. MaterialTypes, .. FunctionTypes])!;

        var isFunction = FunctionTypes.Contains(ExportTable.TypeOf(main));
        var editorOnly = table.FirstOfType("MaterialEditorOnlyData", "MaterialFunctionEditorOnlyData");

        var expressions = table.OfTypePrefix(MaterialExpressions.Prefix).ToList();

        /* Expressions inside a composite belong to the composite's own graph */
        var subgraphOf = expressions.ToDictionary(expression => expression, expression => table.IndexOf(ExportTable.Property(expression, "SubgraphExpression")));
        var composites = expressions.Where(expression => ExportTable.TypeOf(expression) == "MaterialExpressionComposite").ToList();

        var graph = BuildGraph(table, editorTypes, expressions.Where(expression => subgraphOf[expression] < 0), main, editorOnly, !isFunction);

        var document = new GraphDocument();
        var entry = new GraphEntry(table.AssetName, isFunction ? EGraphKind.MaterialFunction : EGraphKind.Material, graph)
        {
            Detail = isFunction ? "Material Function" : "Material"
        };

        foreach (var composite in composites)
        {
            var index = table.IndexOf(composite);
            var name = Text(ExportTable.Property(composite, "SubgraphName")) ?? "Collapsed Nodes";
            var inner = expressions.Where(expression => subgraphOf[expression] == index).ToList();

            entry.Children.Add(new GraphEntry(name, EGraphKind.Collapsed, () => BuildGraph(table, editorTypes, inner, main, editorOnly, false)));
        }

        document.Section(isFunction ? "FUNCTION" : "MATERIAL").Entries.Add(entry);
        document.Initial = entry;

        return document;
    }

    private static GraphData BuildGraph(ExportTable table, TypeMappings? editorTypes, IEnumerable<JObject> expressions, JObject main, JObject? editorOnly, bool withRoot)
    {
        var graph = new GraphData();
        var pending = new Dictionary<int, Pending>();

        /* Named reroutes are drawn in their declaration's colour, so those are found first */
        var declarations = new Dictionary<int, JObject>();

        foreach (var expression in expressions)
        {
            if (ExportTable.TypeOf(expression) == "MaterialExpressionNamedRerouteDeclaration") declarations[table.IndexOf(expression)] = expression;
        }

        foreach (var expression in expressions)
        {
            var type = ExportTable.TypeOf(expression);
            var name = MaterialExpressions.ShortName(type);
            var properties = ExportTable.Properties(expression) ?? new JObject();
            var index = table.IndexOf(expression);

            if (name == "Comment")
            {
                graph.Comments.Add(ReadComment(properties));
                continue;
            }

            var node = new GraphNode
            {
                X = Number(properties["MaterialExpressionEditorX"]),
                Y = Number(properties["MaterialExpressionEditorY"]),
                Kind = Friendly(type),
                ExportIndex = index,
                TitleColor = MaterialExpressions.TitleColor(name),
                Comment = Text(properties["Desc"]),
                ShowCommentBubble = Bool(properties["bCommentBubbleVisible"])
            };

            var item = new Pending { Node = node };
            var inputs = Inputs(name, type, properties, editorTypes);

            bool Connected(string key) => inputs.FirstOrDefault(input => input.Key == key).Value?["Expression"] is JObject;

            /* The caption */
            var functionName = name == "MaterialFunctionCall" ? FunctionCaption(properties) : null;

            if (name == "MaterialFunctionCall") node.ReferencedAsset = ExportTable.PackageOf(properties["MaterialFunction"]);
            var captions = MaterialExpressions.Caption(name, properties, Connected, functionName);

            if (name == "NamedRerouteUsage")
            {
                var declaration = declarations.GetValueOrDefault(table.IndexOf(properties["Declaration"]));
                captions = [Text(ExportTable.Property(declaration, "Name")) ?? "Name"];
            }

            node.Title = captions[0];
            node.Subtitles.AddRange(captions.Skip(1));

            var collapsed = properties["bCollapsed"] is { Type: JTokenType.Boolean } flag ? flag.Value<bool>() : !MaterialExpressions.StartsExpanded(name);

            if (MaterialExpressions.IsShaderInputData(name) && (collapsed || Bool(properties["bHidePreviewWindow"]))) node.Subtitles.Add("Input Data");

            /* Its pins */
            foreach (var input in inputs)
            {
                var pin = node.AddInput(input.Label);
                pin.TypeName = input.Key;

                if (input.Value is JObject value && value["Expression"] is JObject) item.Inputs.Add((pin, value));
            }

            foreach (var output in Outputs(name, properties))
            {
                node.AddOutput(output.Name, output.Mask ?? UnrealColors.MaterialPin);
            }

            /* How it is drawn */
            switch (name)
            {
                case "Reroute":
                    node.Style = ENodeStyle.Knot;
                    break;

                case "NamedRerouteDeclaration":
                case "NamedRerouteUsage":
                {
                    var declaration = name == "NamedRerouteDeclaration" ? expression : declarations.GetValueOrDefault(table.IndexOf(properties["Declaration"]));
                    node.Style = ENodeStyle.Pill;
                    node.TitleColor = LinearColor(ExportTable.Property(declaration, "NodeColor"), UnrealColors.Linear(0.0, 0.0, 0.0));
                    break;
                }
            }

            if (!collapsed && !MaterialExpressions.HidesPreview(name) && !Bool(properties["bHidePreviewWindow"]) && node.Style == ENodeStyle.Default)
            {
                if (name is "Constant3Vector" or "Constant4Vector")
                {
                    node.PreviewKind = EPreviewKind.Color;
                    node.PreviewColor = LinearColor(properties["Constant"], Colors.Black).WithAlpha(1);
                }
                else if (MaterialExpressions.IsTexture(name) && ExportTable.PackageOf(properties["Texture"]) is { } texture)
                {
                    node.PreviewKind = EPreviewKind.Texture;
                    node.PreviewTexture = texture;
                }
                else
                {
                    node.PreviewKind = EPreviewKind.Placeholder;
                }
            }

            graph.Add(node);

            if (index >= 0) pending[index] = item;
        }

        /* The material's own node, which takes the result */
        if (withRoot)
        {
            var root = BuildRoot(table, main, editorOnly, out var rootInputs);
            graph.Add(root);

            foreach (var input in rootInputs) Wire(table, graph, pending, input.Pin, input.Input);
        }

        foreach (var item in pending.Values)
        {
            foreach (var (pin, input) in item.Inputs) Wire(table, graph, pending, pin, input);
        }

        return graph;
    }

    /* Connects an input to the output it reads, the output picked by index the way the editor does */
    private static void Wire(ExportTable table, GraphData graph, Dictionary<int, Pending> pending, GraphPin pin, JToken input)
    {
        var source = table.IndexOf(input["Expression"]);
        if (source < 0 || !pending.TryGetValue(source, out var from)) return;

        var outputs = from.Node.Outputs;
        if (outputs.Count == 0) return;

        var outputIndex = Math.Clamp(Integer(input["OutputIndex"]), 0, outputs.Count - 1);

        graph.Link(outputs[outputIndex], pin);
    }

    private static GraphComment ReadComment(JObject properties) => new()
    {
        Text = Text(properties["Text"]) ?? string.Empty,
        Bounds = new Rect(
            Number(properties["MaterialExpressionEditorX"]),
            Number(properties["MaterialExpressionEditorY"]),
            Math.Max(Number(properties["SizeX"], 128), 32),
            Math.Max(Number(properties["SizeY"], 128), 32)),
        Color = LinearColor(properties["CommentColor"], Colors.White),
        FontSize = Number(properties["FontSize"], 18)
    };

    private static string? FunctionCaption(JObject properties) =>
        ExportTable.NameOf(properties["MaterialFunction"]) is { } function ? function : null;

    public readonly record struct InputSlot(string Key, string Label, JToken? Value);

    /* An expression's inputs in the order the editor lists them */
    private static List<InputSlot> Inputs(string name, string type, JObject properties, TypeMappings? editorTypes)
    {
        var inputs = new List<InputSlot>();

        switch (name)
        {
            case "MaterialFunctionCall":
                if (properties["FunctionInputs"] is JArray functionInputs)
                {
                    for (var at = 0; at < functionInputs.Count; at++)
                    {
                        var input = functionInputs[at]["Input"];
                        inputs.Add(new InputSlot($"FunctionInputs[{at}]", Text(input?["InputName"]) ?? $"Input {at}", input));
                    }
                }

                return inputs;

            case "Custom":
                if (properties["Inputs"] is JArray customInputs)
                {
                    for (var at = 0; at < customInputs.Count; at++)
                    {
                        var input = customInputs[at];
                        inputs.Add(new InputSlot($"Inputs[{at}]", Text(input["InputName"]) ?? string.Empty, input["Input"]));
                    }
                }
                else
                {
                    inputs.Add(new InputSlot("Inputs[0]", "Input", null));
                }

                return inputs;

            case "SetMaterialAttributes":
                if (properties["Inputs"] is JArray setInputs)
                {
                    var types = properties["AttributeSetTypes"] as JArray;

                    for (var at = 0; at < setInputs.Count; at++)
                    {
                        var label = at == 0 ? "MaterialAttributes" : MaterialAttributes.NameOf((string?) types?.ElementAtOrDefault(at - 1)) ?? $"Attribute {at}";
                        inputs.Add(new InputSlot($"Inputs[{at}]", label, setInputs[at]));
                    }
                }

                return inputs;
        }

        var keys = DeclaredInputs(type, editorTypes) ?? MaterialExpressions.KnownInputs.GetValueOrDefault(name)?.ToList();

        if (keys is not null)
        {
            foreach (var key in keys)
            {
                var (property, arrayIndex) = SplitIndex(key);
                if (!MaterialExpressions.IsInputShown(name, property, properties)) continue;

                var label = arrayIndex >= 0 || keys.Contains(property + "[1]")
                    ? MaterialExpressions.ArrayInputLabel(name, property, Math.Max(arrayIndex, 0))
                    : MaterialExpressions.InputLabel(name, property, properties);

                inputs.Add(new InputSlot(key, label, properties[key]));
            }
        }

        /* Whatever else it saved that is an input, which a build without the editor's layout only
         * knows about this way */
        foreach (var property in properties.Properties())
        {
            if (!IsExpressionInput(property.Value) || inputs.Any(input => input.Key == property.Name)) continue;
            if (keys is not null && property.Value["Expression"] is not JObject) continue;

            var (bare, arrayIndex) = SplitIndex(property.Name);
            var label = arrayIndex >= 0 ? MaterialExpressions.ArrayInputLabel(name, bare, arrayIndex) : MaterialExpressions.InputLabel(name, bare, properties);

            inputs.Add(new InputSlot(property.Name, label, property.Value));
        }

        return inputs;
    }

    private static (string Property, int Index) SplitIndex(string key)
    {
        var open = key.IndexOf('[');
        if (open < 0 || !key.EndsWith(']')) return (key, -1);

        return int.TryParse(key.AsSpan(open + 1, key.Length - open - 2), out var index) ? (key[..open], index) : (key, -1);
    }

    private static bool IsExpressionInput(JToken value) =>
        value is JObject input && input.ContainsKey("Expression") && input.ContainsKey("OutputIndex");

    private static readonly Dictionary<string, List<string>?> DeclaredCache = new();

    /* The FExpressionInput properties of an expression class as the editor declares them: the
     * class's own first, then each parent's, which is the order the engine walks them in. Static
     * arrays give one input per element. */
    private static List<string>? DeclaredInputs(string type, TypeMappings? editorTypes)
    {
        if (editorTypes is null) return null;

        lock (DeclaredCache)
        {
            var cacheKey = type + "@" + editorTypes.GetHashCode();
            if (DeclaredCache.TryGetValue(cacheKey, out var cached)) return cached;

            if (!editorTypes.Types.TryGetValue(type, out var structure))
            {
                DeclaredCache[cacheKey] = null;
                return null;
            }

            var keys = new List<string>();

            for (var current = structure; current is not null; current = current.Super.Value)
            {
                var seen = new HashSet<string>();

                foreach (var (_, info) in current.Properties.OrderBy(pair => pair.Key))
                {
                    if (!seen.Add(info.Name) || info.Name.EndsWith("_DEPRECATED", StringComparison.Ordinal)) continue;
                    if (info.MappingType.Type != "StructProperty" || !IsInputStruct(info.MappingType.StructType, editorTypes)) continue;

                    var size = info.ArraySize ?? 1;

                    for (var element = 0; element < size; element++)
                    {
                        keys.Add(element == 0 ? info.Name : $"{info.Name}[{element}]");
                    }
                }

                if (current.Name is "MaterialExpression") break;
            }

            DeclaredCache[cacheKey] = keys;

            return keys;
        }
    }

    private static bool IsInputStruct(string? structType, TypeMappings types)
    {
        for (var depth = 0; structType is not null && depth < 8; depth++)
        {
            if (structType is "ExpressionInput") return true;
            if (structType.EndsWith("MaterialInput", StringComparison.Ordinal) || structType == "MaterialAttributesInput") return true;

            structType = types.Types.TryGetValue(structType, out var structure) ? structure.SuperType : null;
        }

        return false;
    }

    private static IEnumerable<MaterialExpressions.Output> Outputs(string name, JObject properties)
    {
        switch (name)
        {
            case "MaterialFunctionCall":
                if (properties["FunctionOutputs"] is JArray functionOutputs)
                {
                    return functionOutputs.Select(output => new MaterialExpressions.Output(Text(output["Output"]?["OutputName"]) ?? string.Empty)).ToList();
                }

                break;

            case "Custom":
            {
                var outputs = new List<MaterialExpressions.Output> { new(string.Empty) };

                if (properties["AdditionalOutputs"] is JArray additional)
                {
                    outputs.AddRange(additional.Select(output => new MaterialExpressions.Output(Text(output["OutputName"]) ?? string.Empty)));
                }

                return outputs;
            }
        }

        if (properties["Outputs"] is JArray saved && saved.Count > 0)
        {
            var defaults = MaterialExpressions.DefaultOutputs(name);

            return saved.OfType<JObject>().Select((output, at) =>
            {
                var label = Text(output["OutputName"]) ?? string.Empty;
                var mask = MaterialExpressions.MaskColor(output) ?? defaults.ElementAtOrDefault(at)?.Mask;

                return new MaterialExpressions.Output(label, mask);
            }).ToList();
        }

        return MaterialExpressions.DefaultOutputs(name);
    }

    /* The material's own node (UMaterialGraphNode_Root) */
    private static GraphNode BuildRoot(ExportTable table, JObject main, JObject? editorOnly, out List<(GraphPin Pin, JToken Input)> inputs)
    {
        var properties = ExportTable.Properties(main) ?? new JObject();
        var source = ExportTable.Properties(editorOnly) ?? properties;

        /* The material object itself isn't in the editor companion, only its editor-only data, so
         * where the result node sat is usually lost with the cook */
        var root = new GraphNode
        {
            Title = table.AssetName,
            X = Number(properties["EditorX"]),
            Y = Number(properties["EditorY"]),
            TitleColor = UnrealColors.ResultTitle,
            Kind = "Material Result",
            ExportIndex = table.IndexOf(main),
            PlaceAfterInputs = properties["EditorX"] is null && properties["EditorY"] is null
        };

        var setup = new MaterialAttributes.Setup(properties);

        inputs = [];

        foreach (var attribute in MaterialAttributes.RootPins(setup))
        {
            var pin = root.AddInput(attribute.Label);
            pin.IsInactive = !attribute.Active;
            pin.TypeName = attribute.Property;
            pin.Color = attribute.Active ? UnrealColors.MaterialPin : UnrealColors.MaterialInactivePin;

            var value = attribute.ArrayIndex >= 0
                ? (source[attribute.Property] as JArray)?.ElementAtOrDefault(attribute.ArrayIndex) ?? source[$"{attribute.Property}[{attribute.ArrayIndex}]"]
                : source[attribute.Property];

            if (value is JObject input && input["Expression"] is JObject) inputs.Add((pin, input));
        }

        return root;
    }
}
