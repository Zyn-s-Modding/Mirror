using System;

using Avalonia.Media;

namespace Mirror.Models.Graphs;

/* The colours the editor gives pins, wires and title bars (UGraphEditorSettings' defaults).
 *
 * They are kept linear in the engine and turned into sRGB when Slate draws them, so they are
 * written here the way the engine writes them and converted the same way. */
public static class UnrealColors
{
    public static Color Linear(double r, double g, double b, double a = 1.0) =>
        Color.FromArgb(ToByte(a), ToSrgb(r), ToSrgb(g), ToSrgb(b));

    private static byte ToSrgb(double linear)
    {
        linear = Math.Clamp(linear, 0, 1);

        var srgb = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;

        return ToByte(srgb);
    }

    private static byte ToByte(double value) => (byte) Math.Round(Math.Clamp(value, 0, 1) * 255);

    /* Pin types */
    public static readonly Color DefaultPin = Linear(0.75, 0.6, 0.4);
    public static readonly Color Exec = Linear(1.0, 1.0, 1.0);
    public static readonly Color Boolean = Linear(0.3, 0.0, 0.0);
    public static readonly Color Byte = Linear(0.0, 0.16, 0.13127);
    public static readonly Color Class = Linear(0.1, 0.0, 0.5);
    public static readonly Color Int = Linear(0.013575, 0.77, 0.429609);
    public static readonly Color Int64 = Linear(0.413575, 0.77, 0.429609);
    public static readonly Color Float = Linear(0.357667, 1.0, 0.06);
    public static readonly Color Double = Linear(0.039216, 0.666667, 0.0);
    public static readonly Color Name = Linear(0.607717, 0.224984, 1.0);
    public static readonly Color Delegate = Linear(1.0, 0.04, 0.04);
    public static readonly Color Object = Linear(0.0, 0.4, 0.91);
    public static readonly Color SoftObject = Linear(0.3, 1.0, 1.0);
    public static readonly Color SoftClass = Linear(1.0, 0.3, 1.0);
    public static readonly Color Interface = Linear(0.8784, 1.0, 0.4);
    public static readonly Color String = Linear(1.0, 0.0, 0.660537);
    public static readonly Color Text = Linear(0.8, 0.2, 0.4);
    public static readonly Color Struct = Linear(0.0, 0.1, 0.6);
    public static readonly Color Wildcard = Linear(0.22, 0.195, 0.195);
    public static readonly Color Vector = Linear(1.0, 0.591255, 0.016512);
    public static readonly Color Rotator = Linear(0.353393, 0.454175, 1.0);
    public static readonly Color Transform = Linear(1.0, 0.172585, 0.0);
    public static readonly Color Index = Linear(0.013575, 0.77, 0.429609);

    /* Title bars */
    public static readonly Color EventTitle = Linear(1.0, 0.0, 0.0);
    public static readonly Color FunctionCallTitle = Linear(0.190525, 0.583898, 1.0);
    public static readonly Color PureFunctionCallTitle = Linear(0.4, 0.85, 0.35);
    public static readonly Color ParentFunctionCallTitle = Linear(1.0, 0.17, 0.0);
    public static readonly Color FunctionTerminatorTitle = Linear(0.6, 0.0, 1.0);
    public static readonly Color ExecBranchTitle = Linear(1.0, 1.0, 1.0);
    public static readonly Color ExecSequenceTitle = Linear(0.8, 0.4, 0.4);
    public static readonly Color ResultTitle = Linear(1.0, 0.65, 0.4);

    /* Material editor */
    public static readonly Color MaterialPin = Colors.White;
    public static readonly Color MaterialInactivePin = Linear(0.05, 0.05, 0.05);
    public static readonly Color MaterialAlphaPin = Linear(0.5, 0.5, 0.5);
    public static readonly Color MaterialParameterTitle = Color.FromRgb(0, 128, 128);

    public static readonly Color Red = Linear(1, 0, 0);
    public static readonly Color Green = Linear(0, 1, 0);
    public static readonly Color Blue = Linear(0, 0, 1);

    /* The colour a blueprint pin of a category has */
    public static Color ForPinCategory(string? category, string? subCategory = null, string? subCategoryObject = null)
    {
        switch (category?.ToLowerInvariant())
        {
            case "exec": return Exec;
            case "bool": return Boolean;
            case "byte": return Byte;
            case "class": return Class;
            case "int": return Int;
            case "int64": return Int64;
            case "float": return Float;
            case "double": return Double;
            case "real": return subCategory?.ToLowerInvariant() == "float" ? Float : Double;
            case "name": return Name;
            case "delegate":
            case "mcdelegate": return Delegate;
            case "object": return Object;
            case "softobject": return SoftObject;
            case "softclass": return SoftClass;
            case "interface": return Interface;
            case "string": return String;
            case "text": return Text;
            case "wildcard": return Wildcard;
            case "fieldpath": return Linear(1.0, 0.8, 0.0);
            case "enum": return Byte;
            case "struct":
                var structName = StructName(subCategoryObject);
                return structName switch
                {
                    "Vector" or "Vector3f" or "Vector3d" => Vector,
                    "Rotator" => Rotator,
                    "Transform" => Transform,
                    "LinearColor" or "Color" => Linear(0.0, 0.1, 0.6),
                    _ => Struct
                };
            default: return DefaultPin;
        }
    }

    private static string? StructName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        var at = Math.Max(path.LastIndexOf('.'), path.LastIndexOf('/'));
        var name = at >= 0 ? path[(at + 1)..] : path;

        return name.Trim('\'', '"');
    }

    public static Color WithAlpha(this Color color, double alpha) =>
        Color.FromArgb((byte) Math.Round(Math.Clamp(alpha, 0, 1) * color.A), color.R, color.G, color.B);
}
