// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace CUE4Parse.UE4.Shaders.Dxbc;

public enum SxKind : byte
{
    Const,
    Leaf,
    Op,
    Sample,
    Unknown
}

public sealed class Sx
{
    public readonly SxKind Kind;
    public readonly string Op;
    public readonly Sx[] Args;
    public readonly uint Bits;
    public readonly int A;
    public readonly int B;
    public readonly int C;
    public readonly string? Label;
    public int Id { get; internal set; }

    internal Sx(SxKind kind, string op, Sx[] args, uint bits, int a, int b, int c, string? label)
    {
        Kind = kind;
        Op = op;
        Args = args;
        Bits = bits;
        A = a;
        B = b;
        C = c;
        Label = label;
    }

    public bool IsConst => Kind == SxKind.Const;
    public float Float => BitConverter.Int32BitsToSingle((int) Bits);
    public int Int => (int) Bits;

    public bool IsFloat(float v) => IsConst && Float == v;

    public bool Is(string op) => Kind == SxKind.Op && Op == op;
    public bool IsLeaf(string category) => Kind == SxKind.Leaf && Op == category;

    public override string ToString() => SxPrinter.Print(this, 12);
}

public sealed class SxFactory
{
    private readonly Dictionary<string, Sx> _interned = new();
    private int _nextId;

    public static readonly HashSet<string> Commutative = ["add", "mul", "min", "max", "and", "or", "xor", "iadd", "imul", "eq", "ne", "ieq", "ine", "imin", "imax", "umin", "umax"];

    public int Count => _interned.Count;

    private Sx Intern(SxKind kind, string op, Sx[] args, uint bits = 0, int a = 0, int b = 0, int c = 0, string? label = null)
    {
        var key = new StringBuilder();
        key.Append((int) kind).Append('|').Append(op).Append('|').Append(bits).Append('|').Append(a).Append('|').Append(b).Append('|').Append(c).Append('|').Append(label);
        foreach (var arg in args) key.Append('|').Append(arg.Id);
        var k = key.ToString();
        if (_interned.TryGetValue(k, out var existing)) return existing;
        var node = new Sx(kind, op, args, bits, a, b, c, label) { Id = _nextId++ };
        _interned[k] = node;
        return node;
    }

    public Sx Const(uint bits) => Intern(SxKind.Const, "const", [], bits);
    public Sx Float(float value) => Const((uint) BitConverter.SingleToInt32Bits(value));
    public Sx Int(int value) => Const((uint) value);
    public Sx Leaf(string category, int a, int b = 0, int c = 0, string? label = null) => Intern(SxKind.Leaf, category, [], 0, a, b, c, label);
    public Sx LeafWith(string category, Sx[] args, int a, int b = 0, int c = 0, string? label = null) => Intern(SxKind.Leaf, category, args, 0, a, b, c, label);
    public Sx Unknown(string reason) => Intern(SxKind.Unknown, reason, []);
    public Sx Sample(string kind, int texture, int sampler, int channel, Sx[] args, string? label = null) => Intern(SxKind.Sample, kind, args, 0, texture, sampler, channel, label);

    public Sx Select(Sx condition, Sx whenTrue, Sx whenFalse)
    {
        if (whenTrue == whenFalse) return whenTrue;
        if (condition.IsConst) return condition.Bits != 0 ? whenTrue : whenFalse;
        if (condition.Is("not")) return Select(condition.Args[0], whenFalse, whenTrue);
        if (whenTrue.Is("select") && whenTrue.Args[0] == condition) return Select(condition, whenTrue.Args[1], whenFalse);
        if (whenFalse.Is("select") && whenFalse.Args[0] == condition) return Select(condition, whenTrue, whenFalse.Args[2]);
        if (whenTrue.IsConst && whenFalse.IsConst && whenTrue.Bits == 0xFFFFFFFFu && whenFalse.Bits == 0 && IsMask(condition)) return condition;
        return Intern(SxKind.Op, "select", [condition, whenTrue, whenFalse]);
    }

    public static bool IsMask(Sx node)
    {
        if (node.IsConst) return node.Bits is 0 or 0xFFFFFFFFu;
        if (node.Kind != SxKind.Op) return false;
        if (node.Op is "lt" or "ge" or "eq" or "ne" or "ilt" or "ige" or "ieq" or "ine" or "ult" or "uge") return true;
        if (node.Op is "not" or "and" or "or" or "xor") return node.Args.All(IsMask);
        if (node.Op == "select") return IsMask(node.Args[1]) && IsMask(node.Args[2]);
        return false;
    }

