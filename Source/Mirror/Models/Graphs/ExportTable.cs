using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Newtonsoft.Json.Linq;

namespace Mirror.Models.Graphs;

/* A package's exports as the export endpoint writes them, and the way from a reference in one to
 * the export it names.
 *
 * A reference is { ObjectName: "Class'Outer:Name'", ObjectPath: "/Game/Path/Package.N" }. One into
 * this package ends in the export's index, so it is looked up rather than searched for. */
public sealed class ExportTable
{
    public ExportTable(JArray exports, string assetName)
    {
        Exports = exports.OfType<JObject>().ToList();
        AssetName = assetName;
        PackageName = FindPackageName();
    }

    public IReadOnlyList<JObject> Exports { get; }

    public string AssetName { get; }

    /* The package as references spell it ("/Game/Folder/Asset"), worked out from the references themselves */
    public string? PackageName { get; }

    /* The export named after the package, that isn't a class default object */
    public JObject? Main => Exports.FirstOrDefault(export =>
        string.Equals((string?) export["Name"], AssetName, StringComparison.OrdinalIgnoreCase));

    public JObject? FirstOfType(params string[] types) =>
        Exports.FirstOrDefault(export => types.Contains((string?) export["Type"]));

    public IEnumerable<JObject> OfTypePrefix(string prefix) =>
        Exports.Where(export => ((string?) export["Type"])?.StartsWith(prefix, StringComparison.Ordinal) == true);

    public int IndexOf(JObject export)
    {
        for (var at = 0; at < Exports.Count; at++)
        {
            if (ReferenceEquals(Exports[at], export)) return at;
        }

        return -1;
    }

