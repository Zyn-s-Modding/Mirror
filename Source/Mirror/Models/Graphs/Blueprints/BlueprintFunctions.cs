using System;
using System.Collections.Generic;
using System.Linq;

using Newtonsoft.Json.Linq;

namespace Mirror.Models.Graphs.Blueprints;

/* The functions a blueprint class compiled, by name: their parameters, and whether they are pure */
internal sealed class BlueprintFunctions
{
    private readonly Dictionary<string, (JObject Export, int Index)> byName = new(StringComparer.OrdinalIgnoreCase);

    public BlueprintFunctions(ExportTable table)
    {
        for (var at = 0; at < table.Exports.Count; at++)
        {
            var export = table.Exports[at];
            if (ExportTable.TypeOf(export) is "Function" or "DelegateFunction" or "SparseDelegateFunction") byName.TryAdd(ExportTable.NameOfExport(export), (export, at));
        }
    }

    public IEnumerable<JObject> All => byName.Values.Select(entry => entry.Export);

    public JObject? Find(string name) => byName.TryGetValue(name, out var entry) ? entry.Export : null;

    public int IndexOf(string name) => byName.TryGetValue(name, out var entry) ? entry.Index : -1;

    public readonly record struct Parameter(string Name, bool IsOutput, JObject Property);

    /* Every parameter in declaration order, the return value last as an output */
    public static List<Parameter> Signature(JObject function)
    {
        var parameters = new List<Parameter>();

        foreach (var property in (function["ChildProperties"] as JArray ?? []).OfType<JObject>())
        {
            var flags = (string?) property["PropertyFlags"] ?? string.Empty;
            if (!flags.Contains("Parm")) continue;

            var isReturn = flags.Contains("ReturnParm");

            /* A reference parameter is an input passed by reference; an out parameter without it is an output */
            var isOutput = isReturn || flags.Contains("OutParm") && !flags.Contains("ReferenceParm");

            parameters.Add(new Parameter((string?) property["Name"] ?? "Param", isOutput, property));
        }

        return parameters;
    }

    /* A call's arguments in the order the bytecode passes them: every parameter but the return value */
    public IReadOnlyList<Parameter>? SignatureOf(string name)
    {
        if (Find(name) is not { } function) return null;

        return Signature(function).Where(parameter => !((string?) parameter.Property["PropertyFlags"] ?? string.Empty).Contains("ReturnParm")).ToList();
    }

    /* Whether a function is a pure node: from its flags when it is one of this blueprint's, and from
     * how it is named otherwise, since a native function's flags aren't in the package */
    public bool IsPure(string name)
    {
        if (Find(name) is { } function) return ((string?) function["FunctionFlags"] ?? string.Empty).Contains("BlueprintPure");

        foreach (var prefix in new[] { "Get", "K2_Get", "Is", "K2_Is", "Has", "Can", "Find", "Make", "Break", "Conv_", "Equal", "NotEqual", "Select", "Contains", "Length", "Array_Length", "Array_Get", "Array_Contains", "Array_Find", "Random" })
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length && (char.IsUpper(name[prefix.Length]) || name[prefix.Length] == '_' || prefix.EndsWith('_'))) return true;
        }

        return NativeFunctions.Operator(name) is not null;
    }
}
