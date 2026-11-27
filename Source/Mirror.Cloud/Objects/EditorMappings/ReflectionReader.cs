using System.Text.RegularExpressions;

namespace Mirror.Cloud.Objects.EditorMappings;

/* What an editor image says its reflected types are.
 *
 * Every class, struct and enum is registered by a small generated function that hands a table of
 * parameters (its name, its parent, its property list) to the engine's constructor for that kind.
 * Those calls are found by their shape (the parameter table's address loaded into the second
 * argument register just before an indirect or direct call), grouped by what they call, and each
 * group is recognised by whether its tables read as classes, structs or enums.
 *
 * The tables are the engine's UECodeGen_Private parameter structs, whose layout has changed between
 * engine versions. Nothing in the image says which version it is, so every layout the reader knows
 * is a candidate, and the image's own tables decide: a struct header is read whichever way it
 * holds, and the layouts of property records and enum headers are picked once per image, as the one
 * under which the most of its tables read (DetectPropertyLayout, DetectEnumLayout).
 *
 * Some editors build part of these tables when the program starts rather than writing them into
 * the file: a record that points at a function in another module is filled in by startup code. That
 * code is found by what it writes and run through a small emulator, so the records read as they
 * would in memory. */
internal sealed partial class ReflectionReader
{
    public sealed record Field(string Name, int ArrayDim, PropertyType Type, bool EditorOnly);

    public sealed record PropertyType(byte Code, string? StructOrEnum = null, PropertyType? Inner = null, PropertyType? Value = null);

    public sealed record TypeEntry(string Name, string? Super, List<Field> Fields);

    public const ulong ImportTokenBase = 0x7FFF000000000000UL;
    private const ulong EditorOnlyProperty = 0x0000000800000000UL;

    /* EPropertyGenFlags -> usmap EPropertyType */
    private static readonly Dictionary<int, byte> PropertyTypes = new()
    {
        [0x00] = 0, [0x01] = 23, [0x02] = 22, [0x03] = 2, [0x04] = 21, [0x05] = 20,
        [0x06] = 19, [0x07] = 18, [0x0A] = 3, [0x0B] = 7, [0x0C] = 1, [0x0D] = 17,
        [0x0E] = 14, [0x0F] = 15, [0x10] = 17, [0x11] = 4, [0x12] = 4, [0x13] = 12,
        [0x14] = 5, [0x15] = 10, [0x16] = 8, [0x17] = 24, [0x18] = 25, [0x19] = 9,
        [0x1A] = 6, [0x1B] = 13, [0x1C] = 13, [0x1D] = 11, [0x1E] = 26, [0x1F] = 27,
        [0x20] = 7, [0x21] = 28, [0x22] = 29, [0x23] = 30
    };

    private readonly PeImage image;
    private readonly Func<ulong, string?>? resolveImport;

    /* Generated Z_Construct function -> the type it registers */
    public Dictionary<ulong, string> StructFunctions { get; } = new();
    public Dictionary<ulong, string> EnumFunctions { get; } = new();
    public Dictionary<ulong, string> ClassFunctions { get; } = new();

