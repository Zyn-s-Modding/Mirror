// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Shaders.Dxbc;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

public sealed class FunctionBinding
{
    public readonly Dictionary<(int Input, int Lane), Sx> Values = new();
    public readonly Dictionary<(int Input, int Lane), float> Constants = new();
    public readonly Dictionary<int, Sx> Textures = new();

    public FunctionBinding Clone()
    {
        var c = new FunctionBinding();
        foreach (var kv in Values) c.Values[kv.Key] = kv.Value;
        foreach (var kv in Constants) c.Constants[kv.Key] = kv.Value;
        foreach (var kv in Textures) c.Textures[kv.Key] = kv.Value;
        return c;
    }

    public bool CompatibleWith(FunctionBinding other)
    {
        foreach (var kv in other.Values)
        {
            if (Values.TryGetValue(kv.Key, out var v) && v != kv.Value) return false;
            if (Constants.ContainsKey(kv.Key)) return false;
        }
        foreach (var kv in other.Constants)
        {
            if (Constants.TryGetValue(kv.Key, out var v) && !MaterialFunctionMatcher.Approx(v, kv.Value)) return false;
            if (Values.ContainsKey(kv.Key)) return false;
        }
        foreach (var kv in other.Textures)
            if (Textures.TryGetValue(kv.Key, out var t) && t.A != kv.Value.A) return false;
        return true;
    }

    public void Merge(FunctionBinding other)
    {
        foreach (var kv in other.Values) Values[kv.Key] = kv.Value;
        foreach (var kv in other.Constants) Constants[kv.Key] = kv.Value;
        foreach (var kv in other.Textures) Textures[kv.Key] = kv.Value;
    }
}

public sealed class MaterialFunctionMatcher
{
    private readonly SxFactory _pattern;
    private readonly Func<Sx, Sx> _expand;
    private readonly Func<Sx, string?> _semantic;

    private readonly Dictionary<int, object> _bound = new();
    private readonly List<int> _log = [];
    private readonly Dictionary<int, Sx> _textures = new();
    private readonly List<int> _textureLog = [];
    private readonly List<(Sx Pattern, float Value)> _constraints = [];

    public MaterialFunctionMatcher(SxFactory pattern, Func<Sx, Sx> expand, Func<Sx, string?> semantic)
    {
        _pattern = pattern;
        _expand = expand;
        _semantic = semantic;
    }

    public static bool Approx(float a, float b, float tolerance = 1e-4f) =>
        MathF.Abs(a - b) <= tolerance * MathF.Max(1, MathF.Max(MathF.Abs(a), MathF.Abs(b)));

    public void Reset()
    {
        _bound.Clear();
        _log.Clear();
        _textures.Clear();
        _textureLog.Clear();
        _constraints.Clear();
    }

    public void Load(FunctionBinding binding)
    {
        Reset();
        foreach (var kv in binding.Values) Bind(Wildcard(kv.Key.Input, kv.Key.Lane), kv.Value);
        foreach (var kv in binding.Constants) Bind(Wildcard(kv.Key.Input, kv.Key.Lane), kv.Value);
        _log.Clear();
        foreach (var kv in binding.Textures) _textures[kv.Key] = kv.Value;
    }

    private Sx Wildcard(int input, int lane) => _pattern.Leaf(MaterialFunctionLibrary.WildcardCategory, input, lane);

    public bool Match(Sx pattern, Sx target)
    {
        if (!Unify(pattern, target)) return false;
        return Solve();
    }

    public FunctionBinding Binding()
    {
        var b = new FunctionBinding();
        foreach (var kv in _bound)
        {
            var leaf = _wildcards[kv.Key];
            if (kv.Value is Sx s) b.Values[(leaf.A, leaf.B)] = s;
            else b.Constants[(leaf.A, leaf.B)] = (float) kv.Value;
        }
        foreach (var kv in _textures) b.Textures[kv.Key] = kv.Value;
        return b;
    }

    private readonly Dictionary<int, Sx> _wildcards = new();

    private (int Bound, int Textures, int Constraints) Mark() => (_log.Count, _textureLog.Count, _constraints.Count);