    public Sx Op(string op, params Sx[] args)
    {
        var folded = Fold(op, args);
        if (folded != null) return folded;

        var simplified = Simplify(op, args);
        if (simplified != null) return simplified;

        if (Commutative.Contains(op) && args.Length == 2 && args[0].Id > args[1].Id)
            args = [args[1], args[0]];

        return Intern(SxKind.Op, op, args);
    }

    public Sx Mad(Sx a, Sx b, Sx c) => Op("add", Op("mul", a, b), c);

    public Sx Rewrite(Sx root, Func<Sx, Sx?> rule, Dictionary<int, Sx>? memo = null)
    {
        memo ??= new Dictionary<int, Sx>();
        return RewriteNode(root, rule, memo);
    }

    private Sx RewriteNode(Sx node, Func<Sx, Sx?> rule, Dictionary<int, Sx> memo)
    {
        if (memo.TryGetValue(node.Id, out var done)) return done;

        var pre = rule(node);
        if (pre != null && pre != node)
        {
            var r = RewriteNode(pre, rule, memo);
            memo[node.Id] = r;
            return r;
        }

        Sx rebuilt;
        if (node.Args.Length == 0)
        {
            rebuilt = node;
        }
        else
        {
            var args = new Sx[node.Args.Length];
            var changed = false;
            for (var i = 0; i < args.Length; i++)
            {
                args[i] = RewriteNode(node.Args[i], rule, memo);
                changed |= args[i] != node.Args[i];
            }

            if (!changed) rebuilt = node;
            else rebuilt = node.Kind switch
            {
                SxKind.Op when node.Op == "select" => Select(args[0], args[1], args[2]),
                SxKind.Op when node.Op == "dot" => Dot(args.Take(args.Length / 2).ToArray(), args.Skip(args.Length / 2).ToArray()),
                SxKind.Op => Op(node.Op, args),
                SxKind.Sample => Sample(node.Op, node.A, node.B, node.C, args, node.Label),
                SxKind.Leaf => LeafWith(node.Op, args, node.A, node.B, node.C, node.Label),
                _ => node
            };
        }

        var post = rebuilt != node ? rule(rebuilt) : null;
        if (post != null && post != rebuilt) rebuilt = RewriteNode(post, rule, memo);
        memo[node.Id] = rebuilt;
        return rebuilt;
    }

