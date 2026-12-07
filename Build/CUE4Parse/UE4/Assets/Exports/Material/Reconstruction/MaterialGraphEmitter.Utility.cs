// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* The engine's utility functions that only split or join channels (Make Float 2/3/4 and Break Out Float
 * 2/3/4 Components) compile to no arithmetic at all, so there is nothing in a shader to find them by.
 * The material still lists every function it calls, so where it lists them the masks and appends the
 * graph was built with are put back as those calls: an append of as many scalars as a Make Float takes,
 * and single-channel masks of one value, as a Break Out of it. */
public sealed partial class MaterialGraphEmitter
{
    private readonly Dictionary<(string Node, int Output), int> _widths = new();

    private static readonly Regex UtilityFunction = new(@"^(MakeFloat|BreakOutFloat)([234])(Components)?$", RegexOptions.Compiled);
    private static readonly string[] Channels = ["R", "G", "B", "A"];

    private void RestoreUtilityFunctions(JObject pins, List<string> roots)
    {
        if (_functions == null) return;
        var listed = ListedFunctions();

        /* The list has the functions called inside other functions too; a utility one any of the others
         * calls is taken to be theirs, not the material's */
        var nested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in listed.Keys.Where(p => !UtilityFunction.IsMatch(p[(p.LastIndexOf('/') + 1)..])))
            CollectCalls(path, nested, 0);

        var found = new List<(MaterialFunctionGraph Graph, bool Make, int Width, int Remaining)>();
        foreach (var (path, count) in listed)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (nested.Contains(path) || UtilityFunction.Match(name) is not { Success: true } match || !_functions.Covers(path)) continue;
            if (_functions.Graph(path) is not { } graph) continue;

