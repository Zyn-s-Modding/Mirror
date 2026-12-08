using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia.Media;

using Newtonsoft.Json.Linq;

using static Mirror.Models.Graphs.JsonValues;

namespace Mirror.Models.Graphs.Blueprints;

/* Reading the pieces of compiled blueprint bytecode the way CUE4Parse writes them as json */
internal static class Bytecode
{
    public static string Token(JToken? expression) => (string?) expression?["Token"] ?? string.Empty;

    /* A variable term's property: { Owner, Property { Name, Type } } or { Path: [...], ResolvedOwner } */
    public static string? VariableName(JToken? variable)
    {
        if (variable is not JObject value) return null;

        if (value["Property"] is JObject property) return (string?) property["Name"];
        if (value["Path"] is JArray path && path.Count > 0) return (string?) path[^1];

        return null;
    }

    public static JObject? VariableProperty(JToken? variable) => variable?["Property"] as JObject;

    /* The function a call names, and the class it is on */
    public static (string Name, string? Owner) Function(JObject call)
    {
        switch (call["Function"])
        {
            case JValue { Value: string name }:
                return (name, null);

            case JObject reference:
            {
                /* "Class'KismetSystemLibrary:IsValid'" or "Function'BP_C:Name'" */
                var objectName = (string?) reference["ObjectName"] ?? string.Empty;
                var open = objectName.IndexOf('\'');
                var inner = open >= 0 ? objectName[(open + 1)..].TrimEnd('\'') : objectName;
                var split = Math.Max(inner.LastIndexOf(':'), inner.LastIndexOf('.'));

                return split >= 0 ? (inner[(split + 1)..], inner[..split]) : (inner, null);
            }

            default:
                return ((string?) call["VirtualFunctionName"] ?? "Function", null);
        }
    }

    public static bool IsCall(string token) => token is "EX_FinalFunction" or "EX_VirtualFunction" or "EX_LocalFinalFunction"
        or "EX_LocalVirtualFunction" or "EX_CallMath" or "EX_CallMulticastDelegate";

    public static bool IsContext(string token) => token is "EX_Context" or "EX_Context_FailSilent" or "EX_ClassContext";

    public static bool IsVariable(string token) => token is "EX_LocalVariable" or "EX_LocalOutVariable" or "EX_InstanceVariable"
        or "EX_DefaultVariable" or "EX_ClassSparseDataVariable";

    public static bool IsAssignment(string token) => token is "EX_Let" or "EX_LetObj" or "EX_LetBool" or "EX_LetDelegate"
        or "EX_LetMulticastDelegate" or "EX_LetWeakObjPtr" or "EX_LetValueOnPersistentFrame";

    /* The colour and shape a property's type gives a pin */
    public static (Color Color, EPinShape Shape, string Type) PinStyle(JObject? property)
    {
        if (property is null) return (UnrealColors.Wildcard, EPinShape.Circle, "Wildcard");

        var type = (string?) property["Type"] ?? string.Empty;

        switch (type)
        {
            case "ArrayProperty":
            case "SetProperty":
            {
                var inner = PinStyle(property["Inner"] as JObject ?? property["ElementProp"] as JObject);
                return (inner.Color, type == "ArrayProperty" ? EPinShape.Array : EPinShape.Set, $"{inner.Type} {(type == "ArrayProperty" ? "Array" : "Set")}");
            }

            case "MapProperty":
            {
                var key = PinStyle(property["KeyProp"] as JObject);
                return (key.Color, EPinShape.Map, $"{key.Type} Map");
            }
        }

        var structName = ExportTable.NameOf(property["Struct"]) ?? (string?) property["Struct"]?.ToString();
        var className = ExportTable.NameOf(property["PropertyClass"]) ?? ExportTable.NameOf(property["MetaClass"]);

        return type switch
        {
            "BoolProperty" => (UnrealColors.Boolean, EPinShape.Circle, "Boolean"),
            "ByteProperty" or "EnumProperty" => (UnrealColors.Byte, EPinShape.Circle, ExportTable.NameOf(property["Enum"]) ?? "Byte"),
            "IntProperty" or "UInt32Property" or "Int16Property" or "Int8Property" => (UnrealColors.Int, EPinShape.Circle, "Integer"),
            "Int64Property" or "UInt64Property" => (UnrealColors.Int64, EPinShape.Circle, "Integer64"),
            "FloatProperty" => (UnrealColors.Float, EPinShape.Circle, "Float"),
            "DoubleProperty" => (UnrealColors.Double, EPinShape.Circle, "Float"),
            "NameProperty" => (UnrealColors.Name, EPinShape.Circle, "Name"),
            "StrProperty" => (UnrealColors.String, EPinShape.Circle, "String"),
            "TextProperty" => (UnrealColors.Text, EPinShape.Circle, "Text"),
            "ObjectProperty" or "WeakObjectProperty" or "LazyObjectProperty" or "ObjectPtrProperty" => (UnrealColors.Object, EPinShape.Circle, className is null ? "Object" : $"{className} Object Reference"),
            "ClassProperty" or "ClassPtrProperty" => (UnrealColors.Class, EPinShape.Circle, className is null ? "Class" : $"{className} Class Reference"),
            "SoftObjectProperty" => (UnrealColors.SoftObject, EPinShape.Circle, "Soft Object Reference"),
            "SoftClassProperty" => (UnrealColors.SoftClass, EPinShape.Circle, "Soft Class Reference"),
            "InterfaceProperty" => (UnrealColors.Interface, EPinShape.Circle, "Interface"),
            "DelegateProperty" or "MulticastDelegateProperty" or "MulticastInlineDelegateProperty" or "MulticastSparseDelegateProperty" => (UnrealColors.Delegate, EPinShape.Delegate, "Delegate"),
            "StructProperty" => structName switch
            {
                "Vector" or "Vector3f" or "Vector3d" => (UnrealColors.Vector, EPinShape.Circle, "Vector"),
                "Rotator" => (UnrealColors.Rotator, EPinShape.Circle, "Rotator"),
                "Transform" => (UnrealColors.Transform, EPinShape.Circle, "Transform"),
                _ => (UnrealColors.Struct, EPinShape.Circle, structName ?? "Structure")
            },
            "FieldPathProperty" => (UnrealColors.Linear(1.0, 0.8, 0.0), EPinShape.Circle, "Field Path"),
            _ => (UnrealColors.DefaultPin, EPinShape.Circle, type.Replace("Property", ""))
        };
    }