    public Sx Dot(Sx[] a, Sx[] b)
    {
        var la = new List<Sx>();
        var lb = new List<Sx>();
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i].IsFloat(0) || b[i].IsFloat(0) || a[i].IsFloat(-0f) || b[i].IsFloat(-0f)) continue;
            la.Add(a[i]);
            lb.Add(b[i]);
        }

        if (la.Count == 0) return Float(0);
        if (la.Count == 1) return Op("mul", la[0], lb[0]);
        if (la.All(x => x.IsConst) && lb.All(x => x.IsConst))
        {
            var sum = 0f;
            for (var i = 0; i < la.Count; i++) sum += la[i].Float * lb[i].Float;
            return Float(sum);
        }

        return Intern(SxKind.Op, "dot", la.Concat(lb).ToArray());
    }

    private Sx? Simplify(string op, Sx[] a)
    {
        switch (op)
        {
            case "add":
                if (IsZero(a[0])) return a[1];
                if (IsZero(a[1])) return a[0];
                if (a[1].Is("neg") && a[1].Args[0] == a[0]) return Float(0);
                break;
            case "mul":
                if (a[0].IsFloat(1)) return a[1];
                if (a[1].IsFloat(1)) return a[0];
                if (IsZero(a[0]) || IsZero(a[1])) return Float(0);
                if (a[0].IsFloat(-1)) return Op("neg", a[1]);
                if (a[1].IsFloat(-1)) return Op("neg", a[0]);
                break;
            case "div":
                if (a[1].IsFloat(1)) return a[0];
                if (IsZero(a[0])) return Float(0);
                break;
            case "neg":
                if (a[0].Is("neg")) return a[0].Args[0];
                break;
            case "abs":
                if (a[0].Is("abs") || a[0].Is("saturate")) return a[0];
                if (a[0].Is("neg")) return Op("abs", a[0].Args[0]);
                break;
            case "saturate":
                if (a[0].Is("saturate")) return a[0];
                break;
            case "min":
                if (a[0] == a[1]) return a[0];
                if (a[1].IsConst && float.IsPositiveInfinity(a[1].Float)) return a[0];
                if (a[0].IsConst && float.IsPositiveInfinity(a[0].Float)) return a[1];
                break;
            case "max":
                if (a[0] == a[1]) return a[0];
                if (a[1].IsConst && float.IsNegativeInfinity(a[1].Float)) return a[0];
                if (a[0].IsConst && float.IsNegativeInfinity(a[0].Float)) return a[1];
                break;
            case "and":
                if (a[0].IsConst && a[0].Bits == 0xFFFFFFFFu) return a[1];
                if (a[1].IsConst && a[1].Bits == 0xFFFFFFFFu) return a[0];
                if (a[0].IsConst && a[0].Bits == 0 || a[1].IsConst && a[1].Bits == 0) return Int(0);
                if (a[0] == a[1]) return a[0];
                if (IsMask(a[0]) && a[1].IsConst) return Select(a[0], a[1], Int(0));
                if (IsMask(a[1]) && a[0].IsConst) return Select(a[1], a[0], Int(0));
                break;
            case "or":
            case "xor":
                if (a[0].IsConst && a[0].Bits == 0) return a[1];
                if (a[1].IsConst && a[1].Bits == 0) return a[0];
                if (op == "or" && a[0] == a[1]) return a[0];
                if (op == "or" && (a[0].IsConst && a[0].Bits == 0xFFFFFFFFu || a[1].IsConst && a[1].Bits == 0xFFFFFFFFu)) return Int(-1);
                break;
            case "iadd":
                if (a[0].IsConst && a[0].Bits == 0) return a[1];
                if (a[1].IsConst && a[1].Bits == 0) return a[0];
                break;
            case "imul":
                if (a[0].IsConst && a[0].Bits == 1) return a[1];
                if (a[1].IsConst && a[1].Bits == 1) return a[0];
                if (a[0].IsConst && a[0].Bits == 0 || a[1].IsConst && a[1].Bits == 0) return Int(0);
                break;
            case "ine":
                if (IsMask(a[0]) && a[1].IsConst && a[1].Bits == 0) return a[0];
                break;
            case "ieq":
                if (IsMask(a[0]) && a[1].IsConst && a[1].Bits == 0) return Op("not", a[0]);
                break;
            case "not":
                if (a[0].Is("not")) return a[0].Args[0];
                break;
            case "umin":
                if (a[0] == a[1]) return a[0];
                if (a[0].IsConst && a[0].Bits == 0 || a[1].IsConst && a[1].Bits == 0) return Int(0);
                break;
            case "umax":
                if (a[0] == a[1]) return a[0];
                if (a[0].IsConst && a[0].Bits == 0) return a[1];
                if (a[1].IsConst && a[1].Bits == 0) return a[0];
                break;
            case "ult":
                if (a[1].IsConst && a[1].Bits == 0) return Int(0);
                break;
            case "uge":
                if (a[1].IsConst && a[1].Bits == 0) return Int(-1);
                break;
            case "itof":
            case "utof":
                if (IsMask(a[0])) return Select(a[0], Float(op == "utof" ? 4294967295f : -1f), Float(0));
                break;
        }

        return null;
    }

    private static bool IsZero(Sx x) => x.IsConst && (x.Bits == 0 || x.Bits == 0x80000000u);

    private Sx? Fold(string op, Sx[] a)
    {
        if (a.Length == 0 || a.Any(x => !x.IsConst)) return null;

        float F(int i) => a[i].Float;
        int I(int i) => a[i].Int;
        uint U(int i) => a[i].Bits;
        Sx B(bool v) => Int(v ? -1 : 0);

        return op switch
        {
            "add" => Float(F(0) + F(1)),
            "mul" => Float(F(0) * F(1)),
            "div" => Float(F(0) / F(1)),
            "min" => Float(MathF.Min(F(0), F(1))),
            "max" => Float(MathF.Max(F(0), F(1))),
            "neg" => Float(-F(0)),
            "abs" => Float(MathF.Abs(F(0))),
            "saturate" => Float(Math.Clamp(F(0), 0f, 1f)),
            "frc" => Float(F(0) - MathF.Floor(F(0))),
            "rsq" => Float(1f / MathF.Sqrt(F(0))),
            "sqrt" => Float(MathF.Sqrt(F(0))),
            "rcp" => Float(1f / F(0)),
            "exp" => Float(MathF.Pow(2f, F(0))),
            "log" => Float(MathF.Log2(F(0))),
            "sin" => Float(MathF.Sin(F(0))),
            "cos" => Float(MathF.Cos(F(0))),
            "round_ne" => Float(MathF.Round(F(0), MidpointRounding.ToEven)),
            "round_ni" => Float(MathF.Floor(F(0))),
            "round_pi" => Float(MathF.Ceiling(F(0))),
            "round_z" => Float(MathF.Truncate(F(0))),
            "deriv_x" or "deriv_y" => Float(0),
            "lt" => B(F(0) < F(1)),
            "ge" => B(F(0) >= F(1)),
            "eq" => B(F(0) == F(1)),
            "ne" => B(F(0) != F(1)),
            "ftoi" => Int((int) F(0)),
            "ftou" => Const((uint) MathF.Max(0, F(0))),
            "itof" => Float(I(0)),
            "utof" => Float(U(0)),
            "iadd" => Int(I(0) + I(1)),
            "imul" => Int(I(0) * I(1)),
            "ineg" => Int(-I(0)),
            "and" => Const(U(0) & U(1)),
            "or" => Const(U(0) | U(1)),
            "xor" => Const(U(0) ^ U(1)),
            "not" => Const(~U(0)),
            "ishl" => Int(I(0) << (I(1) & 31)),
            "ishr" => Int(I(0) >> (I(1) & 31)),
            "ushr" => Const(U(0) >> (I(1) & 31)),
            "ieq" => B(I(0) == I(1)),
            "ine" => B(I(0) != I(1)),
            "ilt" => B(I(0) < I(1)),
            "ige" => B(I(0) >= I(1)),
            "ult" => B(U(0) < U(1)),
            "uge" => B(U(0) >= U(1)),
            "imin" => Int(Math.Min(I(0), I(1))),
            "imax" => Int(Math.Max(I(0), I(1))),
            "umin" => Const(Math.Min(U(0), U(1))),
            "umax" => Const(Math.Max(U(0), U(1))),
            "udiv" => U(1) == 0 ? Const(0xFFFFFFFFu) : Const(U(0) / U(1)),
            "umod" => U(1) == 0 ? Const(0xFFFFFFFFu) : Const(U(0) % U(1)),
            "ubfe" => Const(Ubfe(U(0), U(1), U(2))),
            "f16tof32" => Float((float) BitConverter.UInt16BitsToHalf((ushort) U(0))),
            "f32tof16" => Const(BitConverter.HalfToUInt16Bits((Half) F(0))),
            "countbits" => Int(System.Numerics.BitOperations.PopCount(U(0))),
            _ => null
        };
    }

    private static uint Ubfe(uint width, uint offset, uint value)
    {
        width &= 31;
        offset &= 31;
        if (width == 0) return 0;
        if (width + offset < 32) return (value << (int) (32 - width - offset)) >> (int) (32 - width);
        return value >> (int) offset;
    }
}