    public Dictionary<string, List<(long Value, string Name)>> Enums { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, TypeEntry> Types { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Unresolved { get; } = new(StringComparer.Ordinal);
    public List<string> Log { get; } = [];

    /* Where a property record keeps its ArrayDim and the struct or enum it refers to. Every record
     * starts with its name, rep notify name, property flags, gen flags and object flags. Engines that
     * give reflected properties setters and getters put those two pointers next, and the rest after
     * them; others go straight on. */
    private sealed record PropertyLayout(string Name, int ArrayDimAt, int TypeReferenceAt);

    private static readonly PropertyLayout[] PropertyLayouts =
    [
        new("setter and getter", 48, 56),
        new("no setter or getter", 32, 40)
    ];

    /* Where an enum's parameters keep how many enumerators it has: an int16 after the object flags in
     * the compact layout, an int32 ahead of them in the plain one */
    private sealed record EnumLayout(string Name, int CountAt, bool Wide);

    private static readonly EnumLayout[] EnumLayouts =
    [
        new("compact", 44, false),
        new("plain", 40, true)
    ];

    private PropertyLayout propertyLayout = PropertyLayouts[0];
    private EnumLayout enumLayout = EnumLayouts[0];

    private readonly List<(ulong Function, ulong Params)> structCalls = [];
    private readonly List<(ulong Function, ulong Params)> enumCalls = [];
    private readonly List<(ulong Function, ulong Params)> classCalls = [];

    public ReflectionReader(PeImage image, Func<ulong, string?>? resolveImport = null)
    {
        this.image = image;
        this.resolveImport = resolveImport;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierPattern();

    private static bool IsIdentifier(string text) => text.Length > 0 && IdentifierPattern().IsMatch(text);

    /* ---------------------------------------------------------------- finding the registrations */

    public void FindRegistrations()
    {
        var text = image.RawOf(image.Text);
        var groups = new Dictionary<ulong, List<(ulong Function, ulong Params)>>();

        for (var at = 0; at + 7 < text.Length; at++)
        {
            /* lea rdx, [rip+disp32] */
            if (text[at] != 0x48 || text[at + 1] != 0x8D || text[at + 2] != 0x15) continue;

            var lea = image.Text.Address + (ulong) at;
            var parameters = lea + 7 + (ulong) (long) BitConverter.ToInt32(text.Slice(at + 3, 4));
            if (!image.IsMapped(parameters, 8) || image.InText(parameters)) continue;

            /* The call it feeds, within a few instructions */
            ulong? target = null;
            for (var look = at + 7; look < at + 7 + 24 && look + 6 <= text.Length; look++)
            {
                if (text[look] == 0xFF && text[look + 1] == 0x15)
                {
                    var slot = image.Text.Address + (ulong) look + 6 + (ulong) (long) BitConverter.ToInt32(text.Slice(look + 2, 4));
                    if (image.TryRead(slot, out ulong pointee) && image.InText(pointee)) target = image.FollowJumps(pointee);
                    else if (image.Imports.ContainsKey(slot)) target = slot;
                    break;
                }

                if (text[look] is 0xE8 or 0xE9)
                {
                    var callee = image.Text.Address + (ulong) look + 5 + (ulong) (long) BitConverter.ToInt32(text.Slice(look + 1, 4));
                    if (image.InText(callee))
                    {
                        target = image.FollowJumps(callee);
                        break;
                    }
                }
            }

            if (target is not { } key) continue;
            if (image.FunctionAt(lea) is not { } function) continue;

            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add((function.Start, parameters));
        }

        /* Each kind of registration is the one large group whose tables read as that kind */
        foreach (var (_, calls) in groups.Where(group => group.Value.Count >= 32).OrderByDescending(group => group.Value.Count))
        {
            var sample = calls.Take(96).ToList();
            var structs = sample.Count(call => ReadStructHeader(call.Params) is not null);
            var enums = sample.Count(call => EnumLayouts.Any(layout => ReadEnumHeader(call.Params, layout) is not null));
            var classes = sample.Count(call => ReadClassHeader(call.Params) is not null);
            var need = sample.Count * 0.9;

            if (structs >= need && structCalls.Count == 0) structCalls.AddRange(calls);
            else if (enums >= need && enumCalls.Count == 0) enumCalls.AddRange(calls);
            else if (classes >= need && classCalls.Count == 0) classCalls.AddRange(calls);
        }

        Log.Add($"{Path.GetFileName(image.FilePath)}: {structCalls.Count} struct, {enumCalls.Count} enum and {classCalls.Count} class registrations");
    }

    /* ---------------------------------------------------------------- reading the tables */

    private sealed record StructHeader(string Name, ulong Super, ulong Properties, int Count);
    private sealed record EnumHeader(string Name, ulong Entries, int Count);
    private sealed record ClassHeader(string Name, ulong Function, ulong Dependencies, int DependencyCount, ulong Properties, int Count);

    /* The name is at 24 in every layout. What follows is one of: the property array, then an int32
     * count and the size (24 bits) and alignment (8 bits) packed together; the property array, then
     * an int16 count, uint16 size and uint8 alignment; or the size and alignment as two pointer-wide
     * values, then the property array and an int32 count. Each layout's numbers only hold in that
     * layout, so each record is read whichever way it holds. */
    private StructHeader? ReadStructHeader(ulong at)
    {
        if (!image.TryRead(at + 24, out ulong namePointer)) return null;
        var name = image.ReadString(namePointer, limit: 256);
        if (!IsIdentifier(name)) return null;

        static bool IsAlignment(ulong align) => align is 1 or 2 or 4 or 8 or 16 or 32 or 64;
        bool Holds(ulong properties, long count) => count is >= 0 and <= 4096 && (count == 0 || image.IsMapped(properties, 8));

        StructHeader With(ulong properties, int count)
        {
            image.TryRead(at + 8, out ulong super);
            return new StructHeader(name, super, properties, count);
        }

        if (image.TryRead(at + 32, out ulong properties))
        {
            if (image.TryRead(at + 40, out int count) && image.TryRead(at + 44, out uint sizeAndAlign)
                && sizeAndAlign >> 24 is var align && IsAlignment(align) && (sizeAndAlign & 0xFFFFFF) > 0 && Holds(properties, count))
            {
                return With(properties, count);
            }

            if (image.TryRead(at + 40, out short shortCount) && image.TryRead(at + 42, out ushort shortSize) && image.TryRead(at + 44, out byte shortAlign)
                && shortSize > 0 && IsAlignment(shortAlign) && Holds(properties, shortCount))
            {
                return With(properties, shortCount);
            }
        }

        if (image.TryRead(at + 32, out ulong size) && image.TryRead(at + 40, out ulong alignment)
            && image.TryRead(at + 48, out ulong laterProperties) && image.TryRead(at + 56, out int laterCount)
            && size is > 0 and <= 0xFFFFFF && IsAlignment(alignment) && Holds(laterProperties, laterCount))
        {
            return With(laterProperties, laterCount);
        }

        return null;
    }

    private EnumHeader? ReadEnumHeader(ulong at) => ReadEnumHeader(at, enumLayout);

    private EnumHeader? ReadEnumHeader(ulong at, EnumLayout layout)
    {
        if (!image.TryRead(at + 16, out ulong namePointer) || !image.TryRead(at + 32, out ulong entries)) return null;

        int count;
        if (layout.Wide)
        {
            if (!image.TryRead(at + (ulong) layout.CountAt, out count)) return null;
        }
        else
        {
            if (!image.TryRead(at + (ulong) layout.CountAt, out short shortCount)) return null;
            count = shortCount;
        }

        var name = image.ReadString(namePointer, limit: 256);
        if (!IsIdentifier(name) || count is <= 0 or > 8192 || !image.IsMapped(entries, 16)) return null;

        return new EnumHeader(name, entries, count);
    }

    /* An enum's members, as many as read, and whether all of them read as members */
    private List<(long Value, string Name)> ReadEnumMembers(EnumHeader header, out bool whole)
    {
        var members = new List<(long, string)>();
        whole = true;

        for (var index = 0; index < header.Count; index++)
        {
            var entry = header.Entries + 16UL * (ulong) index;
            if (!image.TryRead(entry, out ulong memberName) || !image.TryRead(entry + 8, out long value))
            {
                whole = false;
                break;
            }

            var member = image.ReadString(memberName, limit: 256);
            var separator = member.LastIndexOf("::", StringComparison.Ordinal);
            var shortName = separator >= 0 ? member[(separator + 2)..] : member;
            if (!IsIdentifier(shortName)) whole = false;
            members.Add((value, shortName));
        }

        return members;
    }

    private ClassHeader? ReadClassHeader(ulong at)
    {
        if (!image.TryRead(at, out ulong function) || !image.InText(function)) return null;
        if (!image.TryRead(at + 24, out ulong dependencies) || !image.TryRead(at + 40, out ulong properties) || !image.TryRead(at + 56, out uint counts)) return null;

        var count = (int) ((counts >> 15) & 0x7FF);
        if (count > 0 && !image.IsMapped(properties, 8)) return null;

        var name = ClassName(function);
        return name is null ? null : new ClassHeader(name, image.FollowJumps(function), dependencies, (int) (counts & 15), properties, count);
    }

    /* A class's name is the wide string its construct (or StaticClass) function passes in rdx */
    private string? ClassName(ulong function)
    {
        var start = image.FollowJumps(function);
        if (image.FunctionAt(start) is not { } bounds) return null;

        for (var at = bounds.Start; at + 7 <= bounds.End;)
        {
            if (!X64.Decode(image, at, out var instruction) || instruction.Length == 0) break;
            if (instruction.Map == 0 && instruction.Opcode == 0x8D && instruction.RipRelative && instruction.Reg == 2)
            {
                var target = at + (ulong) instruction.Length + (ulong) instruction.Displacement;
                var name = image.ReadString(target, wide: true, limit: 256);
                if (IsIdentifier(name)) return name;
            }

            at += (ulong) instruction.Length;
        }

        return null;
    }

    /* ---------------------------------------------------------------- startup code */

    /* Fills in the records the image builds at startup. Ranges needed are found from the tables
     * read so far, their writers from a scan of the code, and the reading repeats until nothing
     * new turns up. */
    public void EmulateStartupTables()
    {
        var emulated = new HashSet<ulong>();
        var emulator = new X64Emulator(image);

        for (var round = 0; round < 4; round++)
        {
            var wanted = new HashSet<ulong>();
            void Want(ulong address, int bytes)
            {
                if (address == 0 || !IsZeroFill(address)) return;
                for (ulong slot = address >> 3; slot <= (address + (ulong) bytes - 1) >> 3; slot++) wanted.Add(slot);
            }

            foreach (var (_, parameters) in structCalls.Concat(enumCalls).Concat(classCalls)) Want(parameters, 96);
            foreach (var (_, parameters) in structCalls)
            {
                if (ReadStructHeader(parameters) is not { } header) continue;
                WantProperties(header.Properties, header.Count, Want);
            }

            foreach (var (_, parameters) in classCalls)
            {
                if (ReadClassHeader(parameters) is not { } header) continue;
                Want(header.Dependencies, 8 * Math.Max(1, header.DependencyCount));
                WantProperties(header.Properties, header.Count, Want);
            }

            /* Only the slots not filled in yet */
            wanted.RemoveWhere(slot => written.Contains(slot));
            if (wanted.Count == 0) break;

            var writers = FindWriters(wanted).Where(emulated.Add).ToList();
            Log.Add($"round {round + 1}: {wanted.Count} unfilled slots, {writers.Count} startup functions to run");
            if (writers.Count == 0) break;

            foreach (var function in writers)
            {
                if (image.FunctionAt(function) is { } bounds) emulator.Run(bounds.Start, bounds.End);
            }

            foreach (var slot in wanted)
            {
                if (image.TryRead(slot << 3, out ulong value) && value != 0) written.Add(slot);
            }
        }

        Log.Add($"emulated {emulated.Count} startup functions, {emulator.Instructions} instructions, {emulator.Stores} stores");
    }

    private readonly HashSet<ulong> written = [];

    private void WantProperties(ulong array, int count, Action<ulong, int> want)
    {
        if (count <= 0) return;
        want(array, 8 * count);
        for (var index = 0; index < count; index++)
        {
            if (image.TryRead(array + 8UL * (ulong) index, out ulong record) && record != 0) want(record, 72);
        }
    }

    /* Memory a section has room for but no bytes in the file: zero until startup code writes it */
    private bool IsZeroFill(ulong address)
    {
        var section = image.SectionAt(address);
        return section is not null && !section.HasRaw(address);
    }

    /* Functions holding a rip-relative store into any of the wanted 8-byte slots */
    private HashSet<ulong> FindWriters(HashSet<ulong> wanted)
    {
        var text = image.RawOf(image.Text);
        var functions = new HashSet<ulong>();

        for (var at = 0; at + 8 < text.Length; at++)
        {
            /* Store forms whose ModRM byte is rip-relative (mod 00, rm 101) */
            var opcodeAt = at;
            var b = text[opcodeAt];
            if (b is 0x66 or 0xF3 or 0xF2) opcodeAt++;
            if (text[opcodeAt] is >= 0x40 and <= 0x4F) opcodeAt++;
            b = text[opcodeAt];

            int modrmAt;
            if (b is 0x89 or 0x88 or 0xC7 or 0xC6) modrmAt = opcodeAt + 1;
            else if (b == 0x0F && text[opcodeAt + 1] is 0x11 or 0x29 or 0x7F or 0xD6) modrmAt = opcodeAt + 2;
            else if (b == 0xC5 && text[opcodeAt + 2] is 0x11 or 0x29 or 0x7F or 0xD6) modrmAt = opcodeAt + 3;
            else continue;

            if ((text[modrmAt] & 0xC7) != 0x05) continue;

            var address = image.Text.Address + (ulong) at;
            if (!X64.Decode(image, address, out var instruction) || !instruction.RipRelative) continue;

            var target = address + (ulong) instruction.Length + (ulong) instruction.Displacement;
            if (!wanted.Contains(target >> 3) && !wanted.Contains((target + 7) >> 3)) continue;

            if (image.FunctionAt(address) is { } function) functions.Add(function.Start);
        }

        return functions;
    }

    /* ---------------------------------------------------------------- telling the layouts apart */

    /* The enum header layout is the one under which the most of a sample of this image's enums read
     * whole and end on a _MAX member, which most enums have. Read with the wrong count, every enum
     * takes the same number out of its object flags, and reading that many members runs past most of
     * them. The first layout keeps a tie. */
    private void DetectEnumLayout()
    {
        var sample = enumCalls.Take(512).ToList();
        if (sample.Count == 0) return;

        int Score(EnumLayout layout) => sample.Count(call =>
            ReadEnumHeader(call.Params, layout) is { } header && ReadEnumMembers(header, out var whole) is { Count: > 0 } members &&
            whole && members[^1].Name.EndsWith("_MAX", StringComparison.Ordinal));

        var scores = EnumLayouts.Select(layout => (Layout: layout, Score: Score(layout))).ToList();
        enumLayout = scores.Aggregate((best, next) => next.Score > best.Score ? next : best).Layout;
        Log.Add($"enum layout: {enumLayout.Name} ({string.Join(", ", scores.Select(pair => $"{pair.Layout.Name} {pair.Score}"))} of {sample.Count})");
    }

    /* The property record layout is the one under which the most of a sample of this image's records
     * read: an ArrayDim from 1 to 255, a gen flags kind the reader knows, and, for a struct or enum
     * property, a reference that leads to a struct or enum some image registers. In the other layout
     * the ArrayDim is read out of a pointer or a count and the reference out of something else, so
     * next to none hold. The first layout keeps a tie. Run once every image's functions are indexed,
     * since a reference can lead into another image. */
    private void DetectPropertyLayout()
    {
        var records = new List<ulong>();
        foreach (var (_, parameters) in structCalls.Concat(classCalls))
        {
            if (records.Count >= 2048) break;

            var (array, count) = ReadStructHeader(parameters) is { } structHeader ? (structHeader.Properties, structHeader.Count)
                : ReadClassHeader(parameters) is { } classHeader ? (classHeader.Properties, classHeader.Count)
                : (0UL, 0);

            for (var index = 0; index < count && index < 16; index++)
            {
                if (image.TryRead(array + 8UL * (ulong) index, out ulong record) && record != 0) records.Add(record);
            }
        }

        if (records.Count == 0) return;

        bool Holds(ulong at, PropertyLayout layout)
        {
            if (!image.TryRead(at, out ulong namePointer) || !IsIdentifier(image.ReadString(namePointer, limit: 256))) return false;
            if (!image.TryRead(at + 24, out byte flags) || !PropertyTypes.ContainsKey(flags & 0x3F)) return false;
            if (!image.TryRead(at + (ulong) layout.ArrayDimAt, out ushort arrayDim) || arrayDim is < 1 or > 255) return false;

            var kind = flags & 0x3F;
            if (kind is not (0x19 or 0x1E)) return true;
            if (!image.TryRead(at + (ulong) layout.TypeReferenceAt, out ulong reference)) return false;

            return ResolveFunction(reference, kind == 0x19 ? StructFunctions : EnumFunctions) is not null;
        }

        var scores = PropertyLayouts.Select(layout => (Layout: layout, Score: records.Count(record => Holds(record, layout)))).ToList();
        propertyLayout = scores.Aggregate((best, next) => next.Score > best.Score ? next : best).Layout;
        Log.Add($"property layout: {propertyLayout.Name} ({string.Join(", ", scores.Select(pair => $"{pair.Layout.Name} {pair.Score}"))} of {records.Count})");
    }

    /* ---------------------------------------------------------------- building the types */

    /* Which generated function registers which type, before any type is built, so references
     * into this image from another one resolve whichever image is read first */
    public void IndexFunctions()
    {
        DetectEnumLayout();

        foreach (var (function, parameters) in structCalls)
        {
            if (ReadStructHeader(parameters) is { } header) StructFunctions.TryAdd(function, header.Name);
        }

        foreach (var (function, parameters) in enumCalls)
        {
            if (ReadEnumHeader(parameters) is not { } header) continue;
            EnumFunctions.TryAdd(function, header.Name);

            Enums.TryAdd(header.Name, ReadEnumMembers(header, out _));
        }

        foreach (var (_, parameters) in classCalls)
        {
            if (ReadClassHeader(parameters) is { } header) ClassFunctions.TryAdd(header.Function, header.Name);
        }
    }

    public void ReadTypes()
    {
        DetectPropertyLayout();

        foreach (var (_, parameters) in structCalls)
        {
            if (ReadStructHeader(parameters) is not { } header) continue;
            var super = header.Super != 0 ? ResolveFunction(header.Super, StructFunctions) ?? Unknown($"{header.Name} parent") : null;
            AddType(header.Name, super, header.Properties, header.Count);
        }

        foreach (var (_, parameters) in classCalls)
        {
            if (ReadClassHeader(parameters) is not { } header) continue;
            string? super = null;
            if (header.DependencyCount > 1 && image.TryRead(header.Dependencies, out ulong parent) && parent != 0)
            {
                super = ResolveFunction(parent, ClassFunctions);
                if (super == header.Name) super = null;
                super ??= Unknown($"{header.Name} parent");
            }

            AddType(header.Name, super, header.Properties, header.Count);
        }

        Log.Add($"{Types.Count} types, {Enums.Count} enums, {Unresolved.Count} unresolved references");
    }

    private string Unknown(string what)
    {
        Unresolved.Add(what);
        return "__UnresolvedEditorType";
    }

    private void AddType(string name, string? super, ulong properties, int count)
    {
        try
        {
            var fields = ReadProperties(name, properties, count);
            Types.TryAdd(name, new TypeEntry(name, super, fields));
        }
        catch (InvalidDataException exception)
        {
            Unresolved.Add($"{name}: {exception.Message}");
        }
    }

    /* A generated function of this image, of any kind, by address */
    public string? NameOfFunction(ulong address)
    {
        var function = image.FollowJumps(address);
        foreach (var table in new[] { StructFunctions, EnumFunctions, ClassFunctions })
        {
            if (table.TryGetValue(function, out var name)) return name;
            if (image.FunctionAt(function) is { } bounds && table.TryGetValue(bounds.Start, out name)) return name;
        }

        return null;
    }

    /* A type function stored in a record: one of this image's, or an import resolved through the image that exports it */
    private string? ResolveFunction(ulong pointer, Dictionary<ulong, string> table)
    {
        if (pointer >= ImportTokenBase && pointer < ImportTokenBase + 0x100000000UL)
        {
            return resolveImport?.Invoke(image.ImageBase + (pointer - ImportTokenBase));
        }

        var function = image.FollowJumps(pointer);
        if (table.TryGetValue(function, out var name)) return name;
        if (image.FunctionAt(function) is { } bounds && table.TryGetValue(bounds.Start, out name)) return name;

        return null;
    }

    private List<Field> ReadProperties(string owner, ulong array, int count)
    {
        var descriptors = new Stack<ulong>();
        for (var index = 0; index < count; index++)
        {
            descriptors.Push(image.ReadPointer(array + 8UL * (ulong) index));
        }

        Field Read()
        {
            if (descriptors.Count == 0) throw new InvalidDataException($"{owner}: container property without its inner property");
            var at = descriptors.Pop();
            var name = image.ReadString(image.ReadPointer(at), limit: 256);
            var kind = image.Read<byte>(at + 24) & 0x3F;
            var width = image.Read<ushort>(at + (ulong) propertyLayout.ArrayDimAt);
            if (!IsIdentifier(name) || !PropertyTypes.TryGetValue(kind, out var code) || width is < 1 or > 255)
            {
                throw new InvalidDataException($"{owner}.{(IsIdentifier(name) ? name : "?")}: unreadable property record (kind 0x{kind:X2}, width {width})");
            }

            var type = new PropertyType(code);
            if (kind == 0x19)
            {
                var structFunction = image.ReadPointer(at + (ulong) propertyLayout.TypeReferenceAt);
                var structName = ResolveFunction(structFunction, StructFunctions);
                if (structName is null) Unresolved.Add($"{owner}.{name} struct (0x{structFunction:X}, record 0x{at:X})");
                type = type with { StructOrEnum = structName ?? "__UnresolvedEditorStruct" };
            }
            else if (kind == 0x1E || (kind == 0 && image.ReadPointer(at + (ulong) propertyLayout.TypeReferenceAt) != 0))
            {
                var enumName = ResolveFunction(image.ReadPointer(at + (ulong) propertyLayout.TypeReferenceAt), EnumFunctions);
                if (enumName is null) Unresolved.Add($"{owner}.{name} enum");
                type = new PropertyType(26, enumName, kind == 0x1E ? Read().Type : new PropertyType(0));
            }
            else if (kind is 0x16 or 0x18 or 0x21)
            {
                type = type with { Inner = Read().Type };
            }
            else if (kind == 0x17)
            {
                var key = Read().Type;
                var value = Read().Type;
                type = type with { Inner = key, Value = value };
            }

            var editorOnly = (image.Read<ulong>(at + 16) & EditorOnlyProperty) != 0;
            return new Field(name, width, type, editorOnly);
        }

        var ordered = new List<Field>();
        while (descriptors.Count > 0) ordered.Add(Read());
        ordered.Reverse();
        return ordered;
    }
}
