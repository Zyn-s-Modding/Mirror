using System.Buffers.Binary;
using CUE4Parse.UE4.Assets.Exports.EdGraph;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Exceptions;
using CUE4Parse.UE4.Objects.Core.i18N;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.Engine.EdGraph;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;

namespace Mirror.Cloud.Objects;

internal static class GraphPinReader
{
    private const int ReferenceSize = sizeof(int) + FGuid.Size;
    private const int OwningHeaderSize = sizeof(int) * 2 + ReferenceSize * 2;
    private const int MaxExportBytes = 512 * 1024;

    public static bool TryRead(FAssetArchive archive, long start, long propertiesEnd, long end,
        string nodePath, out UEdGraphPinReference?[] pins)
    {
        pins = [];
        if (archive.Owner is null || end <= start || end - start > MaxExportBytes || end > archive.Length) return false;

        // The bounded archive keeps a failed pin read inside this node export.
        archive.Position = start;
        var data = archive.ReadBytes((int) (end - start));
        var bounded = new FAssetArchive(new FByteArchive(archive.Name, data, archive.Versions), archive.Owner);
        // Optional editor segments may retain the editor pin fields with PKG_FilterEditorOnly set.
        var editorFields = !archive.IsFilterEditorOnly || archive.Name.EndsWith(".o.uasset", StringComparison.OrdinalIgnoreCase);

        if (propertiesEnd >= start && propertiesEnd <= end - sizeof(int) &&
            TryReadAt(bounded, (int) (propertiesEnd - start), editorFields, nodePath, out pins))
        {
            archive.Position = start + bounded.Position;
            return true;
        }

        if (!archive.HasUnversionedProperties) return false;

        // The owning-pin format repeats its owner index and GUID before every full pin.
        // Find the first array that accounts for the entire tail. A pin's flags can
        // look like a count for a shorter suffix of the same array.
        for (var offset = 0; offset + OwningHeaderSize <= data.Length; offset++)
        {
            var remaining = data.AsSpan(offset);
            var count = BinaryPrimitives.ReadInt32LittleEndian(remaining);
            if (count <= 0 || count > (remaining.Length - sizeof(int)) / sizeof(int)
                || BinaryPrimitives.ReadInt32LittleEndian(remaining[4..]) != 0
                || !remaining.Slice(8, ReferenceSize).SequenceEqual(remaining.Slice(8 + ReferenceSize, ReferenceSize))) continue;

            var ownerIndex = BinaryPrimitives.ReadInt32LittleEndian(remaining[8..]);
            if (!OwnsPins(bounded, ownerIndex, nodePath)) continue;

            if ((!TryReadAt(bounded, offset, editorFields, nodePath, out var candidate) || bounded.Position != bounded.Length)
                && (!TryReadAt(bounded, offset, !editorFields, nodePath, out candidate) || bounded.Position != bounded.Length)) continue;

            pins = candidate;
            archive.Position = end;
            return true;
        }

        return false;
    }

    private static bool OwnsPins(FAssetArchive archive, int ownerIndex, string path) =>
        ownerIndex > 0 && ownerIndex <= archive.Owner!.ExportMapLength
        && string.Equals(new FPackageIndex(archive, ownerIndex).ResolvedObject?.GetPathName(), path, StringComparison.OrdinalIgnoreCase);

    private static bool TryReadAt(FAssetArchive archive, int offset, bool editorFields, string nodePath,
        out UEdGraphPinReference?[] pins)
    {
        archive.Position = offset;
        pins = [];
        try
        {
            var count = ReadCount(archive);
            if (count == 0) return archive.Position == archive.Length;

            var result = new UEdGraphPinReference?[count];
            var owner = 0;
            var ids = new HashSet<FGuid>();
            for (var index = 0; index < count; index++)
            {
                if (archive.ReadBoolean()) continue;

                var reference = new UEdGraphPinReference(archive);
                if (owner == 0)
                {
                    owner = reference.OwningNode.Index;
                    if (!OwnsPins(archive, owner, nodePath)) return false;
                }

                if (reference.OwningNode.Index != owner || !reference.PinId.IsValid() || !ids.Add(reference.PinId)) return false;
                var pin = new SerializedPin(archive, editorFields);
                if (pin.OwningNode.Index != owner || pin.PinId != reference.PinId || pin.Direction is not (EEdGraphPinDirection.EGPD_Input or EEdGraphPinDirection.EGPD_Output)) return false;
                result[index] = pin;
            }

            if (owner == 0 || archive.Position > archive.Length) return false;
            pins = result;
            return true;
        }
        catch (Exception exception) when (exception is ParserException or ArgumentException or IndexOutOfRangeException or EndOfStreamException or OverflowException)
        {
            return false;
        }
    }

    private static int ReadCount(FAssetArchive archive)
    {
        var count = archive.Read<int>();
        if (count < 0 || count > (archive.Length - archive.Position) / sizeof(int))
            throw new ParserException(archive, "Invalid graph pin array length");
        return count;
    }

    private static UEdGraphPinReference? ReadReference(FAssetArchive archive) =>
        archive.ReadBoolean() ? null : new UEdGraphPinReference(archive);

    private static UEdGraphPinReference?[] ReadReferences(FAssetArchive archive)
    {
        var length = ReadCount(archive);
        var references = new UEdGraphPinReference?[length];
        for (var i = 0; i < length; i++) references[i] = ReadReference(archive);
        return references;
    }

    private sealed class SerializedPin : UEdGraphPinReference
    {
        public readonly FName PinName;
        public readonly FText? PinFriendlyName;
        public readonly int SourceIndex = -1;
        public readonly string PinToolTip;
        public readonly EEdGraphPinDirection Direction;
        public readonly FEdGraphPinType PinType;
        public readonly string DefaultValue;
        public readonly string AutogeneratedDefaultValue;
        public readonly FPackageIndex DefaultObject;
        public readonly FText DefaultTextValue;
        public readonly UEdGraphPinReference?[] LinkedTo;
        public readonly UEdGraphPinReference?[] SubPins;
        public readonly UEdGraphPinReference? ParentPin;
        public readonly UEdGraphPinReference? ReferencePassThroughConnection;
        public readonly FGuid PersistentGuid;
        public readonly uint BitField;

        public SerializedPin(FAssetArchive archive, bool editorFields) : base(archive)
        {
            PinName = FFrameworkObjectVersion.Get(archive) >= FFrameworkObjectVersion.Type.PinsStoreFName
                ? archive.ReadFName() : new FName(archive.ReadFString());
            if (editorFields) PinFriendlyName = new FText(archive);
            if (FUE5MainStreamObjectVersion.Get(archive) >= FUE5MainStreamObjectVersion.Type.EdGraphPinSourceIndex)
                SourceIndex = archive.Read<int>();

            PinToolTip = archive.ReadFString();
            Direction = archive.Read<EEdGraphPinDirection>();
            PinType = new FEdGraphPinType(archive);
            DefaultValue = archive.ReadFString();
            AutogeneratedDefaultValue = archive.ReadFString();
            DefaultObject = new FPackageIndex(archive);
            DefaultTextValue = new FText(archive);
            LinkedTo = ReadReferences(archive);
            SubPins = ReadReferences(archive);
            ParentPin = ReadReference(archive);
            ReferencePassThroughConnection = ReadReference(archive);
            if (!editorFields) return;
            PersistentGuid = archive.Read<FGuid>();
            BitField = archive.Read<uint>();
        }
    }
}
