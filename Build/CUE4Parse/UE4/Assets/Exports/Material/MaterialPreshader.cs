// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material;

public enum EPreshaderOpcode : byte
{
    Nop,
    ConstantZero,
    Constant,
    Parameter,
    Add,
    Sub,
    Mul,
    Div,
    Fmod,
    Modulo,
    Min,
    Max,
    Clamp,
    Sin,
    Cos,
    Tan,
    Asin,
    Acos,
    Atan,
    Atan2,
    Dot,
    Cross,
    Sqrt,
    Rcp,
    Length,
    Normalize,
    Saturate,
    Abs,
    Floor,
    Ceil,
    Round,
    Trunc,
    Sign,
    Frac,
    Fractional,
    Log2,
    Log10,
    ComponentSwizzle,
    AppendVector,
    TextureSize,
    TexelSize,
    ExternalTextureCoordinateScaleRotation,
    ExternalTextureCoordinateOffset,
    RuntimeVirtualTextureUniform,
    SparseVolumeTextureUniform,
    GetField,
    SetField,
    Neg,
    Jump,
    JumpIfFalse,
    PushValue,
    Less,
    Assign,
    Greater,
    LessEqual,
    GreaterEqual,
    Exp,
    Exp2,
    Log
}

public abstract class PreshaderNode
{
    public abstract int NumComponents { get; }
}