public static class SxPrinter
{
    public static string FormatFloat(float v)
    {
        if (float.IsPositiveInfinity(v)) return "INF";
        if (float.IsNegativeInfinity(v)) return "-INF";
        if (float.IsNaN(v)) return "NAN";
        return v.ToString("0.0#######", CultureInfo.InvariantCulture);
    }

    public static string Print(Sx node, int depth)
    {
        if (depth <= 0) return $"#{node.Id}";
        switch (node.Kind)
        {
            case SxKind.Const:
            {
                var f = node.Float;
                if (node.Bits == 0xFFFFFFFFu) return "true";
                if (node.Bits != 0 && (MathF.Abs(f) < 1e-30f || MathF.Abs(f) > 1e15f || float.IsNaN(f))) return $"0x{node.Bits:X}";
                return FormatFloat(f);
            }
            case SxKind.Leaf:
                return node.Label ?? $"{node.Op}[{node.A}][{node.B}].{"xyzw"[node.C & 3]}";
            case SxKind.Unknown:
                return $"?{node.Op}";
            case SxKind.Sample:
            {
                var args = string.Join(", ", node.Args.Select(a => Print(a, depth - 1)));
                return $"{node.Op}({node.Label ?? "t" + node.A}, {args}).{"xyzw"[node.C & 3]}";
            }
            default:
            {
                var args = node.Args.Select(a => Print(a, depth - 1)).ToArray();
                return node.Op switch
                {
                    "add" => $"({args[0]} + {args[1]})",
                    "mul" => $"({args[0]} * {args[1]})",
                    "div" => $"({args[0]} / {args[1]})",
                    "neg" => $"-{args[0]}",
                    "select" => $"({args[0]} ? {args[1]} : {args[2]})",
                    "lt" => $"({args[0]} < {args[1]})",
                    "ge" => $"({args[0]} >= {args[1]})",
                    "eq" => $"({args[0]} == {args[1]})",
                    "ne" => $"({args[0]} != {args[1]})",
                    "dot" => $"dot({string.Join(", ", args.Take(args.Length / 2))} | {string.Join(", ", args.Skip(args.Length / 2))})",
                    _ => $"{node.Op}({string.Join(", ", args)})"
                };
            }
        }
    }
}
