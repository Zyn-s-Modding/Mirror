using System.Runtime.CompilerServices;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.AssetRegistry;
using Newtonsoft.Json.Linq;
using Serilog;

namespace Mirror.Cloud.Controllers;

public partial class CloudApiController
{
    /* A cook drops every editor-only property from a material function, and its graph with them, so
     * the export comes out holding nothing but its StateId. The asset registry still carries the
     * properties the class marks AssetRegistrySearchable, written as export text, so those are put back
     * from there. Each one is filled only when the cooked export does not already say it. */
    private static readonly (string Tag, string Prefix)[] MaterialFunctionRegistryProperties =
    [
        ("LibraryCategoriesText", ""),
        ("MaterialFunctionUsage", "EMaterialFunctionUsage::"),
        ("PreviewBlendMode", "EBlendMode::"),
        ("PreviewMaterialDomain", "EMaterialDomain::")
    ];

    private static readonly ConditionalWeakTable<IFileProvider, Dictionary<string, IDictionary<string, string>>> MaterialFunctionTags = new();

    private static Dictionary<string, IDictionary<string, string>> MaterialFunctionTagsFor(IFileProvider provider)
    {
        lock (MaterialFunctionTags)
        {
            if (MaterialFunctionTags.TryGetValue(provider, out var cached)) return cached;

            var tags = new Dictionary<string, IDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var (path, file) in provider.Files)
            {
                if (!path.EndsWith("AssetRegistry.bin", StringComparison.OrdinalIgnoreCase) || path.Contains("Editor", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    var registry = new FAssetRegistryState(file.CreateReader());

                    foreach (var asset in registry.PreallocatedAssetDataBuffers)
                    {
                        if (asset.TagsAndValues is null || !asset.AssetClass.Text.StartsWith("MaterialFunction", StringComparison.Ordinal)) continue;

                        tags[asset.ObjectPath] = asset.TagsAndValues.ToDictionary(pair => pair.Key.Text, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                    }
                }
                catch (Exception e)
                {
                    Log.Warning("[Mirror.Cloud]: Could not read {Path} for material function tags: {Message}", path, e.Message);
                }
            }

            MaterialFunctionTags.Add(provider, tags);

            return tags;
        }
    }

    private static void RestoreMaterialFunctionProperties(JObject root, IFileProvider provider)
    {
        if (root["exports"] is not JArray exports) return;

        foreach (var export in exports.OfType<JObject>())
        {
            if (export["Type"]?.ToString() is not { } type || !type.StartsWith("MaterialFunction", StringComparison.Ordinal)) continue;
            if (export["Package"]?.ToString() is not { } package || export["Name"]?.ToString() is not { } name) continue;
            if (!MaterialFunctionTagsFor(provider).TryGetValue($"{package}.{name}", out var tags)) continue;

            if (export["Properties"] is not JObject properties)
            {
                export["Properties"] = properties = new JObject();
            }

            foreach (var (tag, prefix) in MaterialFunctionRegistryProperties)
            {
                if (properties.ContainsKey(tag) || !tags.TryGetValue(tag, out var value) || string.IsNullOrEmpty(value)) continue;

                properties[tag] = tag == "LibraryCategoriesText"
                    ? new JArray(SplitExportTextArray(value).Cast<object>().ToArray())
                    : prefix + value;
            }
        }
    }

    /* An array in export text is "(A,B)", and an FText element is a whole NSLOCTEXT(...) / LOCTEXT(...)
     * / INVTEXT(...) call that can hold commas and parentheses inside its quoted strings */
    private static List<string> SplitExportTextArray(string value)
    {
        var elements = new List<string>();
        value = value.Trim();
        if (value.StartsWith('(') && value.EndsWith(')')) value = value[1..^1];

        var current = new StringBuilder();
        var depth = 0;
        var quoted = false;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (quoted)
            {
                current.Append(c);
                if (c == '\\' && i + 1 < value.Length) current.Append(value[++i]);
                else if (c == '"') quoted = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    quoted = true;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    if (current.ToString().Trim() is { Length: > 0 } element) elements.Add(element);
                    current.Clear();
                    continue;
            }

            current.Append(c);
        }

        if (current.ToString().Trim() is { Length: > 0 } last) elements.Add(last);

        return elements;
    }
}