    /* The index of the export a reference names, or -1 for one outside this package */
    public int IndexOf(JToken? reference)
    {
        if (reference is not JObject value || (string?) value["ObjectPath"] is not { } path) return -1;

        var dot = path.LastIndexOf('.');
        if (dot < 0) return -1;

        if (!int.TryParse(path.AsSpan(dot + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)) return -1;
        if (index < 0 || index >= Exports.Count) return -1;

        /* An index alone says nothing about whose package it is in */
        if (PackageName is not null && !path.AsSpan(0, dot).Equals(PackageName, StringComparison.OrdinalIgnoreCase)) return -1;

        return index;
    }

    public JObject? Resolve(JToken? reference)
    {
        var index = IndexOf(reference);

        return index < 0 ? null : Exports[index];
    }

    /* The object's own name out of "Class'Outer:Name'" */
    public static string? NameOf(JToken? reference)
    {
        if (reference is not JObject value || (string?) value["ObjectName"] is not { } name) return null;

        var open = name.IndexOf('\'');
        var close = name.LastIndexOf('\'');
        var inner = open >= 0 && close > open ? name[(open + 1)..close] : name;
        var split = Math.Max(inner.LastIndexOf(':'), inner.LastIndexOf('.'));

        return split >= 0 ? inner[(split + 1)..] : inner;
    }

    /* The class out of "Class'Outer:Name'" */
    public static string? ClassOf(JToken? reference)
    {
        if (reference is not JObject value || (string?) value["ObjectName"] is not { } name) return null;

        var open = name.IndexOf('\'');

        return open > 0 ? name[..open] : null;
    }

    /* The package path a reference points into, without the export index */
    public static string? PackageOf(JToken? reference)
    {
        if (reference is not JObject value || (string?) value["ObjectPath"] is not { } path) return null;

        var dot = path.LastIndexOf('.');

        return dot < 0 ? path : path[..dot];
    }

    public static JToken? Property(JObject? export, string name) => export?["Properties"]?[name];

    public static JObject? Properties(JObject? export) => export?["Properties"] as JObject;

    public static string TypeOf(JObject export) => (string?) export["Type"] ?? string.Empty;

    public static string NameOfExport(JObject export) => (string?) export["Name"] ?? string.Empty;

    /* Every reference local to a package ends in "/Name.N"; the most common such prefix is this one */
    private string? FindPackageName()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var suffix = "/" + AssetName;

        foreach (var export in Exports)
        {
            foreach (var token in export.DescendantsAndSelf())
            {
                if (token is not JProperty { Name: "ObjectPath", Value: JValue { Value: string path } }) continue;

                var dot = path.LastIndexOf('.');
                if (dot <= 0) continue;

                var package = path[..dot];
                if (!package.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

                counts[package] = counts.GetValueOrDefault(package) + 1;
            }

            if (counts.Count > 0 && counts.Values.Max() > 8) break;
        }

        return counts.Count == 0 ? null : counts.MaxBy(pair => pair.Value).Key;
    }
}

public static class JsonValues
{
    public static double Number(JToken? token, double fallback = 0) => token?.Type switch
    {
        JTokenType.Float or JTokenType.Integer => token.Value<double>(),
        JTokenType.String when double.TryParse((string?) token, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => fallback
    };

    public static int Integer(JToken? token, int fallback = 0) => token?.Type switch
    {
        JTokenType.Integer or JTokenType.Float => (int) token.Value<double>(),
        _ => fallback
    };

    public static bool Bool(JToken? token, bool fallback = false) => token?.Type == JTokenType.Boolean ? token.Value<bool>() : fallback;

    public static string? Text(JToken? token)
    {
        switch (token)
        {
            case null: return null;
            case JValue { Value: string text }: return text == "None" ? null : text;
            case JObject text:
                /* An FText: whatever it shows, under any of the shapes it is written in */
                return (string?) text["SourceString"] ?? (string?) text["LocalizedString"] ?? (string?) text["CultureInvariantString"]
                    ?? (string?) text["Text"] ?? (string?) text["Key"];
            default: return token.Type is JTokenType.Integer or JTokenType.Float or JTokenType.Boolean ? token.ToString() : null;
        }
    }

    /* The name of an enum value without its type: "EBlendMode::BLEND_Translucent" is "BLEND_Translucent" */
    public static string? EnumValue(JToken? token)
    {
        if ((string?) token is not { } text) return null;

        var split = text.LastIndexOf("::", StringComparison.Ordinal);

        return split >= 0 ? text[(split + 2)..] : text;
    }

    /* "%.4g", the way the engine writes a float in a caption */
    public static string G(double value, int digits = 4)
    {
        if (double.IsNaN(value)) return "nan";

        var text = value.ToString("G" + digits, CultureInfo.InvariantCulture);

        /* C# writes the exponent as E+05 where printf writes e+05 */
        return text.Replace("E", "e");
    }

    public static Avalonia.Media.Color LinearColor(JToken? token, Avalonia.Media.Color fallback)
    {
        if (token is not JObject color) return fallback;

        return UnrealColors.Linear(Number(color["R"]), Number(color["G"]), Number(color["B"]), Number(color["A"], 1));
    }

    /* An FColor (already sRGB, bytes) */
    public static Avalonia.Media.Color ByteColor(JToken? token, Avalonia.Media.Color fallback)
    {
        if (token is not JObject color) return fallback;

        return Avalonia.Media.Color.FromArgb((byte) Integer(color["A"], 255), (byte) Integer(color["R"]), (byte) Integer(color["G"]), (byte) Integer(color["B"]));
    }

    /* Splits "SomeName" into "Some Name", the way the editor shows a property or function name */
    public static string Friendly(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;

        if (name.StartsWith('b') && name.Length > 1 && char.IsUpper(name[1])) name = name[1..];

        var builder = new System.Text.StringBuilder(name.Length + 8);

        for (var at = 0; at < name.Length; at++)
        {
            var current = name[at];

            if (current == '_')
            {
                if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
                continue;
            }

            if (at > 0 && builder.Length > 0 && builder[^1] != ' ')
            {
                var previous = name[at - 1];
                var next = at + 1 < name.Length ? name[at + 1] : '\0';

                var wordStart = char.IsUpper(current) && (char.IsLower(previous) || (char.IsUpper(previous) && char.IsLower(next)));
                var digitStart = char.IsDigit(current) && char.IsLetter(previous);

                if (wordStart || digitStart) builder.Append(' ');
            }

            builder.Append(current);
        }

        return builder.ToString().Trim();
    }
}
