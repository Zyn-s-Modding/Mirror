using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.ControlRig;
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

    public static void Merge(JArray cooked, IEnumerable<UObject> editorExports, string packageName, JsonSerializer serializer)
    {
        var byPath = cooked.OfType<JObject>().ToLookup(ObjectPath, StringComparer.OrdinalIgnoreCase);
        foreach (var editor in editorExports)
        {
            var data = Serialize(editor, serializer);
            var path = ObjectPath(data);
            var cookedObject = byPath[path].FirstOrDefault(entry => (string?) entry["Type"] == editor.ExportType);
            var splitData = false;

            // A companion may store the extra fields in a separate <Object>EditorOnlyData export.
            const string suffix = "EditorOnlyData";
            if (cookedObject is null && editor.Name.EndsWith(suffix, StringComparison.Ordinal))
            {
                cookedObject = byPath[path[..^suffix.Length]].SingleOrDefault();
                splitData = cookedObject is not null;
            }

            if (cookedObject is null)
            {
                cooked.Add(data);
                continue;
            }

            if ((string?) cookedObject["Type"] == "BuildingTextureData") continue;

            if (data["Properties"] is JObject editorProperties)
            {
                var target = cookedObject["Properties"] as JObject;
                if (target is null)
                {
                    cookedObject["Properties"] = target = new JObject();
                }

                var replaceProperties = splitData || editor.ExportType is "NiagaraValidationRuleSet";
                MergeFields(target, editorProperties, replaceProperties);
            }

            // Native payloads such as graph pins can be stored outside the reflected properties.
            foreach (var field in data.Properties())
            {
                if (!cookedObject.ContainsKey(field.Name)) cookedObject.Add(field.Name, field.Value.DeepClone());
            }
        }
        RemapLocalReferences(cooked, packageName);
    }

    private static void MergeFields(JObject cooked, JObject editor, bool replace)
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
                MergeFields(cookedStruct, editorStruct, false);
            }
            else if (field.Name == "VersionData" && existing is JArray cookedVersions && field.Value is JArray editorVersions)
            {
                MergeByIdentity(cookedVersions, editorVersions, VersionId, appendUnkeyed: cookedVersions.Count == 0);
            }
            else if (field.Name == "EmitterHandles" && existing is JArray cookedHandles && field.Value is JArray editorHandles)
            {
                MergeByIdentity(cookedHandles, editorHandles, entry => (string?) entry["Id"], appendUnkeyed: false);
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

    private static void MergeByIdentity(JArray cooked, JArray editor, Func<JObject, string?> identity, bool appendUnkeyed)
    {
        var existing = cooked.OfType<JObject>().ToLookup(identity, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in editor.OfType<JObject>())
        {
            var id = identity(entry);
            var target = id is null ? null : existing[id].FirstOrDefault();
            if (target is not null)
            {
                MergeFields(target, entry, false);
            }
            else if (id is not null || appendUnkeyed)
            {
                cooked.Add(entry.DeepClone());
            }
        }
    }

    private static string? VersionId(JObject entry) => (string?) (entry["Version"] as JObject)?["VersionGuid"];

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
