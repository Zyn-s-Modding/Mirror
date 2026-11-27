// Adapted from CUE4Parse, licensed under Apache-2.0.
using CUE4Parse.MappingsProvider;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Assets.Objects.Unversioned;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Exceptions;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using UObjectExport = CUE4Parse.UE4.Assets.Exports.UObject;

namespace CUE4Parse.UE4.Objects.StructUtils;

[JsonConverter(typeof(EnumConverter<EPropertyBagPropertyType>))]
public enum EPropertyBagPropertyType : byte
{
    None,
    Bool,
    Byte,
    Int32,
    Int64,
    Float,
    Double,
    Name,
    String,
    Text,
    Enum,
    Struct,
    Object,
    SoftObject,
    Class,
    SoftClass,
    UInt32,	// Type not fully supported at UI, will work with restrictions to type editing
    UInt64, // Type not fully supported at UI, will work with restrictions to type editing

    Count
};

[JsonConverter(typeof(EnumConverter<EPropertyBagContainerType>))]
public enum EPropertyBagContainerType : byte
{
    None,
    Array,
    Count
};

public class FInstancedPropertyBag : IUStruct
{
    public FPropertyBagPropertyDesc[] PropertyDescs = [];
    public int SerialSize;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public Dictionary<string, FPropertyTagType>? Values;

    public FInstancedPropertyBag(FAssetArchive Ar) : this(Ar, false) { }

    protected FInstancedPropertyBag(FAssetArchive Ar, bool readValues)
    {
        if (this is FInstancedOverridablePropertyBag
            && FOverridablePropertyBagCustomVersion.Get(Ar) < FOverridablePropertyBagCustomVersion.Type.FixSerializer)
        {
            return;
        }

        var Version = EVersion.LatestVersion;
        if (FPropertyBagCustomVersion.Get(Ar) < FPropertyBagCustomVersion.Type.ContainerTypes)
        {
            Version = Ar.Read<EVersion>();
        }

        var bHasData = Ar.ReadBoolean();
        if (!bHasData)
            return;

        PropertyDescs = Ar.ReadArray(() => new FPropertyBagPropertyDesc(Ar));

        if (Version >= EVersion.SerializeStructSize)
            SerialSize = Ar.Read<int>();

        var end = Ar.Position + SerialSize;
        if (readValues && SerialSize > 0 && end <= Ar.Length)
        {
            try
            {
                var properties = ReadValues(Ar);
                if (Ar.Position == end)
                    Values = properties;
            }
            catch (Exception e)
            {
                Log.Debug(e, "Could not read values of RigVM property bag in {Archive}", Ar.Name);
            }
        }
        Ar.Position = end;
    }

    private Dictionary<string, FPropertyTagType> ReadValues(FAssetArchive Ar)
    {
        var properties = new List<FPropertyTag>();
        if (Ar.HasUnversionedProperties)
        {
            var header = new FUnversionedHeader(Ar);
            if (header.HasValues)
            {
                using var iterator = new FIterator(header);
                do
                {
                    var (index, isNonZero) = iterator.Current;
                    if ((uint) index >= PropertyDescs.Length)
                        throw new ParserException(Ar, $"Invalid property bag index {index}");
                    var desc = PropertyDescs[index];
                    properties.Add(new FPropertyTag(Ar, new PropertyInfo(0, desc.Name.Text, GetPropertyType(desc)),
                        isNonZero ? ReadType.NORMAL : ReadType.ZERO));
                } while (iterator.MoveNext());
            }
        }
        else
        {
            UObjectExport.DeserializePropertiesTagged(properties, Ar, true);
        }

        var values = new Dictionary<string, FPropertyTagType>();
        foreach (var property in properties)
        {
            if (property.Tag is { } tag) values[property.Name.Text] = tag;
        }
        return values;
    }

