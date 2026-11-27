using System.IO.MemoryMappedFiles;
using System.Text;

namespace Mirror.Cloud.Objects.EditorMappings;

/* A Windows x64 image read as a file, never loaded or run.
 *
 * Addresses are the image's own preferred virtual addresses, which is what every pointer stored in
 * it already is, so nothing has to be relocated. Memory past a section's raw data (its zeroed tail,
 * where statics that are built at startup live) reads as zero unless the emulator has written it. */
internal sealed unsafe class PeImage : IDisposable
{
    public sealed record Section(string Name, ulong Address, uint VirtualSize, long RawOffset, uint RawSize)
    {
        public bool Contains(ulong address, int width = 1) =>
            address >= Address && address + (ulong) width <= Address + Math.Max(VirtualSize, RawSize);

        public bool HasRaw(ulong address, int width = 1) => address >= Address && address + (ulong) width <= Address + RawSize;
    }

    public string FilePath { get; }
    public ulong ImageBase { get; }
    public uint TimeDateStamp { get; }
    public IReadOnlyList<Section> Sections => sections;
    public Section Text { get; }

    /* Function bounds from .pdata, sorted by start */
    public ulong[] FunctionStarts { get; }
    public ulong[] FunctionEnds { get; }

    /* Exported names and where they point, for resolving another image's imports */
    public Dictionary<string, ulong> Exports { get; } = new(StringComparer.Ordinal);

    /* Import address table slots and the symbol each one is filled with at load time */
    public Dictionary<ulong, string> Imports { get; } = new();

    private readonly List<Section> sections = [];
    private readonly MemoryMappedFile file;
    private readonly MemoryMappedViewAccessor view;
    private readonly byte* data;
    private readonly long length;

    /* What the emulated startup code wrote, by 4 KiB page */
    private readonly Dictionary<ulong, byte[]> overlay = new();

    public PeImage(string path)
    {
        FilePath = path;
        file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        byte* pointer = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        data = pointer + view.PointerOffset;
        length = new FileInfo(path).Length;

        if (length < 0x200 || data[0] != 'M' || data[1] != 'Z') throw new InvalidDataException("Not a PE image");
        var pe = ReadRaw<int>(0x3C);
        if (ReadRaw<uint>(pe) != 0x00004550 || ReadRaw<ushort>(pe + 4) != 0x8664) throw new InvalidDataException("Not a Windows x86-64 image");

        var sectionCount = ReadRaw<ushort>(pe + 6);
        TimeDateStamp = ReadRaw<uint>(pe + 8);
        var optionalSize = ReadRaw<ushort>(pe + 20);
        var optional = pe + 24;
        if (ReadRaw<ushort>(optional) != 0x20B) throw new InvalidDataException("Not a PE32+ image");
        ImageBase = ReadRaw<ulong>(optional + 24);

        var table = optional + optionalSize;
        for (var index = 0; index < sectionCount; index++)
        {
            var entry = table + 40 * index;
            var name = Encoding.ASCII.GetString(new ReadOnlySpan<byte>(data + entry, 8)).TrimEnd('\0');
            var virtualSize = ReadRaw<uint>(entry + 8);
            var rva = ReadRaw<uint>(entry + 12);
            var rawSize = ReadRaw<uint>(entry + 16);
            var rawOffset = ReadRaw<uint>(entry + 20);
            if (rawOffset + (long) rawSize > length) rawSize = (uint) Math.Max(0, length - rawOffset);
            sections.Add(new Section(name, ImageBase + rva, virtualSize, rawOffset, rawSize));
        }

        Text = sections.FirstOrDefault(section => section.Name == ".text") ?? throw new InvalidDataException("No .text section");

        /* Data directories: 0 exports, 1 imports, 3 exceptions (.pdata) */
        var directories = optional + 112;
        ReadExports(ReadRaw<uint>(directories), ReadRaw<uint>(directories + 4));
        ReadImports(ReadRaw<uint>(directories + 8));

        var pdataRva = ReadRaw<uint>(directories + 24);
        var pdataSize = ReadRaw<uint>(directories + 28);
        var starts = new List<ulong>();
        var ends = new List<ulong>();
        for (uint at = 0; at + 12 <= pdataSize; at += 12)
        {
            var begin = ReadU32(ImageBase + pdataRva + at);
            var end = ReadU32(ImageBase + pdataRva + at + 4);
            if (end <= begin) continue;
            starts.Add(ImageBase + begin);
            ends.Add(ImageBase + end);
        }

        var order = Enumerable.Range(0, starts.Count).OrderBy(index => starts[index]).ToArray();
        FunctionStarts = order.Select(index => starts[index]).ToArray();
        FunctionEnds = order.Select(index => ends[index]).ToArray();
    }

    private T ReadRaw<T>(long offset) where T : unmanaged => *(T*) (data + offset);

    public Section? SectionAt(ulong address, int width = 1)
    {
        foreach (var section in sections)
        {
            if (section.Contains(address, width)) return section;
        }

        return null;
    }

    public bool IsMapped(ulong address, int width = 1) => SectionAt(address, width) is not null;

    public bool InText(ulong address) => Text.Contains(address);

    /* The span of the file behind a section's raw data */
    public ReadOnlySpan<byte> RawOf(Section section) => new(data + section.RawOffset, (int) Math.Min(section.RawSize, int.MaxValue));