public sealed class PreshaderConstant(float[] values) : PreshaderNode
{
    public readonly float[] Values = values;
    public override int NumComponents => Values.Length;
    public override string ToString() => Values.Length == 1 ? Fmt(Values[0]) : $"float{Values.Length}({string.Join(", ", Values.Select(Fmt))})";
    internal static string Fmt(float v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class PreshaderParameter(int index, string name, EMaterialParameterType type, float[] defaultValue) : PreshaderNode
{
    public readonly int Index = index;
    public readonly string Name = name;
    public readonly EMaterialParameterType Type = type;
    public readonly float[] DefaultValue = defaultValue;
    public override int NumComponents => DefaultValue.Length;
    public override string ToString() => $"Param(\"{Name}\")";
}

public sealed class PreshaderOperation(EPreshaderOpcode opcode, PreshaderNode[] arguments, int numComponents) : PreshaderNode
{
    public readonly EPreshaderOpcode Opcode = opcode;
    public readonly PreshaderNode[] Arguments = arguments;
    private readonly int _numComponents = numComponents;
    public override int NumComponents => _numComponents;
    public override string ToString() => $"{Opcode}({string.Join(", ", Arguments.Select(a => a.ToString()))})";
}

public sealed class PreshaderSwizzle(PreshaderNode source, byte[] indices) : PreshaderNode
{
    public readonly PreshaderNode Source = source;
    public readonly byte[] Indices = indices;
    public override int NumComponents => Indices.Length;
    public override string ToString() => $"{Source}.{new string(Indices.Select(i => "xyzw"[Math.Min(i, (byte) 3)]).ToArray())}";
}

public sealed class PreshaderTextureProperty(EPreshaderOpcode opcode, string parameterName, int parameterIndex, byte association, int textureIndex, int extra) : PreshaderNode
{
    public readonly EPreshaderOpcode Opcode = opcode;
    public readonly string ParameterName = parameterName;
    public readonly int ParameterIndex = parameterIndex;
    public readonly byte Association = association;
    public readonly int TextureIndex = textureIndex;
    public readonly int Extra = extra;
    public override int NumComponents => Opcode is EPreshaderOpcode.TextureSize or EPreshaderOpcode.TexelSize ? 3 : 4;
    public override string ToString() => $"{Opcode}(\"{ParameterName}\", tex {TextureIndex})";
}

public sealed class PreshaderViewValue(string label) : PreshaderNode
{
    public readonly string Label = label;
    public override int NumComponents => 1;
    public override string ToString() => Label;
}

public sealed class PreshaderSlot
{
    public required int BufferOffset;
    public required EShaderValueType Type;
    public required PreshaderNode Value;
    public required int Component;

    public int Row => BufferOffset / 4;
    public int Column => BufferOffset % 4;
}

public sealed class PreshaderProgram
{
    public required PreshaderNode Root;
    public required List<PreshaderSlot> Slots;
}

public sealed class MaterialPreshaderDecoder
{
    private readonly FUniformExpressionSet _set;
    private readonly byte[] _data;
    private readonly string[] _names;

    public MaterialPreshaderDecoder(FUniformExpressionSet set)
    {
        _set = set;
        _data = set.UniformPreshaderData?.Data ?? [];
        _names = set.UniformPreshaderData?.Names?.Select(n => n.Text).ToArray() ?? [];
    }

    public List<PreshaderProgram> DecodeAll()
    {
        var result = new List<PreshaderProgram>();
        foreach (var header in _set.UniformPreshaders)
        {
            var root = Decode((int) header.OpcodeOffset, (int) header.OpcodeSize);
            var slots = new List<PreshaderSlot>();

            if (header is FMaterialUniformPreshaderHeader_5_1 h51 && _set.UniformPreshaderFields is { } fields)
            {
                for (var f = 0; f < h51.NumFields; f++)
                {
                    var field = fields[h51.FieldIndex + f];
                    var count = ComponentCount(field.Type);
                    for (var c = 0; c < count; c++)
                        slots.Add(new PreshaderSlot { BufferOffset = (int) field.BufferOffset + c, Type = field.Type, Value = root, Component = (int) field.ComponentIndex + c });
                }
            }
            else if (header is FMaterialUniformPreshaderHeader_5_8 h58)
            {
                var count = ComponentCount(h58.Type);
                for (var c = 0; c < count; c++)
                    slots.Add(new PreshaderSlot { BufferOffset = h58.BufferOffset + c, Type = h58.Type, Value = root, Component = c });
            }

            result.Add(new PreshaderProgram { Root = root, Slots = slots });
        }

        return result;
    }

    public Dictionary<int, (PreshaderNode Node, int Component)> BuildBufferMap()
    {
        var map = new Dictionary<int, (PreshaderNode, int)>();
        foreach (var program in DecodeAll())
        foreach (var slot in program.Slots)
            map[slot.BufferOffset] = (slot.Value, slot.Component);
        return map;
    }

    public PreshaderNode Decode(int offset, int size)
    {
        var stack = new Stack<PreshaderNode>();
        var pos = offset;
        var end = offset + size;

        while (pos < end)
        {
            var op = (EPreshaderOpcode) _data[pos++];
            switch (op)
            {
                case EPreshaderOpcode.Nop:
                    break;
                case EPreshaderOpcode.ConstantZero:
                {
                    var type = (EShaderValueType) _data[pos++];
                    stack.Push(new PreshaderConstant(new float[Math.Max(1, ComponentCount(type))]));
                    break;
                }
                case EPreshaderOpcode.Constant:
                    stack.Push(new PreshaderConstant(ReadValue(ref pos)));
                    break;
                case EPreshaderOpcode.Parameter:
                {
                    var index = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(pos));
                    pos += 2;
                    stack.Push(MakeParameter(index));
                    break;
                }
                case EPreshaderOpcode.ComponentSwizzle:
                {
                    var count = _data[pos];
                    var indices = new byte[count];
                    for (var i = 0; i < count; i++) indices[i] = _data[pos + 1 + i];
                    pos += 5;
                    stack.Push(new PreshaderSwizzle(stack.Pop(), indices));
                    break;
                }
                case EPreshaderOpcode.AppendVector:
                {
                    var b = stack.Pop();
                    var a = stack.Pop();
                    stack.Push(new PreshaderOperation(op, [a, b], Math.Min(4, a.NumComponents + b.NumComponents)));
                    break;
                }
                case EPreshaderOpcode.TextureSize:
                case EPreshaderOpcode.TexelSize:
                {
                    var name = ReadName(ref pos);
                    var index = ReadInt32(ref pos);
                    var association = _data[pos++];
                    var textureIndex = ReadInt32(ref pos);
                    stack.Push(new PreshaderTextureProperty(op, name, index, association, textureIndex, 0));
                    break;
                }
                case EPreshaderOpcode.RuntimeVirtualTextureUniform:
                {
                    var name = ReadName(ref pos);
                    var index = ReadInt32(ref pos);
                    var association = _data[pos++];
                    var textureIndex = ReadInt32(ref pos);
                    var uniformIndex = ReadInt32(ref pos);
                    stack.Push(new PreshaderTextureProperty(op, name, index, association, textureIndex, uniformIndex));
                    break;
                }
                case EPreshaderOpcode.SparseVolumeTextureUniform:
                {
                    var name = ReadName(ref pos);
                    var index = ReadInt32(ref pos);
                    var association = _data[pos++];
                    var textureIndex = ReadInt32(ref pos);
                    var uniformIndex = ReadInt32(ref pos);
                    stack.Push(new PreshaderTextureProperty(op, name, index, association, textureIndex, uniformIndex));
                    break;
                }
                case EPreshaderOpcode.ExternalTextureCoordinateScaleRotation:
                case EPreshaderOpcode.ExternalTextureCoordinateOffset:
                {
                    var name = ReadName(ref pos);
                    pos += 16;
                    var textureIndex = ReadInt32(ref pos);
                    stack.Push(new PreshaderTextureProperty(op, name, -1, 0, textureIndex, 0));
                    break;
                }
                case EPreshaderOpcode.Clamp:
                {
                    var c = stack.Pop();
                    var b = stack.Pop();
                    var a = stack.Pop();
                    stack.Push(new PreshaderOperation(op, [a, b, c], Math.Max(a.NumComponents, Math.Max(b.NumComponents, c.NumComponents))));
                    break;
                }
                case EPreshaderOpcode.Add:
                case EPreshaderOpcode.Sub:
                case EPreshaderOpcode.Mul:
                case EPreshaderOpcode.Div:
                case EPreshaderOpcode.Fmod:
                case EPreshaderOpcode.Modulo:
                case EPreshaderOpcode.Min:
                case EPreshaderOpcode.Max:
                case EPreshaderOpcode.Atan2:
                case EPreshaderOpcode.Less:
                case EPreshaderOpcode.Greater:
                case EPreshaderOpcode.LessEqual:
                case EPreshaderOpcode.GreaterEqual:
                {
                    var b = stack.Pop();
                    var a = stack.Pop();
                    stack.Push(new PreshaderOperation(op, [a, b], Math.Max(a.NumComponents, b.NumComponents)));
                    break;
                }
                case EPreshaderOpcode.Dot:
                {
                    var b = stack.Pop();
                    var a = stack.Pop();
                    stack.Push(new PreshaderOperation(op, [a, b], 1));
                    break;
                }
                case EPreshaderOpcode.Cross:
                {
                    var b = stack.Pop();
                    var a = stack.Pop();
                    stack.Push(new PreshaderOperation(op, [a, b], 3));
                    break;
                }
                case EPreshaderOpcode.Length:
                {
                    var a = stack.Pop();
                    stack.Push(new PreshaderOperation(op, [a], 1));
                    break;
                }
                case EPreshaderOpcode.Sin:
                case EPreshaderOpcode.Cos:
                case EPreshaderOpcode.Tan:
                case EPreshaderOpcode.Asin:
                case EPreshaderOpcode.Acos:
                case EPreshaderOpcode.Atan:
                case EPreshaderOpcode.Sqrt:
                case EPreshaderOpcode.Rcp:
                case EPreshaderOpcode.Normalize:
                case EPreshaderOpcode.Saturate:
                case EPreshaderOpcode.Abs:
                case EPreshaderOpcode.Floor:
                case EPreshaderOpcode.Ceil:
                case EPreshaderOpcode.Round:
                case EPreshaderOpcode.Trunc:
                case EPreshaderOpcode.Sign:
                case EPreshaderOpcode.Frac:
                case EPreshaderOpcode.Fractional:
                case EPreshaderOpcode.Log2:
                case EPreshaderOpcode.Log10:
                case EPreshaderOpcode.Neg:
                case EPreshaderOpcode.Exp:
                case EPreshaderOpcode.Exp2:
                case EPreshaderOpcode.Log:
                {
                    var a = stack.Pop();
                    stack.Push(new PreshaderOperation(op, [a], a.NumComponents));
                    break;
                }
                default:
                    throw new NotSupportedException($"Preshader opcode {op} at {pos - 1 - offset}");
            }
        }

        return stack.Count > 0 ? stack.Pop() : new PreshaderConstant([0f]);
    }

    private PreshaderParameter MakeParameter(int index)
    {
        var parameters = _set.UniformNumericParameters;
        if (index >= parameters.Length) return new PreshaderParameter(index, $"Param{index}", EMaterialParameterType.Scalar, [0f]);

        var parameter = parameters[index];
        var name = parameter.ParameterInfo.Name.Text;
        return new PreshaderParameter(index, name, parameter.ParameterType, DefaultOf(parameter));
    }

    private float[] DefaultOf(FMaterialNumericParameterInfo parameter)
    {
        var defaults = _set.DefaultValues;
        var offset = (int) parameter.DefaultValueOffset;
        var count = parameter.ParameterType switch
        {
            EMaterialParameterType.Scalar => 1,
            EMaterialParameterType.Vector => 4,
            EMaterialParameterType.DoubleVector => 4,
            _ => 1
        };

        var values = new float[count];
        if (defaults == null) return values;

        if (parameter.ParameterType == EMaterialParameterType.DoubleVector)
        {
            for (var i = 0; i < count && offset + i * 8 + 8 <= defaults.Length; i++)
                values[i] = (float) BitConverter.ToDouble(defaults, offset + i * 8);
            return values;
        }

        for (var i = 0; i < count && offset + i * 4 + 4 <= defaults.Length; i++)
            values[i] = BitConverter.ToSingle(defaults, offset + i * 4);
        return values;
    }

    private float[] ReadValue(ref int pos)
    {
        var type = (EShaderValueType) _data[pos++];
        if (type == EShaderValueType.Struct)
        {
            var structIndex = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(pos));
            pos += 2;
            var structTypes = _set.UniformPreshaderData.StructTypes ?? [];
            var componentTypes = _set.UniformPreshaderData.StructComponentTypes ?? [];
            if (structIndex >= structTypes.Length) throw new NotSupportedException("Preshader struct constant");
            var st = structTypes[structIndex];
            var values = new float[st.NumComponents];
            for (var i = 0; i < st.NumComponents; i++)
                values[i] = ReadComponent(ref pos, componentTypes[st.ComponentTypeIndex + i]);
            return values;
        }

        var componentType = ComponentType(type);
        var count = ComponentCount(type);
        var result = new float[count];
        for (var i = 0; i < count; i++) result[i] = ReadComponent(ref pos, componentType);
        return result;
    }