    private static PropertyType GetPropertyType(FPropertyBagPropertyDesc desc)
    {
        var type = desc.ValueType switch
        {
            EPropertyBagPropertyType.Int32 => new PropertyType("IntProperty"),
            EPropertyBagPropertyType.String => new PropertyType("StrProperty"),
            EPropertyBagPropertyType.Struct => new PropertyType("StructProperty", desc.ValueTypeObject.Name)
            {
                Struct = desc.ValueTypeObject.Load<UStruct>()
            },
            EPropertyBagPropertyType.Enum => new PropertyType("EnumProperty", enumName: desc.ValueTypeObject.Name,
                innerType: new PropertyType("ByteProperty"))
            {
                Enum = desc.ValueTypeObject.Load<UEnum>()
            },
            EPropertyBagPropertyType.None or EPropertyBagPropertyType.Count =>
                throw new ParserException($"Invalid property bag type {desc.ValueType}"),
            _ => new PropertyType($"{desc.ValueType}Property")
        };
        if (desc.ContainerType == EPropertyBagContainerType.Array)
            type = new PropertyType("ArrayProperty", innerType: type);
        else if (desc.ContainerTypes.Types != null)
        {
            for (var i = desc.ContainerTypes.Types.Length - 1; i >= 0; i--)
            {
                if (desc.ContainerTypes.Types[i] != EPropertyBagContainerType.Array)
                    throw new ParserException($"Unsupported property bag container {desc.ContainerTypes.Types[i]}");
                type = new PropertyType("ArrayProperty", innerType: type);
            }
        }
        return type;
    }

    public enum EVersion : byte
    {
        InitialVersion = 0,
        SerializeStructSize,
        // -----<new versions can be added above this line>-----
        VersionPlusOne,
        LatestVersion = VersionPlusOne - 1
    };
}

public struct FPropertyBagPropertyDesc
{
    public FPackageIndex ValueTypeObject;
    public FGuid ID;
    public FName Name;
    public EPropertyBagPropertyType ValueType;
    public EPropertyBagContainerType ContainerType;
    public EPropertyFlags PropertyFlags;
    public FPropertyBagContainerTypes ContainerTypes;
    public FPropertyBagPropertyDescMetaData[]? MetaData;
    public FPackageIndex? MetaClass;
    public EPropertyBagPropertyType KeyType;
    public FPackageIndex? KeyTypeObject;

    public FPropertyBagPropertyDesc(FAssetArchive Ar)
    {
        ValueTypeObject = new FPackageIndex(Ar);
        ID = Ar.Read<FGuid>();
        Name = Ar.ReadFName();
        ValueType = Ar.Read<EPropertyBagPropertyType>();

        if (FPropertyBagCustomVersion.Get(Ar) < FPropertyBagCustomVersion.Type.ContainerTypes)
        {
            ContainerType = Ar.Read<EPropertyBagContainerType>();
            if (ContainerType != EPropertyBagContainerType.None)
                ContainerTypes = new FPropertyBagContainerTypes([ContainerType]);
        }
        else
        {
            ContainerTypes = new FPropertyBagContainerTypes(Ar);
        }

        var bHasMetaData = Ar.ReadBoolean();
        if (bHasMetaData)
        {
            MetaData = Ar.ReadArray(() => new FPropertyBagPropertyDescMetaData(Ar));
            if (FPropertyBagCustomVersion.Get(Ar) >= FPropertyBagCustomVersion.Type.MetaClass)
            {
                MetaClass = new FPackageIndex(Ar);
            }
        }

        if (FPropertyBagCustomVersion.Get(Ar) >= FPropertyBagCustomVersion.Type.PropertyFlags)
        {
            PropertyFlags = Ar.Read<EPropertyFlags>();
        }

        if (FPropertyBagCustomVersion.Get(Ar) >= FPropertyBagCustomVersion.Type.KeyTypes)
        {
            KeyType = Ar.Read<EPropertyBagPropertyType>();
            KeyTypeObject = new FPackageIndex(Ar);
        }
    }
}

public struct FPropertyBagPropertyDescMetaData(FAssetArchive Ar)
{
    public FName Key = Ar.ReadFName();
    public string Value = Ar.ReadFString();
}

public struct FPropertyBagContainerTypes
{
    public EPropertyBagContainerType[] Types;

    public FPropertyBagContainerTypes(EPropertyBagContainerType[] types)
    {
        Types = types;
    }

    public FPropertyBagContainerTypes(FAssetArchive Ar)
    {
        Types = Ar.ReadArray(Ar.Read<byte>(), Ar.Read<EPropertyBagContainerType>);
    }
}
