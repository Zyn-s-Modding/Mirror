// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.Compression;
using CUE4Parse.FileProvider.Vfs;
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

    private static readonly ConditionalWeakTableCache Cache = new();

    private readonly IVfsFileProvider _provider;
    private readonly List<LoadedLibrary> _libraries = [];
    private readonly ConcurrentDictionary<(string, uint), byte[]> _groups = new();

    private FShaderLibraryResolver(IVfsFileProvider provider)
    {
        _provider = provider;

        foreach (var file in provider.Files.Keys.Where(k => k.EndsWith(".ushaderbytecode", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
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

    public IReadOnlyList<string> Libraries => _libraries.Select(l => l.Path).ToList();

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

        return 0;
    }

    private static string? PlatformTag(EShaderPlatform platform)
    {
        var name = platform.ToString();
        return name.StartsWith("SP_") ? "-" + name[3..] + "-" : null;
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
