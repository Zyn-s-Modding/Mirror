// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Text;

namespace CUE4Parse.UE4.Shaders.Dxbc;

public sealed class DxbcSignatureElement
{
    public required string SemanticName;
    public required int SemanticIndex;
    public required int SystemValue;
    public required int ComponentType;
    public required int Register;
    public required int Mask;
    public required int ReadWriteMask;

    public string Semantic => SemanticIndex > 0 || SemanticName.StartsWith("TEXCOORD", StringComparison.OrdinalIgnoreCase) ? SemanticName + SemanticIndex : SemanticName;
}

public sealed class DxbcResourceBinding
{
    public required int UniformBufferIndex;
    public required int ResourceIndex;
    public required int BindIndex;
}

public sealed class DxbcShader
{
    public uint ResourceTableBits;
    public readonly List<uint[]> ResourceMaps = [];
    public readonly List<DxbcSignatureElement> Inputs = [];
    public readonly List<DxbcSignatureElement> Outputs = [];
    public readonly List<string> UniformBufferNames = [];
    public uint[] Program = [];
    public int ProgramType;
    public int MajorVersion;
    public int MinorVersion;
    public bool IsDxil;

    public uint[] ShaderResourceViewMap => ResourceMaps.Count > 0 ? ResourceMaps[0] : [];
    public uint[] SamplerMap => ResourceMaps.Count > 1 ? ResourceMaps[1] : [];
    public uint[] UnorderedAccessViewMap => ResourceMaps.Count > 2 ? ResourceMaps[2] : [];
    public uint[] ResourceTableLayoutHashes => ResourceMaps.Count > 3 ? ResourceMaps[3] : [];
    public uint[] TextureMap => ResourceMaps.Count > 4 ? ResourceMaps[4] : [];

    public bool IsPixelShader => ProgramType == 0;

    public static DxbcShader? TryParse(byte[] raw)
    {
        var dxbc = raw.AsSpan().IndexOf("DXBC"u8);
        if (dxbc < 0) return null;

        var shader = new DxbcShader();
        shader.ParseResourceTable(raw, dxbc);
        var size = BitConverter.ToInt32(raw, dxbc + 24);
        if (size <= 0 || dxbc + size > raw.Length) size = raw.Length - dxbc;
        if (!shader.ParseContainer(raw, dxbc, size)) return null;
        shader.ParseOptionalData(raw, dxbc + size);
        return shader;
    }

    private void ParseResourceTable(byte[] raw, int end)
    {
        if (end < 4) return;
        var pos = 0;
        ResourceTableBits = BitConverter.ToUInt32(raw, pos);
        pos += 4;
        while (pos + 4 <= end)
        {
            var count = BitConverter.ToInt32(raw, pos);
            if (count < 0 || pos + 4 + count * 4 > end) break;
            pos += 4;
            var map = new uint[count];
            for (var i = 0; i < count; i++) map[i] = BitConverter.ToUInt32(raw, pos + i * 4);
            pos += count * 4;
            ResourceMaps.Add(map);
        }
    }

    public List<DxbcResourceBinding> GetBindings(uint[] map)
    {
        var result = new List<DxbcResourceBinding>();
        var seen = new HashSet<int>();
        for (var ub = 0; ub < 32 && ub < map.Length; ub++)
        {
            if ((ResourceTableBits & (1u << ub)) == 0) continue;
            var offset = (int) map[ub];
            if (offset <= 0 || offset >= map.Length || !seen.Add(offset)) continue;
            for (var i = offset; i < map.Length; i++)
            {
                var token = map[i];
                if (token == 0xFFFFFFFFu) break;
                result.Add(new DxbcResourceBinding
                {
                    UniformBufferIndex = (int) (token >> 24),
                    ResourceIndex = (int) ((token >> 8) & 0xFFFF),
                    BindIndex = (int) (token & 0xFF)
                });
            }
        }

        return result;
    }

    private bool ParseContainer(byte[] raw, int start, int size)
    {
        var chunkCount = BitConverter.ToInt32(raw, start + 28);
        if (chunkCount is < 0 or > 64) return false;

        for (var i = 0; i < chunkCount; i++)
        {
            var chunk = start + BitConverter.ToInt32(raw, start + 32 + i * 4);
            if (chunk + 8 > start + size) continue;
            var fourCc = Encoding.ASCII.GetString(raw, chunk, 4);
            var chunkSize = BitConverter.ToInt32(raw, chunk + 4);
            var data = chunk + 8;
            if (data + chunkSize > raw.Length) continue;

            switch (fourCc)
            {
                case "ISGN":
                    ParseSignature(raw, data, Inputs, false);
                    break;
                case "OSGN":
                    ParseSignature(raw, data, Outputs, false);
                    break;
                case "ISG1":
                    ParseSignature(raw, data, Inputs, true);
                    break;
                case "OSG1":
                    ParseSignature(raw, data, Outputs, true);
                    break;
                case "SHEX":
                case "SHDR":
                {
                    var count = chunkSize / 4;
                    Program = new uint[count];
                    Buffer.BlockCopy(raw, data, Program, 0, count * 4);
                    if (count > 0)
                    {
                        ProgramType = (int) (Program[0] >> 16);
                        MajorVersion = (int) ((Program[0] >> 4) & 0xF);
                        MinorVersion = (int) (Program[0] & 0xF);
                    }
                    break;
                }
                case "DXIL":
                    IsDxil = true;
                    break;
                case "RDEF":
                    ParseRdef(raw, data, chunkSize);
                    break;
            }
        }

        return Program.Length > 1 || IsDxil;
    }

