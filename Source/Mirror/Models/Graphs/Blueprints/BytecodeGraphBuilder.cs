using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Avalonia.Media;

using Newtonsoft.Json.Linq;

using Mirror.Models.Graphs.EdGraphs;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Blueprints;

/* Turns one compiled blueprint function back into the graph it was compiled from.
 *
 * The compiler writes a graph out as statements, one per node that runs: a call, a set, a branch,
 * a sequence. Pure nodes don't run on their own; they become the expressions those statements take,
 * or are evaluated once into a temporary ("CallFunc_X_ReturnValue", "K2Node_DynamicCast_AsY") that
 * later statements read. So each statement is a node chained to the statement that runs after it,
 * jumps are the wires between chains, each expression is the tree of pure nodes feeding a pin, and a
 * temporary is the wire from the node that wrote it to every node that reads it.
 *
 * Some nodes compile to more than one statement and are put back together from the pattern they
 * leave: a cast (assign, test, jump), a sequence (one push per extra output), a latent call (its
 * resume point is in the LatentActionInfo it is passed). Macros are inlined by the compiler, so they
 * come back expanded into the nodes they were made of. */
internal sealed class BytecodeGraphBuilder
{
    private const int MaxNodes = 5000;

    private static readonly Color UnknownType = Color.FromRgb(0x9A, 0x9A, 0xA3);

    private abstract record Value;
    private sealed record PinValue(GraphPin Pin) : Value;
    private sealed record LiteralValue(string Text, Color? Color, string? Type) : Value;

    private readonly ExportTable table;
    private readonly BlueprintFunctions functions;
    private readonly GraphData graph;

    private readonly Dictionary<string, Value> produced = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> userLocals = new(StringComparer.OrdinalIgnoreCase);

    private List<JObject> statements = [];
    private Dictionary<int, int> statementAt = new();
    private GraphNode?[] execNodes = [];
    private bool[] consumed = [];
    private readonly List<(GraphPin Pin, int Index, bool IsOffset)> execLinks = [];

    private GraphNode? returnNode;
    private readonly Dictionary<string, GraphPin> returnPins = new(StringComparer.OrdinalIgnoreCase);

    private bool isUbergraph;

    public bool HitNodeLimit { get; private set; }

    public BytecodeGraphBuilder(ExportTable table, BlueprintFunctions functions, GraphData graph)
    {
        this.table = table;
        this.functions = functions;
        this.graph = graph;
    }

    /* The values an event hands its graph, by the persistent frame variable they are copied into */
    public void Provide(string variable, GraphPin pin) => produced[variable] = new PinValue(pin);

    /* An event graph: every event's chain starts at its entry point in the one ubergraph function */
    public void BuildUbergraph(JObject function, IEnumerable<(GraphPin ExecOut, int EntryOffset)> entries)
    {
        isUbergraph = true;

        Load(function);
        Walk();

        foreach (var (execOut, entry) in entries) execLinks.Add((execOut, entry, true));

        Resolve();
    }

    /* A function graph, from its entry node to its return node */
    public void BuildFunction(JObject function, string displayName, bool isConstructionScript = false)
    {
        Load(function);

        var signature = BlueprintFunctions.Signature(function);

        var entry = graph.Add(new GraphNode
        {
            Title = isConstructionScript ? "Construction Script" : displayName,
            TitleColor = UnrealColors.FunctionTerminatorTitle,
            Kind = "Function Entry",
            Glyph = "ƒ",
            ExportIndex = table.IndexOf(function)
        });

        var execOut = entry.AddOutput(string.Empty, UnrealColors.Exec, EPinShape.Exec);

        foreach (var parameter in signature.Where(parameter => !parameter.IsOutput))
        {
            var pin = entry.AddOutput(Friendly(parameter.Name));
            Style(pin, parameter.Property);
            produced[parameter.Name] = new PinValue(pin);
        }

        var outputs = signature.Where(parameter => parameter.IsOutput).ToList();

        if (outputs.Count > 0)
        {
            returnNode = graph.Add(new GraphNode
            {
                Title = "Return Node",
                TitleColor = UnrealColors.FunctionTerminatorTitle,
                Kind = "Function Result"
            });

            returnNode.AddInput(string.Empty, UnrealColors.Exec, EPinShape.Exec);

            foreach (var parameter in outputs)
            {
                var pin = returnNode.AddInput(parameter.Name == "ReturnValue" ? "Return Value" : Friendly(parameter.Name));
                Style(pin, parameter.Property);
                returnPins[parameter.Name] = pin;
            }
        }

        /* Locals the user declared, which are read and set like any variable rather than wired */
        foreach (var property in (function["ChildProperties"] as JArray ?? []).OfType<JObject>())
        {
            var flags = (string?) property["PropertyFlags"] ?? string.Empty;
            var name = (string?) property["Name"] ?? string.Empty;

            if (!flags.Contains("Parm") && !IsTemporary(name)) userLocals.Add(name);
        }

        Walk();

        execLinks.Add((execOut, 0, false));

        Resolve();
    }