    public bool TryRead(ulong address, Span<byte> destination)
    {
        var section = SectionAt(address, destination.Length);
        if (section is null) return false;

        for (var index = 0; index < destination.Length;)
        {
            var at = address + (ulong) index;
            var page = at & ~0xFFFUL;
            var inPage = (int) Math.Min((ulong) (destination.Length - index), page + 0x1000 - at);

            if (overlay.TryGetValue(page, out var written))
            {
                written.AsSpan((int) (at - page), inPage).CopyTo(destination.Slice(index, inPage));
            }
            else
            {
                for (var step = 0; step < inPage; step++)
                {
                    destination[index + step] = RawByte(at + (ulong) step);
                }
            }

            index += inPage;
        }

        return true;
    }

    /* A byte as the file has it: inside a section's raw data, or zero */
    private byte RawByte(ulong address)
    {
        foreach (var section in sections)
        {
            if (!section.HasRaw(address)) continue;
            var offset = section.RawOffset + (long) (address - section.Address);
            return offset >= 0 && offset < length ? data[offset] : (byte) 0;
        }

        return 0;
    }

    public void Write(ulong address, ReadOnlySpan<byte> source)
    {
        if (SectionAt(address, source.Length) is null) return;

        for (var index = 0; index < source.Length; index++)
        {
            var at = address + (ulong) index;
            var page = at & ~0xFFFUL;
            if (!overlay.TryGetValue(page, out var written))
            {
                written = new byte[0x1000];
                for (var step = 0; step < 0x1000; step++)
                {
                    var one = page + (ulong) step;
                    written[step] = RawByte(one);
                }

                overlay[page] = written;
            }

            written[at - page] = source[index];
        }
    }

    public T Read<T>(ulong address) where T : unmanaged
    {
        Span<byte> buffer = stackalloc byte[sizeof(T)];
        if (!TryRead(address, buffer)) throw new InvalidDataException($"Unmapped address 0x{address:X}");
        fixed (byte* pointer = buffer) return *(T*) pointer;
    }

    public bool TryRead<T>(ulong address, out T value) where T : unmanaged
    {
        Span<byte> buffer = stackalloc byte[sizeof(T)];
        if (!TryRead(address, buffer))
        {
            value = default;
            return false;
        }

        fixed (byte* pointer = buffer) value = *(T*) pointer;
        return true;
    }

    public uint ReadU32(ulong address) => Read<uint>(address);
    public ulong ReadPointer(ulong address) => Read<ulong>(address);

    public string ReadString(ulong address, bool wide = false, int limit = 512)
    {
        if (!IsMapped(address)) return string.Empty;

        var bytes = new List<byte>(64);
        for (var index = 0; index < limit; index++)
        {
            if (wide)
            {
                if (!TryRead(address + (ulong) (2 * index), out ushort unit) || unit == 0) break;
                bytes.Add((byte) unit);
                bytes.Add((byte) (unit >> 8));
            }
            else
            {
                if (!TryRead(address + (ulong) index, out byte unit) || unit == 0) break;
                bytes.Add(unit);
            }
        }

        return wide ? Encoding.Unicode.GetString(bytes.ToArray()) : Encoding.UTF8.GetString(bytes.ToArray());
    }

    /* The function a code address is in, from .pdata */
    public (ulong Start, ulong End)? FunctionAt(ulong address)
    {
        var index = Array.BinarySearch(FunctionStarts, address);
        if (index < 0) index = ~index - 1;
        if (index < 0 || address >= FunctionEnds[index]) return null;

        return (FunctionStarts[index], FunctionEnds[index]);
    }

    /* Follows jmp thunks (incremental-link and import thunks) to the code they stand for */
    public ulong FollowJumps(ulong address)
    {
        var seen = new HashSet<ulong>();
        while (InText(address) && seen.Add(address) && TryRead(address, out byte opcode))
        {
            if (opcode == 0xE9 && TryRead(address + 1, out int rel32)) address = address + 5 + (ulong) (long) rel32;
            else if (opcode == 0xFF && TryRead(address + 1, out byte modrm) && modrm == 0x25 && TryRead(address + 2, out int disp)
                     && TryRead(address + 6 + (ulong) (long) disp, out ulong target)) address = target;
            else break;
        }

        return address;
    }

    private void ReadExports(uint rva, uint size)
    {
        if (rva == 0 || size == 0) return;

        var directory = ImageBase + rva;
        var functionCount = ReadU32(directory + 20);
        var nameCount = ReadU32(directory + 24);
        var functions = ImageBase + ReadU32(directory + 28);
        var names = ImageBase + ReadU32(directory + 32);
        var ordinals = ImageBase + ReadU32(directory + 36);

        for (uint index = 0; index < nameCount; index++)
        {
            var name = ReadString(ImageBase + ReadU32(names + 4 * index), limit: 1024);
            var ordinal = Read<ushort>(ordinals + 2 * index);
            if (ordinal >= functionCount) continue;
            var target = ReadU32(functions + 4u * ordinal);
            if (target >= rva && target < rva + size) continue; // forwarded
            Exports[name] = ImageBase + target;
        }
    }

    private void ReadImports(uint rva)
    {
        if (rva == 0) return;

        for (var descriptor = ImageBase + rva; ; descriptor += 20)
        {
            var lookup = ReadU32(descriptor);
            var nameRva = ReadU32(descriptor + 12);
            var iat = ReadU32(descriptor + 16);
            if (nameRva == 0 && iat == 0) break;

            var dll = ReadString(ImageBase + nameRva);
            var thunks = ImageBase + (lookup != 0 ? lookup : iat);
            for (ulong index = 0; ; index++)
            {
                var entry = ReadPointer(thunks + 8 * index);
                if (entry == 0) break;
                if ((entry & 0x8000000000000000UL) != 0) continue; // by ordinal
                var symbol = ReadString(ImageBase + (uint) entry + 2, limit: 1024);
                Imports[ImageBase + iat + 8 * index] = dll + "!" + symbol;
            }
        }
    }

    public void Dispose()
    {
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        file.Dispose();
    }
}
