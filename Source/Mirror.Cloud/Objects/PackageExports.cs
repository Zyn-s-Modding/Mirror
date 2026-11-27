using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.ControlRig;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Objects.ControlRig;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Mirror.Cloud.Objects;

internal static class PackageExports
{
    public static JArray Serialize(IEnumerable<UObject> exports, JsonSerializer serializer) =>
        new(exports.Select(export => Serialize(export, serializer)));

    private static JObject Serialize(UObject export, JsonSerializer serializer)
    {
        /* The compiled shader maps are the bulk of a material's answer and nothing on the editor
         * side reads them: it builds the material from its graph and compiles its own. Dropped
         * before the material is written rather than cut out after, so they are never turned into
         * json in the first place. The package was read for this one request, so nothing else sees
         * the cleared list. */
        if (export is UMaterialInterface material) material.LoadedMaterialResources?.Clear();

        var data = JObject.FromObject(export, serializer);
        if (export is URigHierarchy { Elements: { } elements } hierarchy && data["Elements"] is JArray fields)
        {
            for (var i = 0; i < elements.Length; i++)
            {
                if (elements[i] is not FRigMultiParentElement multi || fields[i] is not JObject element
                    || element["ParentConstraints"] is not JArray constraints) continue;

                // Use the keys captured from the archive. The parser's parent object pointer is unset.
                foreach (var (key, index) in multi.IndexLookup)
                {
                    if (index >= 0 && index < constraints.Count && constraints[index] is JObject constraint)
                    {
                        constraint["ParentKey"] = JObject.FromObject(key, serializer);
                    }
                }
                element.Remove("IndexLookup");
            }

            if (hierarchy.LoadedElementMetadata.Count > 0)
            {
                data["LoadedElementMetadata"] = new JArray(hierarchy.LoadedElementMetadata.Select(entry => new JObject
                {
                    ["Key"] = JObject.FromObject(entry.Key, serializer),
                    ["Value"] = JObject.FromObject(entry.Value, serializer)
                }));
            }
        }
        return data;
    }

    /* failed: the companion exports whose read threw, and whether it threw in their properties.
     * editorLayoutKnown: whether the companion was read with the editor's own layout.
     *
     * A runtime object the cooked package already decoded holds every value the game changed on
     * it, since a cooked object is written as its differences from the class default. A companion
     * read with a layout that doesn't describe it, because no editor layout is known for this
     * build, or because its read broke while going through its properties, numbers those same
     * properties against the wrong slots. What it adds to the cooked copy is then noise (a
     * script's UsageId that is its version guid one byte along, a warmup time of 7e-15), so the
     * cooked copy is kept as it is. Objects only the companion has are still added, flagged.
     *
     * rules: which classes and fields merge some other way, from the game data (GameData/Engine.json
     * and the game's own file), so no class is named here. */
    public static void Merge(JArray cooked, IEnumerable<UObject> editorExports, string packageName, JsonSerializer serializer,
        IReadOnlyDictionary<UObject, bool>? failed, bool editorLayoutKnown, CompanionMergeRules rules)
    {
        var byPath = cooked.OfType<JObject>().ToLookup(ObjectPath, StringComparer.OrdinalIgnoreCase);
        foreach (var editor in editorExports)
        {
            var data = Serialize(editor, serializer);
            var path = ObjectPath(data);
            var cookedObject = byPath[path].FirstOrDefault(entry => (string?) entry["Type"] == editor.ExportType);
            var splitData = false;

            var readFailed = false;
            var failedInProperties = false;
            if (failed is not null && failed.TryGetValue(editor, out var inProperties))
            {
                readFailed = true;
                failedInProperties = inProperties;
            }

            // A companion may store the extra fields in a separate <Object>EditorOnlyData export.
            var suffix = rules.EditorOnlyDataSuffix;
            if (cookedObject is null && !string.IsNullOrEmpty(suffix) && editor.Name.EndsWith(suffix, StringComparison.Ordinal))
            {
                cookedObject = byPath[path[..^suffix.Length]].SingleOrDefault();
                splitData = cookedObject is not null;
            }

            if (cookedObject is null)
            {
                if (readFailed) FlagFailedRead(data, failedInProperties);

                /* An object only the companion has is all there is of it, so it goes in as read,
                 * less the fields known to come out wrong from a read without the editor layout
                 * (a Niagara script's UsageId, see GameData/Engine.json). Left out, each takes the
                 * class default. */
                if (!editorLayoutKnown && rules.UnreliableWithoutEditorLayout.TryGetValue(editor.ExportType, out var unreliable)
                    && data["Properties"] is JObject unreliableProperties)
                {
                    foreach (var field in unreliable) unreliableProperties.Remove(field);
                }

                cooked.Add(data);
                continue;
            }

            if ((string?) cookedObject["Type"] is { } cookedType && rules.SkipTypes.Contains(cookedType)) continue;

            var misaligned = failedInProperties || !editorLayoutKnown && cookedObject["Properties"] is JObject { Count: > 0 };

            if (readFailed) FlagFailedRead(cookedObject, failedInProperties);

            if (misaligned)
            {
                cookedObject["EditorCompanionIgnored"] = true;
            }
            else if (data["Properties"] is JObject editorProperties)
            {
                var target = cookedObject["Properties"] as JObject;
                if (target is null)
                {
                    cookedObject["Properties"] = target = new JObject();
                }

                var replaceProperties = splitData || rules.ReplacePropertiesTypes.Contains(editor.ExportType);
                MergeFields(target, editorProperties, replaceProperties, rules);
            }

            // Native payloads such as graph pins can be stored outside the reflected properties.
            // After a misaligned property read the native data behind it was read from the wrong
            // place too, except for pins, which are found by searching for them rather than by
            // following on from the properties.
            foreach (var field in data.Properties())
            {
                if (misaligned && field.Name != "Pins") continue;
                if (!cookedObject.ContainsKey(field.Name)) cookedObject.Add(field.Name, field.Value.DeepClone());
            }
        }
        RemapLocalReferences(cooked, packageName);
    }