    private void Load(JObject function)
    {
        statements = (function["ScriptBytecode"] as JArray ?? []).OfType<JObject>().ToList();
        statementAt = new Dictionary<int, int>();

        for (var at = 0; at < statements.Count; at++)
        {
            statementAt.TryAdd(Integer(statements[at]["StatementIndex"], -1), at);
        }

        execNodes = new GraphNode?[statements.Count];
        consumed = new bool[statements.Count];
    }

    /* The statement a code offset lands on, or the first after it */
    private int IndexOfOffset(int offset)
    {
        if (statementAt.TryGetValue(offset, out var at)) return at;

        for (var index = 0; index < statements.Count; index++)
        {
            if (Integer(statements[index]["StatementIndex"]) >= offset) return index;
        }

        return statements.Count;
    }

    private static bool IsTemporary(string name) =>
        name.StartsWith("CallFunc_", StringComparison.Ordinal) || name.StartsWith("K2Node_", StringComparison.Ordinal)
        || name.StartsWith("Temp_", StringComparison.Ordinal) || name.EndsWith("_ReturnValue", StringComparison.Ordinal);

    /* Statements ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private void Walk()
    {
        for (var at = 0; at < statements.Count; at++)
        {
            if (consumed[at]) continue;

            if (graph.Nodes.Count > MaxNodes)
            {
                HitNodeLimit = true;
                return;
            }

            var statement = statements[at];
            var token = Bytecode.Token(statement);

            switch (token)
            {
                case "EX_LetValueOnPersistentFrame":
                {
                    if (Bytecode.VariableName(statement["DestinationProperty"]) is { } name && Evaluate(statement["AssignmentExpression"] as JObject) is { } value)
                    {
                        produced[name] = value;
                    }

                    break;
                }

                case var _ when Bytecode.IsAssignment(token):
                    Assignment(at, statement);
                    break;

                case "EX_JumpIfNot":
                    Branch(at, statement);
                    break;

                case "EX_PushExecutionFlow":
                    Sequence(at);
                    break;

                case "EX_PopExecutionFlowIfNot":
                {
                    var condition = statement["BooleanExpression"] as JObject;

                    /* A gate that is always open is how some macros pad their flow; it is no node */
                    if (Bytecode.Token(condition) == "EX_True") break;