    private void Rollback((int Bound, int Textures, int Constraints) mark)
    {
        for (var i = _log.Count - 1; i >= mark.Bound; i--) _bound.Remove(_log[i]);
        _log.RemoveRange(mark.Bound, _log.Count - mark.Bound);
        for (var i = _textureLog.Count - 1; i >= mark.Textures; i--) _textures.Remove(_textureLog[i]);
        _textureLog.RemoveRange(mark.Textures, _textureLog.Count - mark.Textures);
        _constraints.RemoveRange(mark.Constraints, _constraints.Count - mark.Constraints);
    }

    private void Bind(Sx wildcard, object value)
    {
        _bound[wildcard.Id] = value;
        _wildcards[wildcard.Id] = wildcard;
        _log.Add(wildcard.Id);
    }

    private bool IsWildcard(Sx p) => p.IsLeaf(MaterialFunctionLibrary.WildcardCategory);

    private bool Evaluable(Sx p)
    {
        switch (p.Kind)
        {
            case SxKind.Const: return true;
            case SxKind.Leaf: return IsWildcard(p) && (!_bound.TryGetValue(p.Id, out var v) || v is float);
            case SxKind.Op: return p.Args.All(Evaluable);
            default: return false;
        }
    }

    private bool HasUnbound(Sx p)
    {
        if (IsWildcard(p)) return !_bound.ContainsKey(p.Id);
        return p.Args.Any(HasUnbound);
    }

    private bool Unify(Sx p, Sx t)
    {
        t = _expand(t);
        if (IsWildcard(p))
        {
            if (_bound.TryGetValue(p.Id, out var existing))
                return existing is Sx s ? s == t : t.IsConst && Approx(t.Float, (float) existing);
            Bind(p, t.IsConst ? t.Float : t);
            return true;
        }

        if (p.IsConst) return t.IsConst && Approx(p.Float, t.Float);

        if (t.IsConst && Evaluable(p))
        {
            if (!HasUnbound(p)) return Evaluate(p) is { } v && Approx(v, t.Float);
            _constraints.Add((p, t.Float));
            return true;
        }

        if (p.IsLeaf(MaterialFunctionLibrary.SemanticCategory))
            /* A value can stand for more than one semantic, written apart with '|' */
            return _semantic(t) is { } semantic && semantic.Split('|').Contains(p.Label);

        if (p.Kind == SxKind.Sample)
        {
            if (t.Kind != SxKind.Sample || (t.C & 3) != p.C || t.Args.Length < p.Args.Length) return false;
            var input = -1 - p.A;
            if (_textures.TryGetValue(input, out var texture))
            {
                if (texture.A != t.A) return false;
            }
            else
            {
                _textures[input] = t;
                _textureLog.Add(input);
            }
            for (var i = 0; i < p.Args.Length; i++)
                if (!Unify(p.Args[i], t.Args[i])) return false;
            return true;
        }

        if (p.Kind != SxKind.Op) return false;

        if (p.Is("div") && t.Is("mul") && p.Args.Length == 2 && t.Args.Length == 2)
        {
            for (var i = 0; i < 2; i++)
            {
                var mark = Mark();
                if (Unify(p.Args[0], t.Args[i]) && Unify(_pattern.Op("rcp", p.Args[1]), t.Args[1 - i])) return true;
                Rollback(mark);
            }
            return false;
        }

        if (p.Is("rcp") && t.Is("div") && t.Args[0].IsFloat(1)) return Unify(p.Args[0], t.Args[1]);

        if (t.Kind != SxKind.Op || t.Op != p.Op || t.Args.Length != p.Args.Length) return false;

        if (p.Args.Length == 2 && SxFactory.Commutative.Contains(p.Op))
        {
            var mark = Mark();
            if (Unify(p.Args[0], t.Args[0]) && Unify(p.Args[1], t.Args[1])) return true;
            Rollback(mark);
            if (Unify(p.Args[0], t.Args[1]) && Unify(p.Args[1], t.Args[0])) return true;
            Rollback(mark);
            return false;
        }

        if (p.Is("dot"))
        {
            var n = p.Args.Length / 2;
            var mark = Mark();
            if (Enumerable.Range(0, p.Args.Length).All(i => Unify(p.Args[i], t.Args[i]))) return true;
            Rollback(mark);
            if (Enumerable.Range(0, p.Args.Length).All(i => Unify(p.Args[i], t.Args[i < n ? i + n : i - n]))) return true;
            Rollback(mark);
            return false;
        }

        for (var i = 0; i < p.Args.Length; i++)
            if (!Unify(p.Args[i], t.Args[i])) return false;
        return true;
    }

