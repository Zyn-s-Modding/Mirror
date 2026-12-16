// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* A material's shaders are compiled with every static switch at its default, so a texture or value
 * that only a switched-off branch reads never reaches them, and nothing driven by the shaders can
 * find it. The cooked parameter list still names every parameter the material has, with its default,
 * so each one the shader-driven graph didn't produce is added as a node of its own, unconnected. */
public sealed partial class MaterialGraphEmitter
{
    private readonly List<Expression> _unreferenced = [];

    private void AddUnreferencedParameters()
    {
        if (CachedData(_material) is not { } cached) return;

        var legacy = cached.TryGetValue(out FStructFallback parameters, "Parameters");
        if (!legacy) parameters = cached;
        if (!parameters.TryGetAllValues(out FStructFallback[] entries, "RuntimeEntries")) return;
        var infoField = legacy ? "ParameterInfos" : "ParameterInfoSet";

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in _expressions)
            if (e.Properties["ParameterName"] is JValue { Type: JTokenType.String } name)
                present.Add((string) name!);

        FMaterialParameterInfo[] Infos(EMaterialParameterType type)
        {
            var slot = legacy ? type switch
            {
                EMaterialParameterType.Scalar => 0,
                EMaterialParameterType.Vector => 1,
                EMaterialParameterType.Texture => 2,
                _ => -1
            } : (int) type;
            if (slot < 0 || slot >= entries.Length) return [];
            /* A cook can leave a kind with no parameters as an empty entry */
            return entries[slot] is { } entry && entry.TryGetValue(out FMaterialParameterInfo[] infos, infoField) ? infos : [];
        }

        IEnumerable<(int Index, string Name)> Missing(EMaterialParameterType type)
        {
            var infos = Infos(type);
            for (var i = 0; i < infos.Length; i++)
            {
                if (infos[i].Association != EMaterialParameterAssociation.GlobalParameter) continue;
                var name = infos[i].Name.Text;
                if (string.IsNullOrEmpty(name) || name == "None" || !present.Add(name)) continue;
                yield return (i, name);
            }
        }

        T[] Values<T>(string field)
        {
            try
            {
                return parameters.TryGetValue(out T[] values, field) ? values : [];
            }
            catch (Exception)
            {
                return [];
            }
        }

        var textureValues = legacy ? [] : Values<FSoftObjectPath>("TextureValues");
        var legacyTextureValues = legacy ? Values<FPackageIndex>("TextureValues") : [];
        foreach (var (i, name) in Missing(EMaterialParameterType.Texture))
        {
            UTexture? texture = null;
            var path = "";
            try
            {
                if (i < textureValues.Length)
                {
                    path = textureValues[i].AssetPathName.Text;
                    textureValues[i].TryLoad(out texture);
                }
                else if (i < legacyTextureValues.Length)
                    legacyTextureValues[i].TryLoad(out texture);
            }
            catch (Exception ex)
            {
                Warnings.Add($"texture parameter {name}: {ex.Message}");
            }

            var className = texture?.ExportType ?? "Texture2D";
            var e = Create(className switch
            {
                "TextureCube" or "TextureRenderTargetCube" => "TextureSampleParameterCube",
                "Texture2DArray" => "TextureSampleParameter2DArray",
                "VolumeTexture" => "TextureSampleParameterVolume",
                _ => "TextureSampleParameter2D"
            });
            e.Properties["ParameterName"] = name;
            if (texture != null)
            {
                var packagePath = texture.GetPathName().Split('.')[0];
                e.Properties["Texture"] = new JObject { ["ObjectName"] = $"{className}'{texture.Name}'", ["ObjectPath"] = packagePath + ".0" };
                e.Properties["SamplerType"] = "EMaterialSamplerType::SAMPLERTYPE_" + SamplerTypeOf(texture, false);
            }
            else if (path.Length > 0)
            {
                var packagePath = path.Split('.')[0];
                e.Properties["Texture"] = new JObject { ["ObjectName"] = $"Texture2D'{packagePath[(packagePath.LastIndexOf('/') + 1)..]}'", ["ObjectPath"] = packagePath + ".0" };
            }
            _unreferenced.Add(e);
        }