    private float ReadComponent(ref int pos, EValueComponentType type)
    {
        switch (type)
        {
            case EValueComponentType.Double:
            case EValueComponentType.Numeric:
            {
                var v = BitConverter.ToDouble(_data, pos);
                pos += 8;
                return (float) v;
            }
            case EValueComponentType.Int:
            {
                var v = BitConverter.ToInt32(_data, pos);
                pos += 4;
                return v;
            }
            case EValueComponentType.Bool:
                return _data[pos++] != 0 ? 1f : 0f;
            default:
            {
                var v = BitConverter.ToSingle(_data, pos);
                pos += 4;
                return v;
            }
        }
    }

    private string ReadName(ref int pos)
    {
        var index = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(pos));
        pos += 2;
        return index < _names.Length ? _names[index] : "None";
    }

    private int ReadInt32(ref int pos)
    {
        var v = BitConverter.ToInt32(_data, pos);
        pos += 4;
        return v;
    }

    public static int ComponentCount(EShaderValueType type) => type switch
    {
        >= EShaderValueType.Float1 and <= EShaderValueType.Numeric4 => ((int) type - 1) % 4 + 1,
        EShaderValueType.Float4x4 or EShaderValueType.Double4x4 or EShaderValueType.DoubleInverse4x4 or EShaderValueType.Numeric4x4 => 16,
        _ => 0
    };

    public static EValueComponentType ComponentType(EShaderValueType type) => type switch
    {
        >= EShaderValueType.Float1 and <= EShaderValueType.Float4 => EValueComponentType.Float,
        >= EShaderValueType.Double1 and <= EShaderValueType.Double4 => EValueComponentType.Double,
        >= EShaderValueType.Int1 and <= EShaderValueType.Int4 => EValueComponentType.Int,
        >= EShaderValueType.Bool1 and <= EShaderValueType.Bool4 => EValueComponentType.Bool,
        >= EShaderValueType.Numeric1 and <= EShaderValueType.Numeric4 => EValueComponentType.Numeric,
        EShaderValueType.Float4x4 => EValueComponentType.Float,
        _ => EValueComponentType.Double
    };

    public static float[] Evaluate(PreshaderNode node)
    {
        switch (node)
        {
            case PreshaderConstant c:
                return c.Values;
            case PreshaderParameter p:
                return p.DefaultValue;
            case PreshaderSwizzle s:
            {
                var src = Evaluate(s.Source);
                return s.Indices.Select(i => i < src.Length ? src[i] : src[^1]).ToArray();
            }
            case PreshaderTextureProperty:
                return [1f, 1f, 1f];
            case PreshaderOperation o:
            {
                var args = o.Arguments.Select(Evaluate).ToArray();
                return o.Opcode switch
                {
                    EPreshaderOpcode.AppendVector => args[0].Concat(args[1]).Take(4).ToArray(),
                    EPreshaderOpcode.Dot => [Enumerable.Range(0, Math.Min(args[0].Length, args[1].Length)).Sum(i => args[0][i] * args[1][i])],
                    EPreshaderOpcode.Length => [MathF.Sqrt(args[0].Sum(v => v * v))],
                    EPreshaderOpcode.Cross => [args[0][1] * args[1][2] - args[0][2] * args[1][1], args[0][2] * args[1][0] - args[0][0] * args[1][2], args[0][0] * args[1][1] - args[0][1] * args[1][0]],
                    EPreshaderOpcode.Normalize => Normalize(args[0]),
                    _ => Map(o.Opcode, args, o.NumComponents)
                };
            }
            default:
                return [0f];
        }
    }

    private static float[] Normalize(float[] v)
    {
        var len = MathF.Sqrt(v.Sum(x => x * x));
        return len > 0 ? v.Select(x => x / len).ToArray() : v;
    }

    private static float At(float[] v, int i) => v.Length == 1 ? v[0] : i < v.Length ? v[i] : 0f;

    private static float[] Map(EPreshaderOpcode op, float[][] args, int count)
    {
        var result = new float[count];
        for (var i = 0; i < count; i++)
        {
            var a = At(args[0], i);
            var b = args.Length > 1 ? At(args[1], i) : 0f;
            var c = args.Length > 2 ? At(args[2], i) : 0f;
            result[i] = op switch
            {
                EPreshaderOpcode.Add => a + b,
                EPreshaderOpcode.Sub => a - b,
                EPreshaderOpcode.Mul => a * b,
                EPreshaderOpcode.Div => a / b,
                EPreshaderOpcode.Fmod => MathF.IEEERemainder(a, b) is var r && MathF.Sign(r) != MathF.Sign(a) && r != 0 ? r + MathF.Abs(b) * MathF.Sign(a) : a % b,
                EPreshaderOpcode.Modulo => a - b * MathF.Floor(a / b),
                EPreshaderOpcode.Min => MathF.Min(a, b),
                EPreshaderOpcode.Max => MathF.Max(a, b),
                EPreshaderOpcode.Clamp => MathF.Min(MathF.Max(a, b), c),
                EPreshaderOpcode.Atan2 => MathF.Atan2(a, b),
                EPreshaderOpcode.Less => a < b ? 1f : 0f,
                EPreshaderOpcode.Greater => a > b ? 1f : 0f,
                EPreshaderOpcode.LessEqual => a <= b ? 1f : 0f,
                EPreshaderOpcode.GreaterEqual => a >= b ? 1f : 0f,
                EPreshaderOpcode.Sin => MathF.Sin(a),
                EPreshaderOpcode.Cos => MathF.Cos(a),
                EPreshaderOpcode.Tan => MathF.Tan(a),
                EPreshaderOpcode.Asin => MathF.Asin(a),
                EPreshaderOpcode.Acos => MathF.Acos(a),
                EPreshaderOpcode.Atan => MathF.Atan(a),
                EPreshaderOpcode.Sqrt => MathF.Sqrt(a),
                EPreshaderOpcode.Rcp => 1f / a,
                EPreshaderOpcode.Saturate => Math.Clamp(a, 0f, 1f),
                EPreshaderOpcode.Abs => MathF.Abs(a),
                EPreshaderOpcode.Floor => MathF.Floor(a),
                EPreshaderOpcode.Ceil => MathF.Ceiling(a),
                EPreshaderOpcode.Round => MathF.Round(a),
                EPreshaderOpcode.Trunc => MathF.Truncate(a),
                EPreshaderOpcode.Sign => MathF.Sign(a),
                EPreshaderOpcode.Frac => a - MathF.Floor(a),
                EPreshaderOpcode.Fractional => a - MathF.Truncate(a),
                EPreshaderOpcode.Log2 => MathF.Log2(a),
                EPreshaderOpcode.Log10 => MathF.Log10(a),
                EPreshaderOpcode.Neg => -a,
                EPreshaderOpcode.Exp => MathF.Exp(a),
                EPreshaderOpcode.Exp2 => MathF.Pow(2f, a),
                EPreshaderOpcode.Log => MathF.Log(a),
                _ => 0f
            };
        }

        return result;
    }
}