    /* Said on the export itself, so a reader can tell a short object from a whole one */
    private static void FlagFailedRead(JObject export, bool inProperties)
    {
        export["EditorReadFailed"] = true;
        if (inProperties) export["EditorPropertiesIncomplete"] = true;
    }

    private static void MergeFields(JObject cooked, JObject editor, bool replace, CompanionMergeRules rules)
    {
        foreach (var field in editor.Properties())
        {
            if (!cooked.TryGetValue(field.Name, out var existing) || replace || existing.Type == JTokenType.Null && field.Value.Type != JTokenType.Null)
            {
                cooked[field.Name] = field.Value.DeepClone();
            }
            else if (existing is JObject cookedStruct && field.Value is JObject editorStruct
                     && !cookedStruct.ContainsKey("ObjectPath") && !editorStruct.ContainsKey("ObjectPath"))
            {
                MergeFields(cookedStruct, editorStruct, false, rules);
            }
            else if (rules.ArrayKeys.TryGetValue(field.Name, out var arrayKey) && existing is JArray cookedEntries && field.Value is JArray editorEntries)
            {
                MergeByIdentity(cookedEntries, editorEntries, entry => entry.SelectToken(arrayKey.Key) is JValue key ? (string?) key : null,
                    appendUnkeyed: arrayKey.AppendUnkeyedWhenEmpty && cookedEntries.Count == 0, rules);
            }
            else if (existing is JArray cookedReferences && field.Value is JArray editorReferences)
            {
                RestoreStrippedReferences(cookedReferences, editorReferences);
            }
        }
    }

    private static void RestoreStrippedReferences(JArray cooked, JArray editor)
    {
        if (cooked.Count != editor.Count || !cooked.Any(value => value.Type == JTokenType.Null)) return;

        // Cooked object arrays can retain null slots for editor-only exports. Match
        // any surviving references by name because companion package indices differ.
        for (var index = 0; index < cooked.Count; index++)
        {
            var cookedValue = cooked[index];
            var editorValue = editor[index];
            if (cookedValue.Type == JTokenType.Null && editorValue.Type == JTokenType.Null) continue;
            if (editorValue is not JObject editorObject || !editorObject.ContainsKey("ObjectPath")
                || (string?) editorObject["ObjectName"] is not { } editorName) return;

            if (cookedValue.Type != JTokenType.Null && (cookedValue is not JObject cookedObject
                || !cookedObject.ContainsKey("ObjectPath")
                || !string.Equals((string?) cookedObject["ObjectName"], editorName, StringComparison.OrdinalIgnoreCase))) return;
        }

        for (var index = 0; index < cooked.Count; index++)
        {
            if (cooked[index].Type == JTokenType.Null) cooked[index] = editor[index].DeepClone();
        }
    }

    private static void MergeByIdentity(JArray cooked, JArray editor, Func<JObject, string?> identity, bool appendUnkeyed, CompanionMergeRules rules)
    {
        var existing = cooked.OfType<JObject>().ToLookup(identity, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in editor.OfType<JObject>())
        {
            var id = identity(entry);
            var target = id is null ? null : existing[id].FirstOrDefault();
            if (target is not null)
            {
                MergeFields(target, entry, false, rules);
            }
            else if (id is not null || appendUnkeyed)
            {
                cooked.Add(entry.DeepClone());
            }
        }
    }

    private static void RemapLocalReferences(JArray exports, string packageName)
    {
        var indices = exports.OfType<JObject>()
            .Select((value, index) => (Path: ObjectPath(value), Index: index))
            .ToLookup(entry => entry.Path, entry => entry.Index, StringComparer.OrdinalIgnoreCase);
        foreach (var reference in exports.Descendants().OfType<JObject>())
        {
            var path = (string?) reference["ObjectPath"];
            var name = (string?) reference["ObjectName"];
            if (path is null || name is null) continue;
            var dot = path.LastIndexOf('.');
            if (dot < 0 || !path.AsSpan(0, dot).Equals(packageName, StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(path.AsSpan(dot + 1), out _)) continue;

            using var matches = indices[RelativeName(name)].GetEnumerator();
            if (!matches.MoveNext()) continue;
            var index = matches.Current;
            if (!matches.MoveNext()) reference["ObjectPath"] = $"{packageName}.{index}";
        }
    }

    private static string ObjectPath(JObject export)
    {
        var name = (string?) export["Name"] ?? "";
        var outer = (string?) (export["Outer"] as JObject)?["ObjectName"];
        if (string.IsNullOrEmpty(outer)) return name;

        return $"{RelativeName(outer)}.{name}";
    }

    private static string RelativeName(string name)
    {
        var firstQuote = name.IndexOf('\'');
        var lastQuote = name.LastIndexOf('\'');
        var relative = firstQuote >= 0 && lastQuote > firstQuote ? name[(firstQuote + 1)..lastQuote] : name;
        return relative.Replace(':', '.');
    }
}
