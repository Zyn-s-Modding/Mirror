// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.Compression;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.IO;

namespace CUE4Parse.UE4.Shaders;

public sealed class FShaderCodeBlob
{
    public required byte[] Raw;
    public required int BytecodeOffset;
    public required int BytecodeSize;
    public required EShaderFrequency Frequency;

    public ReadOnlySpan<byte> Bytecode => Raw.AsSpan(BytecodeOffset, BytecodeSize);
    public byte[] BytecodeArray => Raw.AsSpan(BytecodeOffset, BytecodeSize).ToArray();
}

public sealed class FShaderLibraryResolver
{
    private sealed class LoadedLibrary
    {
        public required string Path;
        public required FIoStoreShaderCodeArchive Archive;
        public required Dictionary<string, int> ShaderMapIndex;
    }

    /* A pak-era library (UE 4.x and pak-cooked UE5): its shaders are stored in the library file itself,
     * after the header, each compressed on its own rather than in groups held in IoStore chunks */
    private sealed class PakLibrary
    {
        public required string Path;
        public required GameFile File;
        public required FSerializedShaderArchive Archive;
        public required Dictionary<string, int> ShaderMapIndex;
        /* Where the shaders start in the file, after the header. A game's library runs to hundreds of MB,
         * so a shader is read by its own range when it is asked for. */
        public required long CodeStart;
    }

    private static readonly ConditionalWeakTableCache Cache = new();

    private readonly IVfsFileProvider _provider;
    private readonly List<LoadedLibrary> _libraries = [];
    private readonly List<PakLibrary> _pakLibraries = [];
    private readonly ConcurrentDictionary<(string, int), byte[]> _pakShaders = new();
    private readonly ConcurrentDictionary<(string, uint), byte[]> _groups = new();