    private bool Solve()
    {
        for (var round = 0; round < 8; round++)
        {
            var progress = false;
            foreach (var (pattern, value) in _constraints)
            {
                var unbound = Unbound(pattern);
                if (unbound.Count != 1) continue;
                var w = unbound[0];
                if (pattern == w)
                {
                    Bind(w, value);
                    progress = true;
                    continue;
                }
                if (SolveFor(pattern, w, value) is not { } solved) return false;
                Bind(w, solved);
                progress = true;
            }
            if (!progress) break;
        }

        foreach (var (pattern, value) in _constraints)
        {
            if (Unbound(pattern).Count > 0) return false;
            if (Evaluate(pattern) is not { } v || !Approx(v, value, 1e-3f)) return false;
        }
        return true;
    }

    private List<Sx> Unbound(Sx p)
    {
        var result = new List<Sx>();
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>();
        stack.Push(p);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            if (IsWildcard(n) && !_bound.ContainsKey(n.Id)) result.Add(n);
            foreach (var a in n.Args) stack.Push(a);
        }
        return result;
    }

    private float? SolveFor(Sx pattern, Sx w, float target)
    {
        float? G(float x)
        {
            _bound[w.Id] = x;
            var v = Evaluate(pattern);
            _bound.Remove(w.Id);
            return v - target;
        }

        foreach (var start in new[] { target, 0f, 1f, -target, 0.5f, 2f, -1f })
        {
            var x0 = start;
            var x1 = start + MathF.Max(1e-3f, MathF.Abs(start) * 1e-2f);
            if (G(x0) is not { } g0 || G(x1) is not { } g1) continue;
            for (var i = 0; i < 40; i++)
            {
                if (MathF.Abs(g1) <= 1e-6f * MathF.Max(1, MathF.Abs(target))) return x1;
                if (g1 == g0) break;
                var x2 = x1 - g1 * (x1 - x0) / (g1 - g0);
                if (!float.IsFinite(x2)) break;
                x0 = x1;
                g0 = g1;
                x1 = x2;
                if (G(x1) is not { } next) break;
                g1 = next;
            }
        }
        return null;
    }

    private float? Evaluate(Sx p)
    {
        switch (p.Kind)
        {
            case SxKind.Const: return p.Float;
            case SxKind.Leaf: return IsWildcard(p) && _bound.TryGetValue(p.Id, out var v) && v is float f ? f : null;
            case SxKind.Op:
            {
                var a = new float[p.Args.Length];
                for (var i = 0; i < a.Length; i++)
                {
                    if (Evaluate(p.Args[i]) is not { } x) return null;
                    a[i] = x;
                }
                return p.Op switch
                {
                    "add" => a[0] + a[1],
                    "mul" => a[0] * a[1],
                    "div" => a[0] / a[1],
                    "neg" => -a[0],
                    "min" => MathF.Min(a[0], a[1]),
                    "max" => MathF.Max(a[0], a[1]),
                    "saturate" => Math.Clamp(a[0], 0, 1),
                    "abs" => MathF.Abs(a[0]),
                    "frc" => a[0] - MathF.Floor(a[0]),
                    "sqrt" => MathF.Sqrt(a[0]),
                    "rsq" => 1 / MathF.Sqrt(a[0]),
                    "rcp" => 1 / a[0],
                    "exp" => MathF.Pow(2, a[0]),
                    "log" => MathF.Log2(a[0]),
                    "sin" => MathF.Sin(a[0]),
                    "cos" => MathF.Cos(a[0]),
                    "round_ni" => MathF.Floor(a[0]),
                    "round_pi" => MathF.Ceiling(a[0]),
                    "round_ne" => MathF.Round(a[0], MidpointRounding.ToEven),
                    "round_z" => MathF.Truncate(a[0]),
                    "dot" => Enumerable.Range(0, a.Length / 2).Sum(i => a[i] * a[a.Length / 2 + i]),
                    _ => null
                };
            }
        }
        return null;
    }
}