    /* The colour a literal's own type gives the pin it sits on */
    public static (Color Color, string Type)? LiteralStyle(string token) => token switch
    {
        "EX_True" or "EX_False" => (UnrealColors.Boolean, "Boolean"),
        "EX_IntConst" or "EX_IntZero" or "EX_IntOne" or "EX_IntConstByte" => (UnrealColors.Int, "Integer"),
        "EX_Int64Const" or "EX_UInt64Const" => (UnrealColors.Int64, "Integer64"),
        "EX_FloatConst" => (UnrealColors.Float, "Float"),
        "EX_DoubleConst" => (UnrealColors.Double, "Float"),
        "EX_ByteConst" => (UnrealColors.Byte, "Byte"),
        "EX_NameConst" => (UnrealColors.Name, "Name"),
        "EX_StringConst" or "EX_UnicodeStringConst" => (UnrealColors.String, "String"),
        "EX_TextConst" => (UnrealColors.Text, "Text"),
        "EX_ObjectConst" or "EX_NoObject" or "EX_Self" => (UnrealColors.Object, "Object"),
        "EX_SoftObjectConst" => (UnrealColors.SoftObject, "Soft Object"),
        "EX_VectorConst" or "EX_Vector3fConst" => (UnrealColors.Vector, "Vector"),
        "EX_RotationConst" => (UnrealColors.Rotator, "Rotator"),
        "EX_TransformConst" => (UnrealColors.Transform, "Transform"),
        "EX_StructConst" => (UnrealColors.Struct, "Structure"),
        _ => null
    };

    /* A literal the way it is written on the pin it sets */
    public static string? Literal(JObject expression)
    {
        var token = Token(expression);
        var value = expression["Value"];

        static string Num(JToken? number) => number is null ? "0" : Number(number).ToString("0.0###", CultureInfo.InvariantCulture);

        switch (token)
        {
            case "EX_True": return "true";
            case "EX_False": return "false";
            case "EX_IntZero": return "0";
            case "EX_IntOne": return "1";
            case "EX_NoObject": case "EX_NoInterface": return "None";
            case "EX_Self": return "self";
            case "EX_Nothing": return null;
            case "EX_IntConst": case "EX_Int64Const": case "EX_UInt64Const": case "EX_ByteConst": case "EX_IntConstByte": case "EX_SkipOffsetConst":
                return value?.ToString();
            case "EX_FloatConst": case "EX_DoubleConst": return Num(value);
            case "EX_NameConst": return (string?) value ?? "None";
            case "EX_StringConst": case "EX_UnicodeStringConst": return (string?) value ?? string.Empty;
            case "EX_TextConst": return Text(value?["SourceString"] ?? value?["Text"] ?? value) ?? string.Empty;
            case "EX_ObjectConst": case "EX_SoftObjectConst":
                return value is JObject reference ? ExportTable.NameOf(reference) ?? (string?) reference["AssetPathName"] : (string?) value is { } text ? Unquote(text) : "None";
            case "EX_VectorConst": case "EX_Vector3fConst":
                return value is JObject vector ? $"{Num(vector["X"])}, {Num(vector["Y"])}, {Num(vector["Z"])}" : null;
            case "EX_RotationConst":
                return value is JObject rotator ? $"{Num(rotator["Roll"] ?? rotator["Pitch"])}, {Num(rotator["Pitch"])}, {Num(rotator["Yaw"])}" : null;
            case "EX_TransformConst": return "Transform";
            case "EX_StructConst":
            {
                var name = ExportTable.NameOf(expression["Struct"]) ?? "Struct";
                var parts = (expression["Properties"] as JArray ?? []).OfType<JObject>().Select(Literal).Where(part => part is not null).Take(4).ToList();

                return parts.Count == 0 ? name : $"({string.Join(", ", parts)})";
            }
            case "EX_ArrayConst": case "EX_SetConst": case "EX_MapConst": return "[…]";
            default: return null;
        }
    }

    /* "SoundCue'HealSpray_Full_Health_Error_Cue'" is "HealSpray_Full_Health_Error_Cue" */
    public static string Unquote(string text)
    {
        var open = text.IndexOf('\'');
        var close = text.LastIndexOf('\'');
        var inner = open >= 0 && close > open ? text[(open + 1)..close] : text;
        var split = Math.Max(inner.LastIndexOf(':'), inner.LastIndexOf('.'));

        return split >= 0 ? inner[(split + 1)..] : inner;
    }
}