    private FShaderLibraryResolver(IVfsFileProvider provider)
    {
        _provider = provider;

        foreach (var file in provider.Files.Keys.Where(k => k.EndsWith(".ushaderbytecode", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                if (TryLoadPakLibrary(provider, file) is { } pak)
                {
                    _pakLibraries.Add(pak);
                    continue;
                }

                var archive = new FShaderCodeArchive(provider.CreateReader(file));
                if (archive.SerializedShaders is not FIoStoreShaderCodeArchive io) continue;

                var index = new Dictionary<string, int>(io.ShaderMapHashes.Length);
                for (var i = 0; i < io.ShaderMapHashes.Length; i++)
                    index.TryAdd(io.ShaderMapHashes[i].ToString(), i);

                _libraries.Add(new LoadedLibrary { Path = file, Archive = io, ShaderMapIndex = index });
            }
            catch
            {
            }
        }
    }

    public static FShaderLibraryResolver For(IVfsFileProvider provider) => Cache.Get(provider, p => new FShaderLibraryResolver(p));

    public IReadOnlyList<string> Libraries => _libraries.Select(l => l.Path).Concat(_pakLibraries.Select(l => l.Path)).ToList();

    private static PakLibrary? TryLoadPakLibrary(IVfsFileProvider provider, string path)
    {
        if (!provider.Files.TryGetValue(path, out var file)) return null;

        /* Only the header is read: a prefix of the file, made longer until the tables fit in it */
        for (var length = Math.Min(file.Size, 1L << 20); ; length = Math.Min(file.Size, length * 4))
        {
            var Ar = new FByteArchive(path, ReadRange(file, 0, (int) length), provider.Versions);

            /* Version 2 is the pak layout in every engine. Version 1 is IoStore's from UE5 on, and the
             * pre-4.25 layout before it, which has no shader map table to look a material up in. */
            if (Ar.Read<uint>() != 2) return null;

            try
            {
                var archive = new FSerializedShaderArchive(Ar);

                var index = new Dictionary<string, int>(archive.ShaderMapHashes.Length);
                for (var i = 0; i < archive.ShaderMapHashes.Length; i++)
                    index.TryAdd(archive.ShaderMapHashes[i].ToString(), i);

                return new PakLibrary { Path = path, File = file, Archive = archive, ShaderMapIndex = index, CodeStart = Ar.Position };
            }
            catch (Exception) when (length < file.Size)
            {
                /* The tables ran past the prefix */
            }
        }
    }

    private static byte[] ReadRange(GameFile file, long offset, int size)
    {
        if (offset == 0 && size >= file.Size) return file.Read();
        try
        {
            return file.Read(new FByteBulkDataHeader(default, size, (uint) size, offset, FBulkDataCookedIndex.Default));
        }
        catch (Exception)
        {
            /* A container that cannot read a range hands over the whole file */
            var whole = file.Read();
            return offset + size <= whole.Length ? whole.AsSpan((int) offset, size).ToArray() : [];
        }
    }

    public bool TryGetShader(FShaderMapBase shaderMap, int resourceIndex, out FShaderCodeBlob blob)
    {
        blob = null!;
        if (shaderMap.ResourceHash is not { } hash) return false;

        var key = hash.ToString();
        var platform = PlatformTag(shaderMap.ShaderPlatform);

        foreach (var library in _libraries)
        {
            if (platform != null && !library.Path.Contains(platform, StringComparison.OrdinalIgnoreCase)) continue;
            if (!library.ShaderMapIndex.TryGetValue(key, out var mapIndex)) continue;

            var entry = library.Archive.ShaderMapEntries[mapIndex];
            if (resourceIndex < 0 || resourceIndex >= entry.NumShaders) return false;

            var shaderIndex = (int) library.Archive.ShaderIndices[entry.ShaderIndicesOffset + resourceIndex];
            if (!TryReadShader(library, shaderIndex, out var raw)) return false;

            var codeEntry = library.Archive.ShaderEntries[shaderIndex];
            blob = Wrap(raw, codeEntry.Frequency);
            return true;
        }

        foreach (var library in _pakLibraries)
        {
            if (!MatchesPlatform(library.Path, platform)) continue;
            if (!library.ShaderMapIndex.TryGetValue(key, out var mapIndex)) continue;

            var entry = library.Archive.ShaderMapEntries[mapIndex];
            if (resourceIndex < 0 || resourceIndex >= entry.NumShaders) return false;

            var shaderIndex = (int) library.Archive.ShaderIndices[entry.ShaderIndicesOffset + resourceIndex];
            var raw = _pakShaders.GetOrAdd((library.Path, shaderIndex), _ => ReadPakShader(library, shaderIndex));
            if (raw.Length == 0) return false;

            blob = Wrap(raw, (EShaderFrequency) library.Archive.ShaderEntries[shaderIndex].Frequency);
            return true;
        }

        return false;
    }

    public int CountShaders(FShaderMapBase shaderMap)
    {
        if (shaderMap.ResourceHash is not { } hash) return 0;
        var key = hash.ToString();
        var platform = PlatformTag(shaderMap.ShaderPlatform);

        foreach (var library in _libraries)
        {
            if (platform != null && !library.Path.Contains(platform, StringComparison.OrdinalIgnoreCase)) continue;
            if (library.ShaderMapIndex.TryGetValue(key, out var mapIndex))
                return (int) library.Archive.ShaderMapEntries[mapIndex].NumShaders;
        }

        foreach (var library in _pakLibraries)
        {
            if (!MatchesPlatform(library.Path, platform)) continue;
            if (library.ShaderMapIndex.TryGetValue(key, out var mapIndex))
                return (int) library.Archive.ShaderMapEntries[mapIndex].NumShaders;
        }

        return 0;
    }

    private static string? PlatformTag(EShaderPlatform platform)
    {
        var name = platform.ToString();
        return name.StartsWith("SP_") ? "-" + name[3..] + "-" : null;
    }

    /* A pak library is named ShaderArchive-{Library}-{Platform}.ushaderbytecode, with the platform
     * last, where an IoStore one repeats it (-PCD3D_SM6-PCD3D_SM6) */
    private static bool MatchesPlatform(string path, string? tag)
    {
        if (tag == null) return true;
        if (path.Contains(tag, StringComparison.OrdinalIgnoreCase)) return true;
        return path.EndsWith(tag[..^1] + ".ushaderbytecode", StringComparison.OrdinalIgnoreCase);
    }

    /* Which compressor a pak library used is a project setting the library does not record:
     * LZ4 was the default through 4.x, Oodle where a project chose it, zlib in older cooks */
    private static readonly CompressionMethod[] PakShaderCompression = [CompressionMethod.LZ4, CompressionMethod.Oodle, CompressionMethod.Zlib];

    private static byte[] ReadPakShader(PakLibrary library, int shaderIndex)
    {
        var entry = library.Archive.ShaderEntries[shaderIndex];
        var at = library.CodeStart + (long) entry.Offset;
        if (at + entry.Size > library.File.Size) return [];

        var stored = ReadRange(library.File, at, (int) entry.Size);
        if (stored.Length != entry.Size) return [];
        if (entry.Size == entry.UncompressedSize) return stored;

        /* The wrong compressor mostly fails on the header or overruns. One that gets through anyway
         * hands back noise, so bytecode with its container's magic in it is what settles it. */
        byte[]? fallback = null;
        foreach (var method in PakShaderCompression)
        {
            try
            {
                var raw = Compression.Compression.Decompress(stored, (int) entry.UncompressedSize, method);
                if (raw.Length != entry.UncompressedSize) continue;
                if (IndexOf(raw, "DXBC"u8) >= 0) return raw;
                fallback ??= raw;
            }
            catch
            {
            }
        }

        return fallback ?? [];
    }

    private bool TryReadShader(LoadedLibrary library, int shaderIndex, out byte[] raw)
    {
        raw = [];
        var archive = library.Archive;
        var codeEntry = archive.ShaderEntries[shaderIndex];
        var groupIndex = codeEntry.ShaderGroupIndex;
        var group = archive.ShaderGroupEntries[groupIndex];

        var data = _groups.GetOrAdd((library.Path, groupIndex), _ => ReadGroup(archive, groupIndex));
        if (data.Length == 0) return false;

        var start = codeEntry.UncompressedOffsetInGroup;
        var end = group.UncompressedSize;
        for (var k = 0; k < group.NumShaders; k++)
        {
            var other = archive.ShaderEntries[archive.ShaderIndices[group.ShaderIndicesOffset + k]].UncompressedOffsetInGroup;
            if (other > start && other < end) end = other;
        }

        if (end > data.Length || start >= end) return false;
        raw = data.AsSpan((int) start, (int) (end - start)).ToArray();
        return true;
    }

    private byte[] ReadGroup(FIoStoreShaderCodeArchive archive, uint groupIndex)
    {
        var chunkId = archive.ShaderGroupIoHashes[groupIndex];
        var group = archive.ShaderGroupEntries[groupIndex];

        byte[]? compressed = null;
        foreach (var vfs in _provider.MountedVfs)
        {
            if (vfs is IoStoreReader reader && reader.DoesChunkExist(chunkId))
            {
                compressed = reader.Read(chunkId);
                break;
            }
        }

        if (compressed == null) return [];
        if (group.CompressedSize == group.UncompressedSize) return compressed;

        return Compression.Compression.Decompress(compressed, (int) group.UncompressedSize, CompressionMethod.Oodle);
    }

    private static FShaderCodeBlob Wrap(byte[] raw, EShaderFrequency frequency)
    {
        var offset = IndexOf(raw, "DXBC"u8);
        var size = raw.Length;
        if (offset >= 0 && offset + 28 <= raw.Length)
        {
            var declared = BitConverter.ToInt32(raw, offset + 24);
            if (declared > 0 && offset + declared <= raw.Length) size = declared;
            else size = raw.Length - offset;
        }
        else
        {
            offset = 0;
        }

        return new FShaderCodeBlob { Raw = raw, BytecodeOffset = offset, BytecodeSize = size, Frequency = frequency };
    }

    private static int IndexOf(byte[] data, ReadOnlySpan<byte> pattern)
    {
        return data.AsSpan().IndexOf(pattern);
    }

    private sealed class ConditionalWeakTableCache
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IVfsFileProvider, FShaderLibraryResolver> _table = new();

        public FShaderLibraryResolver Get(IVfsFileProvider provider, Func<IVfsFileProvider, FShaderLibraryResolver> factory)
        {
            lock (_table)
            {
                if (_table.TryGetValue(provider, out var existing)) return existing;
                var created = factory(provider);
                _table.Add(provider, created);
                return created;
            }
        }
    }
}