        var vectorValues = Values<FLinearColor>("VectorValues");
        foreach (var (i, name) in Missing(EMaterialParameterType.Vector))
        {
            var e = Create("VectorParameter");
            e.Properties["ParameterName"] = name;
            var v = i < vectorValues.Length ? vectorValues[i] : new FLinearColor(0, 0, 0, 0);
            e.Properties["DefaultValue"] = new JObject { ["R"] = v.R, ["G"] = v.G, ["B"] = v.B, ["A"] = v.A };
            _unreferenced.Add(e);
        }

        if (!legacy)
        {
            var doubleValues = Values<FVector4>("DoubleVectorValues");
            foreach (var (i, name) in Missing(EMaterialParameterType.DoubleVector))
            {
                var e = Create("DoubleVectorParameter");
                e.Properties["ParameterName"] = name;
                var v = i < doubleValues.Length ? doubleValues[i] : new FVector4(0, 0, 0, 0);
                e.Properties["DefaultValue"] = new JObject { ["X"] = v.X, ["Y"] = v.Y, ["Z"] = v.Z, ["W"] = v.W };
                _unreferenced.Add(e);
            }
        }

        var scalarValues = Values<float>("ScalarValues");
        foreach (var (i, name) in Missing(EMaterialParameterType.Scalar))
        {
            var e = Create("ScalarParameter");
            e.Properties["ParameterName"] = name;
            e.Properties["DefaultValue"] = i < scalarValues.Length ? scalarValues[i] : 0f;
            _unreferenced.Add(e);
        }

        if (!legacy)
        {
            var switchValues = Values<bool>("StaticSwitchValues");
            foreach (var (i, name) in Missing(EMaterialParameterType.StaticSwitch))
            {
                var e = Create("StaticSwitchParameter");
                e.Properties["ParameterName"] = name;
                e.Properties["DefaultValue"] = i < switchValues.Length && switchValues[i];
                _unreferenced.Add(e);
            }
        }