                    var node = ExecNode(at, "Branch", UnrealColors.ExecBranchTitle, "Flow Control");
                    Connect(node.AddInput("Condition", UnrealColors.Boolean), Evaluate(condition));
                    execLinks.Add((node.AddOutput("True", UnrealColors.Exec, EPinShape.Exec), at + 1, false));
                    break;
                }

                case "EX_AddMulticastDelegate":
                case "EX_RemoveMulticastDelegate":
                case "EX_ClearMulticastDelegate":
                    DelegateBinding(at, statement, token);
                    break;

                case "EX_BindDelegate":
                {
                    var delegateName = Bytecode.VariableName(statement["Delegate"]?["Variable"]);
                    var node = graph.Add(new GraphNode
                    {
                        Title = "Create Event",
                        Kind = "Create Delegate",
                        TitleColor = UnrealColors.Delegate
                    });

                    node.Subtitles.Add((string?) statement["FunctionName"] ?? "Function");
                    Connect(node.AddInput("Object", UnrealColors.Object), Evaluate(statement["ObjectTerm"] as JObject));

                    var output = node.AddOutput("Event", UnrealColors.Delegate, EPinShape.Delegate);
                    if (delegateName is not null) produced[delegateName] = new PinValue(output);
                    break;
                }

                case var _ when Bytecode.IsCall(token) || Bytecode.IsContext(token):
                    CallStatement(at, statement);
                    break;

                /* Flow that isn't a node: jumps, returns, the ubergraph's dispatch, markers */
                default:
                    break;
            }
        }
    }

    private GraphNode ExecNode(int at, string title, Color? color, string kind)
    {
        var node = graph.Add(new GraphNode { Title = title, TitleColor = color, Kind = kind });
        node.AddInput(string.Empty, UnrealColors.Exec, EPinShape.Exec);

        execNodes[at] = node;

        return node;
    }

    private void Then(GraphNode node, int at, string label = "") =>
        execLinks.Add((node.AddOutput(label, UnrealColors.Exec, EPinShape.Exec), at + 1, false));

    private void Assignment(int at, JObject statement)
    {
        var destination = statement["Variable"] as JObject;
        var expression = statement["Expression"] as JObject;
        var destinationToken = Bytecode.Token(destination);
        var name = Bytecode.VariableName(destination?["Variable"]) ?? Bytecode.VariableName(destination?["ContextExpression"]?["Variable"]);

        if (name is null || expression is null) return;

        var expressionToken = Bytecode.Token(expression);

        /* An output of the function being built goes to its return node */
        if (destinationToken == "EX_LocalOutVariable" && returnPins.TryGetValue(name, out var returnPin))
        {
            Connect(returnPin, Evaluate(expression));
            return;
        }

        var isTemporary = destinationToken is "EX_LocalVariable" or "EX_LocalOutVariable" && (isUbergraph || IsTemporary(name)) && !userLocals.Contains(name);

        if (isTemporary)
        {
            /* A cast: the result, whether it worked, and the jump on that */
            if (expressionToken is "EX_DynamicCast" or "EX_MetaCast" or "EX_ObjToInterfaceCast" or "EX_CrossInterfaceCast" or "EX_InterfaceToObjCast"
                && (name.StartsWith("K2Node_DynamicCast_As", StringComparison.Ordinal) || name.StartsWith("K2Node_ClassDynamicCast_As", StringComparison.Ordinal)))
            {
                if (CastStatement(at, destination!, expression)) return;
            }

            /* A call that runs, whose result is kept for later */
            if (IsImpureCall(expression))
            {
                var call = CallStatement(at, expression);
                if (call?.Outputs.FirstOrDefault(pin => pin.Name == "Return Value") is { } result)
                {
                    Style(result, Bytecode.VariableProperty(destination?["Variable"]));
                    produced[name] = new PinValue(result);
                }

                return;
            }

            if (Evaluate(expression, Bytecode.VariableProperty(destination?["Variable"])) is { } value) produced[name] = value;

            return;
        }

        /* A variable set: the node that runs and passes the value on */
        var property = Bytecode.VariableProperty(destination?["Variable"]) ?? Bytecode.VariableProperty(destination?["ContextExpression"]?["Variable"]);
        var node = ExecNode(at, "SET", null, "Set Variable");

        node.Subtitles.Add(Friendly(name));

        if (Bytecode.IsContext(destinationToken))
        {
            Connect(node.AddInput("Target", UnrealColors.Object), Evaluate(destination?["ObjectExpression"] as JObject));
        }

        var input = node.AddInput(Friendly(name));
        Style(input, property);
        Connect(input, Evaluate(expression, property));

        Then(node, at);

        var passThrough = node.AddOutput(string.Empty);
        Style(passThrough, property);
    }

    /* The compiler's cast: As = Cast(Object); bSuccess = (bool) As; if (!bSuccess) goto Failed */
    private bool CastStatement(int at, JObject destination, JObject expression)
    {
        var successAt = at + 1;
        var jumpAt = at + 2;

        if (jumpAt >= statements.Count) return false;

        var success = statements[successAt];
        var jump = statements[jumpAt];

        var successName = Bytecode.VariableName(success["Variable"]?["Variable"]);
        var jumpName = Bytecode.VariableName(jump["BooleanExpression"]?["Variable"]);

        if (!Bytecode.IsAssignment(Bytecode.Token(success)) || Bytecode.Token(jump) != "EX_JumpIfNot"
            || successName is null || !string.Equals(successName, jumpName, StringComparison.OrdinalIgnoreCase)) return false;

        var target = ExportTable.NameOf(expression["InterfaceClass"]) ?? ExportTable.NameOf(expression["ClassPtr"]) ?? "Object";
        var node = ExecNode(at, $"Cast To {BlueprintNames.Class(target)}", UnrealColors.Linear(0.0, 0.4, 0.6), "Dynamic Cast");

        Connect(node.AddInput("Object", UnrealColors.Object), Evaluate(expression["Target"] as JObject));

        execLinks.Add((node.AddOutput(string.Empty, UnrealColors.Exec, EPinShape.Exec), jumpAt + 1, false));
        execLinks.Add((node.AddOutput("Cast Failed", UnrealColors.Exec, EPinShape.Exec), IndexOfOffset(Integer(jump["CodeOffset"])), false));

        var result = node.AddOutput($"As {Friendly(BlueprintNames.Class(target))}");
        Style(result, Bytecode.VariableProperty(destination["Variable"]));

        if (Bytecode.VariableName(destination["Variable"]) is { } asName) produced[asName] = new PinValue(result);

        consumed[successAt] = true;
        consumed[jumpAt] = true;

        return true;
    }

    private void Branch(int at, JObject statement)
    {
        var node = ExecNode(at, "Branch", UnrealColors.ExecBranchTitle, "Flow Control");

        Connect(node.AddInput("Condition", UnrealColors.Boolean), Evaluate(statement["BooleanExpression"] as JObject));

        execLinks.Add((node.AddOutput("True", UnrealColors.Exec, EPinShape.Exec), at + 1, false));
        execLinks.Add((node.AddOutput("False", UnrealColors.Exec, EPinShape.Exec), IndexOfOffset(Integer(statement["CodeOffset"])), false));
    }

    /* Consecutive pushes are a sequence: the code after them is its first output, and each pushed
     * address is resumed in turn, the last pushed first */
    private void Sequence(int at)
    {
        var pushes = new List<int>();

        for (var index = at; index < statements.Count && Bytecode.Token(statements[index]) == "EX_PushExecutionFlow"; index++)
        {
            pushes.Add(Integer(statements[index]["PushingAddress"]));
            if (index > at) consumed[index] = true;
        }

        var node = ExecNode(at, "Sequence", UnrealColors.ExecSequenceTitle, "Flow Control");

        execLinks.Add((node.AddOutput("Then 0", UnrealColors.Exec, EPinShape.Exec), at + pushes.Count, false));

        for (var output = 0; output < pushes.Count; output++)
        {
            var address = pushes[pushes.Count - 1 - output];
            execLinks.Add((node.AddOutput($"Then {output + 1}", UnrealColors.Exec, EPinShape.Exec), IndexOfOffset(address), false));
        }
    }

    private void DelegateBinding(int at, JObject statement, string token)
    {
        var target = statement["MulticastDelegate"] as JObject ?? statement["Delegate"] as JObject;
        var delegateName = Bytecode.VariableName(target?["ContextExpression"]?["Variable"]) ?? Bytecode.VariableName(target?["Variable"]) ?? "Delegate";

        var title = token switch
        {
            "EX_AddMulticastDelegate" => $"Bind Event to {Friendly(delegateName)}",
            "EX_RemoveMulticastDelegate" => $"Unbind Event from {Friendly(delegateName)}",
            _ => $"Unbind all Events from {Friendly(delegateName)}"
        };

        var node = ExecNode(at, title, UnrealColors.FunctionCallTitle, "Delegate");

        if (Bytecode.IsContext(Bytecode.Token(target)))
        {
            Connect(node.AddInput("Target", UnrealColors.Object), Evaluate(target?["ObjectExpression"] as JObject));
        }

        if (token != "EX_ClearMulticastDelegate")
        {
            Connect(node.AddInput("Event", UnrealColors.Delegate, EPinShape.Delegate), Evaluate(statement["Delegate"] as JObject));
        }

        Then(node, at);
    }

    private bool IsImpureCall(JObject expression)
    {
        var token = Bytecode.Token(expression);
        var call = Bytecode.IsContext(token) ? expression["ContextExpression"] as JObject : expression;
        var callToken = Bytecode.Token(call);

        if (!Bytecode.IsCall(callToken) || callToken == "EX_CallMath") return false;

        var (name, _) = Bytecode.Function(call!);

        return !functions.IsPure(name);
    }

    /* A call that runs as a statement */
    private GraphNode? CallStatement(int at, JObject statement)
    {
        var token = Bytecode.Token(statement);
        JObject? target = null;
        var call = statement;

        if (Bytecode.IsContext(token))
        {
            target = statement["ObjectExpression"] as JObject;
            call = statement["ContextExpression"] as JObject ?? statement;
        }

        if (!Bytecode.IsCall(Bytecode.Token(call))) return null;

        var (name, _) = Bytecode.Function(call);

        /* The ubergraph is entered from the event stubs, never drawn as a call */
        if (name.StartsWith("ExecuteUbergraph_", StringComparison.Ordinal)) return null;

        var node = Call(call, target, impure: true, out var linkage);
        execNodes[at] = node;

        if (linkage is { } resume)
        {
            /* A latent call resumes where its LatentActionInfo says, which is what "Completed" leads to */
            execLinks.Add((node.AddOutput("Completed", UnrealColors.Exec, EPinShape.Exec), IndexOfOffset(resume), false));
        }
        else
        {
            Then(node, at);
        }

        return node;
    }

    /* Calls ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private GraphNode Call(JObject call, JObject? targetExpression, bool impure, out int? latentLinkage)
    {
        latentLinkage = null;

        var token = Bytecode.Token(call);
        var (name, owner) = Bytecode.Function(call);
        var parameters = (call["Parameters"] as JArray ?? []).OfType<JObject>().ToList();

        var isMulticast = token == "EX_CallMulticastDelegate";
        var signature = functions.SignatureOf(name);
        var native = signature is null ? NativeFunctions.For(name) : null;

        var targetIsLibrary = targetExpression is not null && Bytecode.Token(targetExpression) == "EX_ObjectConst"
                              && Bytecode.Literal(targetExpression)?.StartsWith("Default__", StringComparison.Ordinal) == true;
        var isStatic = token == "EX_CallMath" || targetIsLibrary || owner is not null
                       && (owner.EndsWith("Library", StringComparison.Ordinal) || owner.EndsWith("Statics", StringComparison.Ordinal) || owner.Contains("FunctionLibrary"));

        var symbol = NativeFunctions.Operator(name);
        var isConversion = NativeFunctions.IsConversion(name);

        var node = graph.Add(new GraphNode
        {
            Kind = owner is null ? $"Function {name}" : $"{BlueprintNames.Class(owner)} · {name}",
            ExportIndex = functions.IndexOf(name)
        });

        /* The parent's version of a function this blueprint overrides */
        var isParentCall = owner is not null && functions.Find(name) is not null
                           && !string.Equals(BlueprintNames.Class(owner), table.AssetName, StringComparison.OrdinalIgnoreCase)
                           && !owner.Contains(':');

        if (isParentCall)
        {
            node.Title = "Parent: " + BlueprintNames.Event(name);
            node.TitleColor = UnrealColors.ParentFunctionCallTitle;
            node.Glyph = "ƒ";
            isStatic = true;
        }
        else if (isMulticast)
        {
            node.Title = $"Call {Friendly(Bytecode.VariableName(call["Delegate"]?["Variable"]) ?? (string?) call["FunctionName"] ?? name)}";
            node.TitleColor = UnrealColors.Delegate;
        }
        else if (symbol is not null && !impure)
        {
            node.Title = symbol;
            node.Style = ENodeStyle.Compact;
        }
        else if (isConversion && !impure)
        {
            node.Title = "•";
            node.Style = ENodeStyle.Compact;
        }
        else
        {
            node.Title = BlueprintNames.Function(name);
            node.TitleColor = impure ? UnrealColors.FunctionCallTitle : UnrealColors.PureFunctionCallTitle;
            node.Glyph = "ƒ";

            if (owner is not null && !isStatic && !string.Equals(BlueprintNames.Class(owner), table.AssetName, StringComparison.OrdinalIgnoreCase))
            {
                node.Subtitles.Add($"Target is {Friendly(BlueprintNames.Class(owner))}");
            }
        }

        if (impure) node.AddInput(string.Empty, UnrealColors.Exec, EPinShape.Exec);

        /* Target: what a member function is called on, self unless something else is wired */
        if (!isStatic && !isMulticast && node.Style != ENodeStyle.Compact)
        {
            var targetPin = node.AddInput("Target", UnrealColors.Object);
            Connect(targetPin, targetExpression is null ? new LiteralValue("self", UnrealColors.Object, "Object") : Evaluate(targetExpression));
        }

        var outputPrefix = $"CallFunc_{name}_";

        for (var at = 0; at < parameters.Count; at++)
        {
            var argument = parameters[at];
            var argumentToken = Bytecode.Token(argument);
            var parameterName = signature?.ElementAtOrDefault(at).Name ?? native?.ElementAtOrDefault(at);
            var parameterIsOutput = signature?.ElementAtOrDefault(at).IsOutput == true;

            /* A latent call's bookkeeping, which says where it resumes */
            if (argumentToken == "EX_StructConst" && ExportTable.NameOf(argument["Struct"]) == "LatentActionInfo")
            {
                var linkage = (argument["Properties"] as JArray)?.OfType<JObject>().FirstOrDefault();
                if (linkage is not null) latentLinkage = Integer(linkage["Value"]);

                node.Glyph = "◷";
                continue;
            }

            /* An out parameter is written into a temporary named after it */
            var variableName = Bytecode.IsVariable(argumentToken) ? Bytecode.VariableName(argument["Variable"]) : null;

            if (variableName is not null && (parameterIsOutput || variableName.StartsWith(outputPrefix, StringComparison.Ordinal) && argumentToken is "EX_LocalVariable" or "EX_LocalOutVariable"))
            {
                var label = parameterName ?? Regex.Replace(variableName[Math.Min(outputPrefix.Length, variableName.Length)..], @"_\d+$", "");
                var output = node.AddOutput(node.Style == ENodeStyle.Compact ? string.Empty : Friendly(label));
                Style(output, Bytecode.VariableProperty(argument["Variable"]));
                produced[variableName] = new PinValue(output);
                continue;
            }

            if (parameterName is not null && NativeFunctions.IsHidden(parameterName)) continue;

            /* A static function's first argument of self is its world context, which the editor hides */
            if (isStatic && at == 0 && parameterName is null && argumentToken == "EX_Self") continue;

            var input = node.AddInput(node.Style == ENodeStyle.Compact ? string.Empty : Friendly(parameterName ?? string.Empty));
            Connect(input, Evaluate(argument));
        }

        if (impure)
        {
            /* The result is only made a pin once something reads it, so a statement call gets it here */
            node.AddOutput("Return Value", UnknownType).IsHidden = true;
        }

        return node;
    }

    /* Expressions ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private Value? Evaluate(JObject? expression, JObject? resultProperty = null)
    {
        if (expression is null || graph.Nodes.Count > MaxNodes) return null;

        var token = Bytecode.Token(expression);

        if (Bytecode.Literal(expression) is { } literal)
        {
            var style = Bytecode.LiteralStyle(token);
            return new LiteralValue(literal, style?.Color, style?.Type);
        }

        switch (token)
        {
            case var _ when Bytecode.IsVariable(token):
            {
                var name = Bytecode.VariableName(expression["Variable"]) ?? "Variable";

                if (produced.TryGetValue(name, out var known)) return known;

                return new PinValue(Getter(name, Bytecode.VariableProperty(expression["Variable"]), null));
            }

            case var _ when Bytecode.IsContext(token):
            {
                var objectExpression = expression["ObjectExpression"] as JObject;
                var context = expression["ContextExpression"] as JObject;
                var contextToken = Bytecode.Token(context);

                if (Bytecode.IsCall(contextToken)) return PureCall(context!, objectExpression, resultProperty);

                if (Bytecode.IsVariable(contextToken))
                {
                    var name = Bytecode.VariableName(context!["Variable"]) ?? "Variable";
                    return new PinValue(Getter(name, Bytecode.VariableProperty(context["Variable"]), objectExpression));
                }

                return Evaluate(context, resultProperty);
            }

            case var _ when Bytecode.IsCall(token):
                return PureCall(expression, null, resultProperty);

            case "EX_DynamicCast" or "EX_MetaCast" or "EX_ObjToInterfaceCast" or "EX_CrossInterfaceCast" or "EX_InterfaceToObjCast":
            {
                var target = ExportTable.NameOf(expression["InterfaceClass"]) ?? ExportTable.NameOf(expression["ClassPtr"]) ?? "Object";
                var node = graph.Add(new GraphNode
                {
                    Title = $"Cast To {BlueprintNames.Class(target)}",
                    TitleColor = UnrealColors.Linear(0.0, 0.4, 0.6),
                    Kind = "Pure Cast"
                });

                Connect(node.AddInput("Object", UnrealColors.Object), Evaluate(expression["Target"] as JObject));

                var result = node.AddOutput($"As {Friendly(BlueprintNames.Class(target))}");
                Style(result, resultProperty);
                result.Color = resultProperty is null ? UnrealColors.Object : result.Color;

                return new PinValue(result);
            }

            /* Implicit conversions (float to double, object to bool) aren't nodes in the editor */
            case "EX_Cast" or "EX_PrimitiveCast":
                return Evaluate(expression["Target"] as JObject, resultProperty);

            case "EX_InterfaceContext":
                return Evaluate(expression["InterfaceValue"] as JObject, resultProperty);

            case "EX_StructMemberContext":
            {
                var member = Bytecode.VariableName(expression["Property"]) ?? "Member";
                var node = graph.Add(new GraphNode { Title = member, Style = ENodeStyle.Variable, Kind = "Struct Member" });

                Connect(node.AddInput(string.Empty, UnrealColors.Struct), Evaluate(expression["StructExpression"] as JObject));

                var output = node.AddOutput(Friendly(member));
                Style(output, Bytecode.VariableProperty(expression["Property"]) ?? resultProperty);

                return new PinValue(output);
            }

            case "EX_ArrayGetByRef":
            {
                var node = graph.Add(new GraphNode { Title = "GET", Style = ENodeStyle.Compact, Kind = "Array Get (a ref)" });

                Connect(node.AddInput(string.Empty, UnknownType, EPinShape.Array), Evaluate(expression["ArrayVariable"] as JObject));
                Connect(node.AddInput(string.Empty, UnrealColors.Int), Evaluate(expression["ArrayIndex"] as JObject));

                var output = node.AddOutput(string.Empty);
                Style(output, resultProperty);

                return new PinValue(output);
            }

            case "EX_SwitchValue":
            {
                var node = graph.Add(new GraphNode { Title = "Select", TitleColor = UnrealColors.PureFunctionCallTitle, Kind = "Select" });

                foreach (var option in (expression["Cases"] as JArray ?? []).OfType<JObject>())
                {
                    var label = option["CaseIndexValueTerm"] is JObject index ? Bytecode.Literal(index) ?? "Option" : "Option";
                    Connect(node.AddInput(Friendly(label)), Evaluate(option["CaseTerm"] as JObject));
                }

                Connect(node.AddInput("Default"), Evaluate(expression["DefaultTerm"] as JObject));
                Connect(node.AddInput("Index", UnrealColors.Int), Evaluate(expression["IndexTerm"] as JObject));

                var output = node.AddOutput("Return Value");
                Style(output, resultProperty);

                return new PinValue(output);
            }

            case "EX_InstanceDelegate":
                return new LiteralValue((string?) expression["FunctionName"] ?? "Event", UnrealColors.Delegate, "Delegate");
        }

        return new LiteralValue(Friendly(token.Replace("EX_", "")), null, null);
    }

    private Value PureCall(JObject call, JObject? target, JObject? resultProperty)
    {
        var node = Call(call, target, impure: false, out _);

        var output = node.AddOutput(node.Style == ENodeStyle.Compact ? string.Empty : "Return Value");
        Style(output, resultProperty);

        return new PinValue(output);
    }

    /* A variable read: a getter node, with a target when it reads another object's variable */
    private GraphPin Getter(string name, JObject? property, JObject? target)
    {
        var node = graph.Add(new GraphNode { Title = Friendly(name), Style = ENodeStyle.Variable, Kind = "Get Variable" });

        if (target is not null && Bytecode.Token(target) != "EX_Self")
        {
            Connect(node.AddInput("Target", UnrealColors.Object), Evaluate(target));
        }

        var output = node.AddOutput(Friendly(name));
        Style(output, property);

        return output;
    }

    /* Wires ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private void Connect(GraphPin input, Value? value)
    {
        switch (value)
        {
            case PinValue { Pin: var output }:
                output.IsHidden = false;

                /* An input whose type wasn't known takes the type of what is wired into it */
                if (input.Color == UnknownType || input.Color == Colors.White && input.Shape == EPinShape.Circle)
                {
                    input.Color = output.Color;
                    input.Shape = output.Shape == EPinShape.Exec ? EPinShape.Circle : output.Shape;
                    input.TypeName ??= output.TypeName;
                }

                graph.Link(output, input);
                break;

            case LiteralValue literal:
                input.DefaultValue = literal.Text.Length > 32 ? literal.Text[..31] + "…" : literal.Text;

                if (input.Color == Colors.White || input.Color == UnknownType)
                {
                    input.Color = literal.Color ?? UnknownType;
                    input.TypeName ??= literal.Type;
                }

                break;
        }
    }

    private static void Style(GraphPin pin, JObject? property)
    {
        if (property is null)
        {
            if (pin.Color == Colors.White) pin.Color = UnknownType;
            return;
        }

        var (color, shape, type) = Bytecode.PinStyle(property);

        pin.Color = color;
        pin.Shape = shape;
        pin.TypeName = type;
    }

    /* Each exec output to the first node that runs from where it leads, through jumps and past the
     * statements that only computed temporaries */
    private void Resolve()
    {
        foreach (var (pin, start, isOffset) in execLinks)
        {
            var at = isOffset ? IndexOfOffset(start) : start;
            var target = FirstRunning(at);

            if (target is not null) graph.Link(pin, target);
        }
    }

    private GraphPin? FirstRunning(int at)
    {
        var visited = new HashSet<int>();

        while (at >= 0 && at < statements.Count && visited.Add(at))
        {
            if (execNodes[at] is { } node) return node.Inputs.FirstOrDefault(pin => pin.Shape == EPinShape.Exec);

            var statement = statements[at];

            switch (Bytecode.Token(statement))
            {
                case "EX_Jump":
                    at = IndexOfOffset(Integer(statement["CodeOffset"]));
                    continue;

                case "EX_Return":
                    return returnNode?.Inputs.FirstOrDefault();

                case "EX_EndOfScript":
                case "EX_PopExecutionFlow":
                    return null;
            }

            at++;
        }

        return null;
    }
}