    private static void ParseSignature(byte[] raw, int data, List<DxbcSignatureElement> target, bool extended)
    {
        var count = BitConverter.ToInt32(raw, data);
        if (count is < 0 or > 128) return;
        var stride = extended ? 32 : 24;
        for (var i = 0; i < count; i++)
        {
            var e = data + 8 + i * stride;
            if (extended) e += 4;
            var nameOffset = BitConverter.ToInt32(raw, e);
            var semanticIndex = BitConverter.ToInt32(raw, e + 4);
            var systemValue = BitConverter.ToInt32(raw, e + 8);
            var componentType = BitConverter.ToInt32(raw, e + 12);
            var register = BitConverter.ToInt32(raw, e + 16);
            var mask = raw[e + 20];
            var rw = raw[e + 21];

            var nameStart = data + nameOffset;
            var nameEnd = nameStart;
            while (nameEnd < raw.Length && raw[nameEnd] != 0) nameEnd++;

            target.Add(new DxbcSignatureElement
            {
                SemanticName = Encoding.ASCII.GetString(raw, nameStart, nameEnd - nameStart),
                SemanticIndex = semanticIndex,
                SystemValue = systemValue,
                ComponentType = componentType,
                Register = register,
                Mask = mask,
                ReadWriteMask = rw
            });
        }
    }

    private void ParseOptionalData(byte[] raw, int start)
    {
        var pos = start;
        var end = raw.Length - 4;
        while (pos + 5 <= end)
        {
            var key = raw[pos];
            var size = BitConverter.ToInt32(raw, pos + 1);
            if (size < 0 || pos + 5 + size > raw.Length) break;
            var data = pos + 5;

            if (key == (byte) 'u')
            {
                var p = data;
                var count = BitConverter.ToInt32(raw, p);
                p += 4;
                for (var i = 0; i < count && p + 4 <= data + size; i++)
                {
                    var len = BitConverter.ToInt32(raw, p);
                    p += 4;
                    if (len < 0 || p + len > data + size) break;
                    /* A slot no uniform buffer is bound to has an empty name, and is kept so the slots
                     * after it keep their indices */
                    UniformBufferNames.Add(len == 0 ? "" : Encoding.ASCII.GetString(raw, p, len).TrimEnd('\0'));
                    p += len;
                }
            }

            pos = data + size;
        }
    }

    public readonly List<(string Name, int BindPoint)> RdefConstantBuffers = [];

    private void ParseRdef(byte[] raw, int data, int chunkSize)
    {
        if (chunkSize < 16) return;
        var cbCount = BitConverter.ToInt32(raw, data);
        var cbOffset = BitConverter.ToInt32(raw, data + 4);
        if (cbCount < 0 || cbCount > 256) return;
        if (cbOffset < 0 || data + cbOffset + cbCount * 24 > raw.Length) return;

        var bindingCount = BitConverter.ToInt32(raw, data + 8);
        var bindingOffset = BitConverter.ToInt32(raw, data + 12);
        if (bindingCount < 0 || bindingCount > 1024) return;
        if (bindingOffset < 0 || data + bindingOffset + bindingCount * 32 > raw.Length) return;

        var cbNames = new Dictionary<string, bool>();
        for (var i = 0; i < cbCount; i++)
        {
            var entry = data + cbOffset + i * 24;
            if (entry + 24 > raw.Length) break;
            var nameOffset = BitConverter.ToInt32(raw, entry);
            var nameStart = data + nameOffset;
            if (nameStart < 0 || nameStart >= raw.Length) continue;
            var nameEnd = nameStart;
            while (nameEnd < raw.Length && raw[nameEnd] != 0) nameEnd++;
            cbNames[Encoding.ASCII.GetString(raw, nameStart, nameEnd - nameStart)] = true;
        }

        for (var i = 0; i < bindingCount; i++)
        {
            var entry = data + bindingOffset + i * 32;
            if (entry + 32 > raw.Length) break;
            var nameOffset = BitConverter.ToInt32(raw, entry);
            var type = BitConverter.ToInt32(raw, entry + 4);
            if (type != 0) continue; // 0 = D3D_SIT_CBUFFER
            var bindPoint = BitConverter.ToInt32(raw, entry + 20);
            var nameStart = data + nameOffset;
            if (nameStart < 0 || nameStart >= raw.Length) continue;
            var nameEnd = nameStart;
            while (nameEnd < raw.Length && raw[nameEnd] != 0) nameEnd++;
            var name = Encoding.ASCII.GetString(raw, nameStart, nameEnd - nameStart);
            RdefConstantBuffers.Add((name, bindPoint));
        }
    }

    public int FindUniformBuffer(string name)
    {
        var index = UniformBufferNames.FindIndex(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) return index;
        foreach (var (cbName, bindPoint) in RdefConstantBuffers)
        {
            if (cbName.Equals(name, StringComparison.OrdinalIgnoreCase))
                return bindPoint;
        }
        return -1;
    }
}
