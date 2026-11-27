using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

using CUE4Parse.MappingsProvider;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.Core.Serialization;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;

namespace Mirror.Resources.Framework.Base;

public sealed class UsmapMappings : AbstractTypeMappingsProvider
{
    private const byte EngineVersioning = 5;
    private const ushort Magic = 0x30C4;
    private readonly string file;
    private readonly StringComparer? comparer;
    private UsmapParser parser;

    public UsmapMappings(string file, StringComparer? comparer = null)
    {
        this.file = file;
        this.comparer = comparer;
        parser = Parse(File.OpenRead(file), file, comparer);
        MappingsForGame = parser.Mappings;
    }

    public override TypeMappings? MappingsForGame { get; protected set; }

    public override void Load(string path, StringComparer? comparer = null) =>
        SetParser(Parse(File.OpenRead(path), path, comparer));

    public override void Load(byte[] bytes, StringComparer? comparer = null) =>
        SetParser(Parse(new MemoryStream(bytes, writable: false), file, comparer));

    public override void Reload() => Load(file, comparer);

    private void SetParser(UsmapParser replacement)
    {
        parser = replacement;
        MappingsForGame = parser.Mappings;
    }

    private static UsmapParser Parse(Stream source, string name, StringComparer? comparer)
    {
        using var archive = new FStreamArchive(name, source);

        Span<byte> header = stackalloc byte[7]; // magic, version, and the Unreal bool for package versioning
        var headerLength = source.ReadAtLeast(header, header.Length, false);
        if (headerLength < 3 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header) != Magic || header[2] != EngineVersioning)
        {
            source.Position = 0;
            return new UsmapParser(archive, comparer);
        }

        // Version 5 adds an FEngineVersion before the package versions. Its mappings payload is
        // identical to version 4, which the pinned CUE4Parse parser can read.
        if (headerLength < header.Length) throw new EndOfStreamException("Incomplete version 5 usmap header");
        source.Position = 3;
        if (archive.ReadBoolean()) _ = new FEngineVersion(archive);

        header[2] = (byte) EUsmapVersion.ExplicitEnumValues;
        using var compatible = new MemoryStream(checked((int) (header.Length + source.Length - source.Position)));
        compatible.Write(header);
        source.CopyTo(compatible);
        compatible.Position = 0;

        return new UsmapParser(compatible, name, comparer);
    }

    public void SupplyCustomVersionsTo(VersionContainer engine)
    {
        if (parser.CustomVersions.Versions.Length == 0) return;

        var overrides = engine.CustomVersions?.Versions ?? [];
        engine.CustomVersions = new FCustomVersionContainer(
            overrides.Concat(parser.CustomVersions.Versions).DistinctBy(version => version.Key));
    }
}