        if (_unreferenced.Count > 0)
            Warnings.Add($"{_unreferenced.Count} parameter(s) the compiled shader never reads (behind static switches that are off by default, or unused) were added unconnected: {string.Join(", ", _unreferenced.Select(e => (string) e.Properties["ParameterName"]!))}");
    }

    private Dictionary<string, (JObject? Font, int Page)>? _fontParameters;

    /* A font parameter compiles to a texture parameter reading one of the font's pages, so the
     * shaders can't tell it from one. The cooked parameter list keeps fonts apart, with the font
     * and the page each one reads. */
    private (JObject? Font, int Page)? FontParameter(string name)
    {
        if (_fontParameters == null)
        {
            _fontParameters = new Dictionary<string, (JObject?, int)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (CachedData(_material) is { } cached)
                {
                    var legacy = cached.TryGetValue(out FStructFallback parameters, "Parameters");
                    if (!legacy) parameters = cached;
                    var slot = legacy ? 3 : (int) EMaterialParameterType.Font;
                    var infoField = legacy ? "ParameterInfos" : "ParameterInfoSet";
                    if (parameters.TryGetAllValues(out FStructFallback[] entries, "RuntimeEntries") && slot < entries.Length
                        && entries[slot] is { } entry && entry.TryGetValue(out FMaterialParameterInfo[] infos, infoField))
                    {
                        parameters.TryGetValue(out FPackageIndex[] fonts, "FontValues");
                        parameters.TryGetValue(out int[] pages, "FontPageValues");
                        for (var i = 0; i < infos.Length; i++)
                        {
                            var parameter = infos[i].Name.Text;
                            if (string.IsNullOrEmpty(parameter) || parameter == "None") continue;
                            JObject? font = null;
                            if (fonts != null && i < fonts.Length && fonts[i] is { IsNull: false } index && index.ResolvedObject is { } resolved)
                                font = new JObject { ["ObjectName"] = $"{resolved.Class?.Name.Text ?? "Font"}'{resolved.Name.Text}'", ["ObjectPath"] = resolved.GetPathName().Split('.')[0] + ".0" };
                            _fontParameters[parameter] = (font, pages != null && i < pages.Length ? pages[i] : 0);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Warnings.Add($"font parameters: {e.Message}");
            }
        }
        return _fontParameters.TryGetValue(name, out var found) ? found : null;
    }

    /* What a surviving expression knew about itself that the shaders never saw */
    private static readonly string[] CookedIdentity = ["ExpressionGUID", "Group", "SortPriority", "SliderMin", "SliderMax", "Desc"];

    /* Filled in only where the rebuilt node has nothing of its own */
    private static readonly string[] CookedFallback = ["Texture", "SamplerType", "DefaultValue"];

    /* A 4.x cook keeps the odd expression the runtime still wanted, parameters mostly, in the
     * material's otherwise nulled expression list. The rebuilt graph makes its own node for each of
     * them and the importer drops the cooked ones, so the rebuilt node takes over what they carried:
     * the GUID an instance's overrides are matched by, the group, the slider range. */
    private void CarryCookedParameters()
    {
        if (BaseMaterial(_material) is not { } material) return;

        FPackageIndex[] list;
        try
        {
            if (!material.TryGetValue(out list, "Expressions")) return;
        }
        catch (Exception)
        {
            return;
        }

        var byName = new Dictionary<string, List<Expression>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in _expressions)
            if (e.Properties["ParameterName"] is JValue { Type: JTokenType.String } name)
            {
                if (!byName.TryGetValue((string) name!, out var nodes)) byName[(string) name!] = nodes = [];
                nodes.Add(e);
            }
        if (byName.Count == 0) return;

        /* A parameter rebuilt as several nodes is one parameter, so each of them is in its group; the
         * GUID goes to one node per cooked expression, as two nodes can't share one */
        var unclaimed = byName.ToDictionary(kv => kv.Key, kv => new Queue<Expression>(kv.Value), StringComparer.OrdinalIgnoreCase);

        foreach (var index in list)
        {
            if (index == null || index.IsNull) continue;

            JObject? cooked;
            try
            {
                if (!index.TryLoad(out UObject expression)) continue;
                cooked = JToken.FromObject(expression)["Properties"] as JObject;
            }
            catch (Exception)
            {
                continue;
            }

            if (cooked?["ParameterName"] is not JValue { Type: JTokenType.String } parameter) continue;
            if (!byName.TryGetValue((string) parameter!, out var nodes)) continue;

            if (unclaimed[(string) parameter!].TryDequeue(out var owner) && cooked["ExpressionGUID"] is { } guid)
                owner.Properties["ExpressionGUID"] = guid.DeepClone();

            foreach (var rebuilt in nodes)
            {
                foreach (var field in CookedIdentity)
                    if (field != "ExpressionGUID" && cooked[field] is { } value && rebuilt.Properties[field] == null)
                        rebuilt.Properties[field] = value.DeepClone();

                foreach (var field in CookedFallback)
                    if (cooked[field] is { } value && rebuilt.Properties[field] == null)
                        rebuilt.Properties[field] = value.DeepClone();
            }
        }
    }

    private void PlaceUnreferencedParameters()
    {
        if (_unreferenced.Count == 0) return;
        var placed = _expressions.Except(_unreferenced).Select(e => (int) e.Properties["MaterialExpressionEditorX"]!).DefaultIfEmpty(0).Min();
        var x = placed - 480;
        var y = 0;
        foreach (var e in _unreferenced)
        {
            e.Properties["MaterialExpressionEditorX"] = x;
            e.Properties["MaterialExpressionEditorY"] = y;
            y += e.Type.Contains("TextureSample") ? 260 : 120;
        }
    }
}
