using System;
using System.Linq;

using CUE4Parse.MappingsProvider;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Objects.Core.Serialization;
using CUE4Parse.UE4.Versions;

namespace Mirror.Resources.Framework.Base;

public sealed class EditorUsmapMappings : AbstractTypeMappingsProvider
{
    private readonly string file;
    private readonly StringComparer? comparer;
    private UsmapParser parser;

    public EditorUsmapMappings(string file, StringComparer? comparer = null)
    {
        this.file = file;
        this.comparer = comparer;
        parser = new UsmapParser(file, comparer: comparer);
        MappingsForGame = parser.Mappings;
    }

    public override TypeMappings? MappingsForGame { get; protected set; }

    public override void Load(string path, StringComparer? comparer = null) =>
        SetParser(new UsmapParser(path, comparer: comparer));

    public override void Load(byte[] bytes, StringComparer? comparer = null) =>
        SetParser(new UsmapParser(bytes, comparer: comparer));

    public override void Reload() => Load(file, comparer);

    private void SetParser(UsmapParser replacement)
    {
        parser = replacement;
        MappingsForGame = parser.Mappings;
    }

    public void SupplyCustomVersionsTo(VersionContainer engine)
    {
        if (parser.CustomVersions.Versions.Length == 0) return;

        var overrides = engine.CustomVersions?.Versions ?? [];
        engine.CustomVersions = new FCustomVersionContainer(
            overrides.Concat(parser.CustomVersions.Versions).DistinctBy(version => version.Key));
    }
}
