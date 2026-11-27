using System.Text;

namespace Mirror.Cloud.Objects.EditorMappings;

/* Writes reflected types as a .usmap (version 4, explicit enum values, uncompressed), the layout
 * CUE4Parse reads */
internal static class UsmapWriter
{
    public static void Write(string path, IReadOnlyDictionary<string, ReflectionReader.TypeEntry> types,
        IReadOnlyDictionary<string, List<(long Value, string Name)>> enums)
    {
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();

        int Name(string? value)
        {
            if (value is null) return -1;
            if (!names.TryGetValue(value, out var index))
            {
                index = names.Count;
                names[value] = index;
                order.Add(value);
            }

            return index;
        }

        void WriteType(BinaryWriter writer, ReflectionReader.PropertyType type)
        {
            writer.Write(type.Code);
            switch (type.Code)
            {
                case 9: // struct
                    writer.Write(Name(type.StructOrEnum));
                    break;
                case 26: // enum
                    WriteType(writer, type.Inner ?? new ReflectionReader.PropertyType(0));
                    writer.Write(Name(type.StructOrEnum));
                    break;
                case 8 or 25 or 28: // array, set, optional
                    WriteType(writer, type.Inner ?? new ReflectionReader.PropertyType(0));
                    break;
                case 24: // map
                    WriteType(writer, type.Inner ?? new ReflectionReader.PropertyType(0));
                    WriteType(writer, type.Value ?? new ReflectionReader.PropertyType(0));
                    break;
            }
        }

        using var enumData = new MemoryStream();
        using (var writer = new BinaryWriter(enumData, Encoding.UTF8, true))
        {
            foreach (var (enumName, members) in enums.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.Write(Name(enumName));
                writer.Write((ushort) members.Count);
                foreach (var (value, member) in members)
                {
                    writer.Write(value);
                    writer.Write(Name(member));
                }
            }
        }

        using var typeData = new MemoryStream();
        using (var writer = new BinaryWriter(typeData, Encoding.UTF8, true))
        {
            foreach (var (typeName, entry) in types.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.Write(Name(typeName));
                writer.Write(Name(entry.Super));
                writer.Write((ushort) entry.Fields.Sum(field => field.ArrayDim));
                writer.Write((ushort) entry.Fields.Count);

                var index = 0;
                foreach (var field in entry.Fields)
                {
                    writer.Write((ushort) index);
                    writer.Write((byte) field.ArrayDim);
                    writer.Write(Name(field.Name));
                    WriteType(writer, field.Type);
                    index += field.ArrayDim;
                }
            }
        }

        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
        {
            writer.Write((uint) order.Count);
            foreach (var value in order)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                writer.Write((ushort) bytes.Length);
                writer.Write(bytes);
            }

            writer.Write((uint) enums.Count);
            writer.Write(enumData.ToArray());
            writer.Write((uint) types.Count);
            writer.Write(typeData.ToArray());
        }

        var temporary = path + ".partial";
        using (var stream = File.Create(temporary))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((ushort) 0x30C4);
            writer.Write((byte) 4);
            writer.Write(0); // no versioning block
            writer.Write((byte) 0); // uncompressed
            writer.Write((uint) body.Length);
            writer.Write((uint) body.Length);
            writer.Write(body.ToArray());
        }

        File.Move(temporary, path, true);
    }
}