            var remaining = count - _expressions.Count(e => e.Type == "MaterialExpressionMaterialFunctionCall"
                && MaterialFunctionLibrary.PackagePath(((string?) e.Properties["MaterialFunction"]?["ObjectPath"] ?? "").Split('.')[0]).Equals(graph.Path, StringComparison.OrdinalIgnoreCase));
            if (remaining > 0) found.Add((graph, match.Groups[1].Value == "MakeFloat", match.Groups[2].Value[0] - '0', remaining));
        }

        /* Break outs first, so a Make Float of their channels finds them as the scalars they are */
        foreach (var f in found.Where(f => !f.Make)) RestoreBreakOuts(f.Graph, f.Width, f.Remaining, pins, roots);
        foreach (var f in found.Where(f => f.Make)) RestoreMakes(f.Graph, f.Width, f.Remaining, pins, roots);
    }

    private void CollectCalls(string path, HashSet<string> calls, int depth)
    {
        if (depth > 8 || _functions?.Graph(path) is not { } graph) return;
        foreach (var (name, type) in graph.Types)
        {
            if (type != "MaterialFunctionCall" || (string?) graph.Properties[name]["MaterialFunction"]?["ObjectPath"] is not { } callee) continue;
            var calleePath = MaterialFunctionLibrary.PackagePath(callee.Split('.')[0]);
            if (calls.Add(calleePath)) CollectCalls(calleePath, calls, depth + 1);
        }
    }

    private void RestoreMakes(MaterialFunctionGraph graph, int width, int remaining, JObject pins, List<string> roots)
    {
        if (graph.Inputs.Count != width || graph.Outputs.Count != 1) return;
        var consumers = Consumers();

        foreach (var top in _expressions.Where(e => e.Type == "MaterialExpressionAppendVector").ToList())
        {
            if (remaining == 0) return;
            /* The top of a chain: an append feeding only another append is part of that one */
            if (consumers.TryGetValue(top.Name, out var users) && users.Count == 1 && users[0].Type == "MaterialExpressionAppendVector") continue;

            var parts = new List<JObject>();
            var inner = new List<Expression>();
            if (!Flatten(top, parts, inner, consumers) || parts.Count != width || parts.Any(p => ReferenceWidth(p) != 1)) continue;

            var call = UtilityCall(graph);
            var inputs = (JArray) call.Properties["FunctionInputs"]!;
            for (var i = 0; i < width; i++)
            {
                inputs[i]["Input"] = parts[i].DeepClone();
                call.Inputs.Add(ReferencedName(parts[i])!);
            }
            Rewire(top.Name, call, 0, pins, roots);
            remaining--;
        }
    }

    private bool Flatten(Expression append, List<JObject> parts, List<Expression> inner, Dictionary<string, List<Expression>> consumers)
    {
        foreach (var pin in new[] { "A", "B" })
        {
            if (append.Properties[pin] is not JObject input || ReferencedName(input) is not { } name) return false;
            var source = _byName[name];
            if (source.Type == "MaterialExpressionAppendVector" && input["Mask"] == null
                && consumers.TryGetValue(name, out var users) && users.Count == 1)
            {
                inner.Add(source);
                if (!Flatten(source, parts, inner, consumers)) return false;
            }
            else parts.Add(input);
        }
        return true;
    }

    private void RestoreBreakOuts(MaterialFunctionGraph graph, int width, int remaining, JObject pins, List<string> roots)
    {
        if (graph.Inputs.Count != 1 || graph.Outputs.Count != width) return;

        /* Single-channel masks, grouped by what they mask; the values with the most channels read first */
        var groups = _expressions
            .Where(e => e.Type == "MaterialExpressionComponentMask")
            .Select(e => (Mask: e, Channel: Array.FindIndex(Channels, c => (bool?) e.Properties[c] == true), Input: e.Properties["Input"] as JObject))
            .Where(m => m.Input != null && ReferencedName(m.Input) != null && m.Channel >= 0 && m.Channel < width
                && Channels.Count(c => (bool?) m.Mask.Properties[c] == true) == 1
                /* What a Break Out of this width is for: a value at least that wide */
                && ReferenceWidth(m.Input) >= width)
            .GroupBy(m => m.Input!.ToString(Newtonsoft.Json.Formatting.None))
            .OrderByDescending(g => g.Select(m => m.Channel).Distinct().Count())
            .ToList();

        foreach (var group in groups)
        {
            if (remaining == 0) return;
            var source = group.First().Input!;
            var call = UtilityCall(graph);
            var inputs = (JArray) call.Properties["FunctionInputs"]!;
            inputs[0]["Input"] = source.DeepClone();
            call.Inputs.Add(ReferencedName(source)!);
            foreach (var (mask, channel, _) in group) Rewire(mask.Name, call, channel, pins, roots);
            remaining--;
        }
    }

    private Expression UtilityCall(MaterialFunctionGraph graph)
    {
        var e = Create("MaterialFunctionCall");
        for (var o = 0; o < graph.Outputs.Count; o++)
            _widths[(e.Name, o)] = graph.Outputs.Count == 1 ? graph.Inputs.Count : 1;
        e.Properties["MaterialFunction"] = new JObject
        {
            ["ObjectName"] = $"MaterialFunction'{graph.Name}'",
            ["ObjectPath"] = graph.Path + ".0"
        };
        e.Properties["FunctionInputs"] = new JArray(graph.Inputs.Select(i => new JObject { ["ExpressionInputId"] = graph.Properties[i]["Id"]?.DeepClone() }));
        e.Properties["FunctionOutputs"] = new JArray(graph.Outputs.Select(o => new JObject
        {
            ["ExpressionOutputId"] = graph.Properties[o]["Id"]?.DeepClone(),
            ["Output"] = new JObject { ["OutputName"] = (string?) graph.Properties[o]["OutputName"] ?? "Result" }
        }));
        return e;
    }

    private Dictionary<string, List<Expression>> Consumers()
    {
        var consumers = new Dictionary<string, List<Expression>>();
        foreach (var e in _expressions)
            foreach (var input in e.Inputs.Distinct())
                (consumers.TryGetValue(input, out var list) ? list : consumers[input] = []).Add(e);
        return consumers;
    }

    private string? ReferencedName(JObject input)
    {
        var objectName = (string?) input["Expression"]?["ObjectName"];
        if (objectName == null) return null;
        var colon = objectName.LastIndexOf(':');
        var name = colon < 0 ? null : objectName[(colon + 1)..].TrimEnd('\'');
        return name != null && _byName.ContainsKey(name) ? name : null;
    }

    /* How many channels a wired input carries: its mask where it has one, else the output's own width */
    private int ReferenceWidth(JObject input)
    {
        if ((int?) input["Mask"] == 1) return Channels.Count(c => (int?) input["Mask" + c] == 1);
        return ReferencedName(input) is { } name && _widths.TryGetValue((name, (int?) input["OutputIndex"] ?? 0), out var width) ? width : -1;
    }

    /* Everything wired from one node's output is wired from another's instead */
    private void Rewire(string from, Expression to, int output, JObject pins, List<string> roots)
    {
        var suffix = $":{from}'";
        void Visit(JToken token)
        {
            if (token is JObject o)
            {
                if (o["Expression"] is JObject reference && ((string?) reference["ObjectName"])?.EndsWith(suffix, StringComparison.Ordinal) == true)
                {
                    o["Expression"] = Reference(to);
                    o["OutputIndex"] = output;
                    foreach (var mask in new[] { "Mask", "MaskR", "MaskG", "MaskB", "MaskA" }) o.Remove(mask);
                    return;
                }
                foreach (var child in o.Properties()) Visit(child.Value);
            }
            else if (token is JArray a)
                foreach (var child in a) Visit(child);
        }

        foreach (var e in _expressions)
        {
            if (e == to) continue;
            Visit(e.Properties);
            for (var i = 0; i < e.Inputs.Count; i++)
                if (e.Inputs[i] == from) e.Inputs[i] = to.Name;
        }
        Visit(pins);
        for (var i = 0; i < roots.Count; i++)
            if (roots[i] == from) roots[i] = to.Name;
    }
}
