// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Shaders.Dxbc;

namespace CUE4Parse.UE4.Assets.Exports.Material.Reconstruction;

/* A Noise expression set to "Fast Gradient - 3D Texture" compiles to MaterialExpressionNoise in
 * Common.ush: one FastGradientPerlinNoise3D_TEX per level (Random.ush), each a View.PerlinNoise3DTexture
 * read wrapped in some forty scalar ops, summed with per-level weights and remapped to the output
 * range. The levels unroll, so a six-level noise leaves several hundred nodes behind.
 *
 * "Simplex - Texture Based" is the same loop around SimplexNoise3D_TEX instead: the position skewed onto
 * the simplex grid, its four corners' gradients read from View.PerlinNoiseGradientTexture and their
 * falloffs summed. Its levels are found by the skew and checked the same way.
 *
 * Nothing here is matched by shape. Every level is checked against the engine formula numerically,
 * the node standing for the expression's output is the topmost one that is exactly an affine
 * function of the level values, and the expression's settings are solved from the weights of that
 * function. A level or output that does not check out exactly is left inline. */
public sealed partial class MaterialGraphEmitter
{
    private const string PerlinNoiseTexture = "View.PerlinNoise3DTexture";
    private const string GradientNoiseTexture = "View.PerlinNoiseGradientTexture";
    private const int NoiseExtent = 16;
    private const int GradientExtent = 128;

    private sealed class NoiseLevel
    {
        /* Every texture read the level makes, for the mask that ties nodes to levels */
        public required Sx[] Samples;
        public required Sx[] Position;
        public bool Simplex;

        /* A simplex level's four corner reads, each its gradient's x, y and z channels */
        public Sx[][] Corners = [];
    }

    private sealed class NoiseExpression
    {
        public required Sx[] Position;
        public bool Simplex;
        public float Scale;
        public int Levels;
        public bool Turbulence;
        public float OutputMin;
        public float OutputMax;
        public float LevelScale;
        public float FilterWidth;
    }

    private readonly Dictionary<int, NoiseExpression> _noiseRoots = new();
    private readonly Dictionary<NoiseExpression, Value> _noiseValues = new();

    private void FindNoise(IEnumerable<Sx> roots)
    {
        var nodes = new List<Sx>();
        var parents = new Dictionary<int, List<Sx>>();
        var seen = new HashSet<int>();
        var stack = new Stack<Sx>(roots);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n.Id)) continue;
            nodes.Add(n);
            foreach (var a in n.Args)
            {
                if (!parents.TryGetValue(a.Id, out var list)) parents[a.Id] = list = [];
                list.Add(n);
                stack.Push(a);
            }
        }

        var levels = new List<NoiseLevel>();
        foreach (var group in nodes.Where(IsPerlinSample).GroupBy(n => string.Join(",", n.Args.Select(a => a.Id))))
        {
            var samples = new Sx?[4];
            foreach (var s in group) samples[s.C & 3] = s;
            if (samples.Any(s => s == null)) continue;
            var first = samples[0]!;
            if (first.Args.Length < 3 || (first.Args.Length > 3 && !first.Args[3].IsFloat(0))) continue;
            var position = new Sx[3];
            var found = true;
            for (var k = 0; k < 3 && found; k++)
            {
                var candidates = LevelPositions(first.Args[k]);
                if (candidates.Count == 1) position[k] = candidates[0];
                else found = false;
            }
            if (found) levels.Add(new NoiseLevel { Samples = samples!, Position = position });
        }
        levels.AddRange(SimplexLevels(nodes));
        if (levels.Count == 0 || levels.Count > 64) return;

        var draws = 2 * levels.Count + 10;
        var values = new Dictionary<int, double>[draws];
        var levelValues = new double[draws][];
        for (var d = 0; d < draws; d++)
        {
            values[d] = new Dictionary<int, double>();
            levelValues[d] = new double[levels.Count];
        }

        var valid = new bool[levels.Count];
        for (var i = 0; i < levels.Count; i++)
        {
            valid[i] = true;
            for (var d = 0; d < draws && valid[i]; d++)
            {
                var memo = values[d];
                if (levels[i].Simplex)
                {
                    if (SimplexValue(levels[i], memo, d) is { } value) levelValues[d][i] = value;
                    else valid[i] = false;
                    continue;
                }
                var xyz = levels[i].Position.Select(p => Wrap(Evaluate(p, d, memo))).ToArray();
                for (var k = 0; k < 3; k++)
                {
                    var uvw = xyz[k] - Frac(xyz[k]);
                    var t = Frac(xyz[k]);
                    var expected = (uvw + t * t * t * (t * (t * 6 - 15) + 10)) / NoiseExtent + 0.5 / NoiseExtent;
                    if (!Close(Evaluate(levels[i].Samples[0].Args[k], d, memo), expected)) valid[i] = false;
                }
                var s = levels[i].Samples.Select(x => Evaluate(x, d, memo)).ToArray();
                var n = Enumerable.Range(0, 3).Select(k => s[k] * 255.0 / 127.0 - 1).ToArray();
                levelValues[d][i] = xyz[0] * n[0] + xyz[1] * n[1] + xyz[2] * n[2] - (s[3] * 255.0 - 127);
            }
        }

        var masks = new Dictionary<int, ulong>();
        ulong Mask(Sx n)
        {
            if (masks.TryGetValue(n.Id, out var m)) return m;
            m = 0;
            if (IsNoiseSample(n))
            {
                var index = levels.FindIndex(l => l.Samples.Contains(n));
                if (index >= 0) m = 1UL << index;
            }
            foreach (var a in n.Args) m |= Mask(a);
            masks[n.Id] = m;
            return m;
        }

        var fits = new Dictionary<int, (int[] Levels, double[] Weights, double Offset, bool Turbulence)?>();
        (int[] Levels, double[] Weights, double Offset, bool Turbulence)? Fit(Sx n)
        {
            if (fits.TryGetValue(n.Id, out var cached)) return cached;
            (int[], double[], double, bool)? result = null;
            var mask = Mask(n);
            if (n.Kind == SxKind.Op && mask != 0)
            {
                var used = Enumerable.Range(0, levels.Count).Where(i => (mask >> i & 1) != 0).ToArray();
                if (used.All(i => valid[i]))
                {
                    foreach (var turbulence in new[] { false, true })
                    {
                        if (Affine(n, used, turbulence) is { } fit)
                        {
                            result = (used, fit.Weights, fit.Offset, turbulence);
                            break;
                        }
                    }
                }
            }
            fits[n.Id] = result;
            return result;
        }

        (double[] Weights, double Offset)? Affine(Sx n, int[] used, bool turbulence)
        {
            var columns = used.Length + 1;
            if (draws < columns + 4) return null;
            var a = new double[columns, columns];
            var b = new double[columns];
            var targets = new double[draws];
            for (var d = 0; d < draws; d++)
            {
                targets[d] = Evaluate(n, d, values[d]);
                if (!double.IsFinite(targets[d])) return null;
                var row = Row(d);
                for (var r = 0; r < columns; r++)
                {
                    b[r] += row[r] * targets[d];
                    for (var c = 0; c < columns; c++) a[r, c] += row[r] * row[c];
                }
            }
            if (SolveLinear(a, b) is not { } x) return null;
            for (var d = 0; d < draws; d++)
            {
                var row = Row(d);
                var predicted = Enumerable.Range(0, columns).Sum(c => row[c] * x[c]);
                if (!Close(predicted, targets[d])) return null;
            }
            if (Enumerable.Range(0, used.Length).Any(i => Math.Abs(x[i + 1]) < 1e-9)) return null;
            return (x.Skip(1).ToArray(), x[0]);

            double[] Row(int d)
            {
                var row = new double[columns];
                row[0] = 1;
                for (var i = 0; i < used.Length; i++)
                {
                    var v = levelValues[d][used[i]];
                    row[i + 1] = turbulence ? Math.Abs(v) : v;
                }
                return row;
            }
        }

        bool HasFittingParent(Sx n) => parents.TryGetValue(n.Id, out var list) && list.Any(p => Fit(p) != null);

        var claimed = 0UL;
        foreach (var n in nodes.OrderByDescending(n => n.Id))
        {
            if (Fit(n) == null || HasFittingParent(n)) continue;
            Accept(n);
        }

        void Accept(Sx n)
        {
            if (Fit(n) is not { } fit || (Mask(n) & claimed) != 0) return;
            if (Describe(fit.Levels, fit.Weights, fit.Offset, fit.Turbulence) is { } noise)
            {
                _noiseRoots[n.Id] = noise;
                claimed |= Mask(n);
                return;
            }
            foreach (var a in n.Args) Accept(a);
        }

        NoiseExpression? Describe(int[] used, double[] weights, double offset, bool turbulence)
        {
            var count = used.Length;
            /* One expression's levels are all of one function */
            if (used.Any(i => levels[i].Simplex != levels[used[0]].Simplex)) return null;
            var order = new int[count];
            var levelScale = 2.0;
            if (count == 1)
            {
                order[0] = 0;
            }
            else
            {
                double? Ratio(int from, int to)
                {
                    double? r = null;
                    for (var d = 0; d < draws; d++)
                    {
                        for (var k = 0; k < 3; k++)
                        {
                            var x0 = Evaluate(levels[used[from]].Position[k], d, values[d]);
                            var x1 = Evaluate(levels[used[to]].Position[k], d, values[d]);
                            if (Math.Abs(x0) < 1e-9) return null;
                            var q = x1 / x0;
                            if (r == null) r = q;
                            else if (!Close(q, r.Value)) return null;
                        }
                    }
                    return r;
                }

                var start = Enumerable.Range(0, count).Where(j => !Enumerable.Range(0, count).Any(i => i != j && Ratio(i, j) is > 1)).ToList();
                if (start.Count != 1) return null;
                order[0] = start[0];
                var placed = new HashSet<int> { start[0] };
                double? scale = null;
                for (var step = 1; step < count; step++)
                {
                    var next = Enumerable.Range(0, count).Where(j => !placed.Contains(j))
                        .Select(j => (j, Ratio(order[step - 1], j)))
                        .Where(p => p.Item2 is > 1)
                        .OrderBy(p => p.Item2!.Value)
                        .FirstOrDefault(p => scale == null || Close(p.Item2!.Value, scale.Value));
                    if (next.Item2 == null) return null;
                    scale ??= next.Item2;
                    order[step] = next.j;
                    placed.Add(next.j);
                }
                levelScale = scale!.Value;
            }

            var w = order.Select(i => weights[i]).ToArray();
            var filter = 0.0;
            if (count > 1)
            {
                var keep = w[1] / w[0] * levelScale;
                if (!Close(keep, 1))
                {
                    if (keep is <= 0 or >= 1) return null;
                    filter = (1 - keep) / levelScale;
                }
            }
            double Keep(int i) => Math.Clamp(1 - filter * Math.Pow(levelScale, i), 0, 1);
            var expected = new double[count];
            var running = 1.0;
            for (var i = 0; i < count; i++)
            {
                running *= Keep(i);
                expected[i] = running / Math.Pow(levelScale, i);
            }
            if (expected[0] <= 0) return null;
            var amplitude = w[0] / expected[0];
            for (var i = 1; i < count; i++)
                if (!Close(w[i], amplitude * expected[i])) return null;

            var range = turbulence ? amplitude : 2 * amplitude;
            var minimum = turbulence ? offset : offset - amplitude;

            var first = levels[used[order[0]]].Position;
            var position = first;
            var positionScale = 1.0;
            if (first.All(p => p.Is("mul") && p.Args.Length == 2 && p.Args.Any(x => x.IsConst)))
            {
                var constants = first.Select(p => p.Args.First(x => x.IsConst).Float).ToArray();
                if (constants.All(c => c == constants[0]) && constants[0] != 0)
                {
                    positionScale = constants[0];
                    position = first.Select(p => p.Args.First(x => !x.IsConst)).ToArray();
                }
            }

            position = position.Select(UnwrapTile).ToArray();

            return new NoiseExpression
            {
                Position = position,
                Simplex = levels[used[0]].Simplex,
                Scale = Tidy(positionScale),
                Levels = count,
                Turbulence = turbulence,
                OutputMin = Tidy(minimum),
                OutputMax = Tidy(minimum + range),
                LevelScale = Tidy(levelScale),
                FilterWidth = Tidy(filter / positionScale)
            };
        }
    }

    private const double LwcTileSize = 2097152;

    /* An LWC position reaches the noise demoted to float as Y - TileSize * floor(0.5 + Y / TileSize),
     * which the engine writes itself whenever the Position pin is fed a world position. Connecting Y
     * makes it write the same thing again, so only Y is kept. Checked by forcing Y past the tile edge. */
    private static Sx UnwrapTile(Sx lane)
    {
        if (!lane.Is("add") || lane.Args.Length != 2) return lane;
        for (var i = 0; i < 2; i++)
        {
            var y = lane.Args[i];
            var wrap = lane.Args[1 - i];
            if (!Contains(wrap, "round_ni") || !Reaches(wrap, y)) continue;
            var exact = true;
            foreach (var value in new[] { 3_141_592.5, -5_300_001.25, 1234.5, 1_048_575.75, -1_048_577.5 })
            {
                var memo = new Dictionary<int, double> { [y.Id] = value };
                if (!Close(Evaluate(lane, 0, memo), value - LwcTileSize * Math.Floor(0.5 + value / LwcTileSize))) exact = false;
            }
            if (exact) return y;
        }
        return lane;

        static bool Contains(Sx n, string op) => n.Is(op) || n.Args.Any(a => Contains(a, op));
        static bool Reaches(Sx n, Sx target) => n == target || n.Args.Any(a => Reaches(a, target));
    }

    private static bool IsPerlinSample(Sx n) => n.Kind == SxKind.Sample && n.Label == PerlinNoiseTexture;
    private static bool IsNoiseSample(Sx n) => n.Kind == SxKind.Sample && n.Label is PerlinNoiseTexture or GradientNoiseTexture;

    /* Simplex levels, one per skew: SkewSimplex adds dot(EvalPos, 1/3) to each lane, and every corner the
     * level reads is addressed from it. A corner is the x, y and z reads of one texel. */
    private static List<NoiseLevel> SimplexLevels(List<Sx> nodes)
    {
        var corners = new List<Sx[]>();
        foreach (var group in nodes.Where(n => n.Kind == SxKind.Sample && n.Label == GradientNoiseTexture).GroupBy(n => string.Join(",", n.Args.Select(a => a.Id))))
        {
            var channels = new Sx?[3];
            foreach (var s in group)
                if ((s.C & 3) < 3) channels[s.C & 3] = s;
            if (channels.All(c => c != null) && channels[0]!.Args.Length >= 2) corners.Add(channels!);
        }

        var levels = new List<NoiseLevel>();
        var skewed = corners.Select(c => (Corner: c, Skew: SimplexSkew(c[0].Args[0]))).Where(c => c.Skew != null);
        foreach (var level in skewed.GroupBy(c => c.Skew!.Id))
        {
            var reads = level.Select(c => c.Corner).ToArray();
            if (reads.Length != 4) continue;
            var skew = level.First().Skew!;
            levels.Add(new NoiseLevel
            {
                Samples = reads.SelectMany(c => c).ToArray(),
                Position = skew.Args.Take(3).ToArray(),
                Simplex = true,
                Corners = reads
            });
        }
        return levels;
    }

    private static Sx? SimplexSkew(Sx coordinate)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<(Sx Node, int Depth)>();
        stack.Push((coordinate, 0));
        while (stack.Count > 0)
        {
            var (n, depth) = stack.Pop();
            if (!seen.Add(n.Id) || depth > 16) continue;
            if (n.Is("dot") && n.Args.Length == 6 && n.Args.Skip(3).All(a => a.IsConst && MaterialFunctionMatcher.Approx(a.Float, 1f / 3f))) return n;
            foreach (var a in n.Args) stack.Push((a, depth + 1));
        }
        return null;
    }

    /* SimplexNoise3D_TEX (Random.ush) at the level's position for one draw, with the level's own reads as
     * its gradients. Each read's texture coordinate has to land on a corner the engine would read. */
    private static double? SimplexValue(NoiseLevel level, Dictionary<int, double> memo, int draw)
    {
        var p = level.Position.Select(x => Evaluate(x, draw, memo)).ToArray();
        var skew = (p[0] + p[1] + p[2]) / 3;
        var o = p.Select(x => x + skew).ToArray();
        var a = o.Select(Math.Floor).ToArray();
        var f = Enumerable.Range(0, 3).Select(k => o[k] - a[k]).ToArray();
        var largest = Math.Max(f[0], Math.Max(f[1], f[2]));
        var smallest = Math.Min(f[0], Math.Min(f[1], f[2]));
        var expected = new[]
        {
            a,
            a.Select(x => x + 1).ToArray(),
            Enumerable.Range(0, 3).Select(k => a[k] + (largest == f[k] ? 1 : 0)).ToArray(),
            Enumerable.Range(0, 3).Select(k => a[k] + (smallest != f[k] ? 1 : 0)).ToArray()
        };

        double U(double[] c) => (c[0] + c[2] * 17 + 0.5) / GradientExtent;
        double V(double[] c) => (c[1] + c[2] * 89 + 0.5) / GradientExtent;

        var total = 0.0;
        var used = new bool[4];
        foreach (var corner in level.Corners)
        {
            var u = Evaluate(corner[0].Args[0], draw, memo);
            var v = Evaluate(corner[0].Args[1], draw, memo);
            /* Two corners can be the same texel, so the first one not yet taken that fits is used */
            var at = Enumerable.Range(0, 4).FirstOrDefault(i => !used[i] && Close(u, U(expected[i])) && Close(v, V(expected[i])), -1);
            if (at < 0) return null;
            used[at] = true;

            var c = expected[at];
            var unskew = (c[0] + c[1] + c[2]) / 6;
            var delta = Enumerable.Range(0, 3).Select(k => p[k] - (c[k] - unskew)).ToArray();
            var weight = Math.Clamp(0.6 - delta.Sum(x => x * x), 0, 1);
            weight *= weight;
            weight *= weight;
            var gradient = corner.Select(x => Evaluate(x, draw, memo) * 2 - 1).ToArray();
            total += (gradient[0] * delta[0] + gradient[1] * delta[1] + gradient[2] * delta[2]) * weight;
        }
        return 32 * total;
    }

    /* The level's position is what sits under frac(x / 15) in each texture coordinate */
    private static List<Sx> LevelPositions(Sx coordinate)
    {
        var found = new List<Sx>();
        var seen = new HashSet<int>();
        var stack = new Stack<(Sx Node, int Depth)>();
        stack.Push((coordinate, 0));
        while (stack.Count > 0)
        {
            var (n, depth) = stack.Pop();
            if (!seen.Add(n.Id) || depth > 12) continue;
            if (n.Is("frc") && n.Args.Length == 1)
            {
                var inner = n.Args[0];
                if (inner.Is("mul") && inner.Args.Length == 2)
                {
                    for (var i = 0; i < 2; i++)
                        if (inner.Args[i].IsConst && MaterialFunctionMatcher.Approx(inner.Args[i].Float, 1f / (NoiseExtent - 1)) && !found.Contains(inner.Args[1 - i]))
                            found.Add(inner.Args[1 - i]);
                }
                else if (inner.Is("div") && inner.Args.Length == 2 && inner.Args[1].IsFloat(NoiseExtent - 1) && !found.Contains(inner.Args[0]))
                {
                    found.Add(inner.Args[0]);
                }
            }
            foreach (var a in n.Args) stack.Push((a, depth + 1));
        }
        return found;
    }

    /* Settings come out of a least-squares solve, so a 0 the author typed reads back as 3e-8. The
     * shader holds them as 32-bit floats, which carry about seven significant digits. */
    private static float Tidy(double x)
    {
        if (Math.Abs(x) < 1e-6) return 0;
        var digits = 6 - (int) Math.Floor(Math.Log10(Math.Abs(x)));
        return (float) (digits is >= 0 and <= 15 ? Math.Round(x, digits) : x);
    }

    private static double Frac(double x) => x - Math.Floor(x);
    private static double Wrap(double x) => Frac(x / (NoiseExtent - 1)) * (NoiseExtent - 1);

    private static bool Close(double a, double b) => Math.Abs(a - b) <= 1e-6 * Math.Max(1, Math.Max(Math.Abs(a), Math.Abs(b)));

    /* A stand-in value for anything that is not arithmetic this file can follow: a leaf, a parameter,
     * an ordinary texture read, an integer op. Fixed per node and draw, so a node used twice is the
     * same value both times. Perlin reads stay inside the texture's 0..1 range. */
    private static double Random(Sx n, int draw)
    {
        var h = (ulong) (uint) n.Id * 0x9E3779B97F4A7C15UL ^ (ulong) (draw + 1) * 0xC2B2AE3D27D4EB4FUL;
        h ^= h >> 33;
        h *= 0xFF51AFD7ED558CCDUL;
        h ^= h >> 33;
        var unit = (h >> 11) * (1.0 / (1UL << 53));
        return IsNoiseSample(n) ? unit : unit * 6 - 3 + (unit < 0.5 ? -0.25 : 0.25);
    }

    private static double Evaluate(Sx n, int draw, Dictionary<int, double> memo, Func<Sx, Sx>? expand = null)
    {
        if (expand != null) n = expand(n);
        if (memo.TryGetValue(n.Id, out var cached)) return cached;
        double result;
        if (n.Kind == SxKind.Const) result = n.Float;
        else if (n.Kind != SxKind.Op) result = Random(n, draw);
        else
        {
            var a = n.Args;
            double A(int i) => Evaluate(a[i], draw, memo, expand);
            result = n.Op switch
            {
                "add" when a.Length == 2 => A(0) + A(1),
                "mul" when a.Length == 2 => A(0) * A(1),
                "div" when a.Length == 2 => A(0) / A(1),
                "neg" => -A(0),
                "abs" => Math.Abs(A(0)),
                "frc" => Frac(A(0)),
                "min" => Math.Min(A(0), A(1)),
                "max" => Math.Max(A(0), A(1)),
                "saturate" => Math.Clamp(A(0), 0, 1),
                "sqrt" => Math.Sqrt(A(0)),
                "rsq" => 1 / Math.Sqrt(A(0)),
                "rcp" => 1 / A(0),
                "exp" => Math.Pow(2, A(0)),
                "log" => Math.Log2(A(0)),
                "sin" => Math.Sin(A(0)),
                "cos" => Math.Cos(A(0)),
                "round_ni" => Math.Floor(A(0)),
                "round_pi" => Math.Ceiling(A(0)),
                "round_ne" => Math.Round(A(0), MidpointRounding.ToEven),
                "round_z" => Math.Truncate(A(0)),
                "dot" when a.Length % 2 == 0 => Enumerable.Range(0, a.Length / 2).Sum(i => A(i) * A(a.Length / 2 + i)),
                "lt" => A(0) < A(1) ? 1 : 0,
                "ge" => A(0) >= A(1) ? 1 : 0,
                "eq" => A(0) == A(1) ? 1 : 0,
                "ne" => A(0) != A(1) ? 1 : 0,
                "select" when a.Length == 3 => A(0) != 0 ? A(1) : A(2),
                _ => Random(n, draw)
            };
        }
        memo[n.Id] = result;
        return result;
    }

    private static double[]? SolveLinear(double[,] a, double[] b)
    {
        var n = b.Length;
        var m = (double[,]) a.Clone();
        var x = (double[]) b.Clone();
        for (var col = 0; col < n; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < n; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < 1e-12) return null;
            if (pivot != col)
            {
                for (var c = 0; c < n; c++) (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
                (x[col], x[pivot]) = (x[pivot], x[col]);
            }
            for (var r = 0; r < n; r++)
            {
                if (r == col) continue;
                var f = m[r, col] / m[col, col];
                if (f == 0) continue;
                for (var c = col; c < n; c++) m[r, c] -= f * m[col, c];
                x[r] -= f * x[col];
            }
        }
        for (var i = 0; i < n; i++) x[i] /= m[i, i];
        return x;
    }

    private Value EmitNoise(NoiseExpression noise)
    {
        if (_noiseValues.TryGetValue(noise, out var done)) return done;
        var position = Lanes(noise.Position);
        var e = Create("Noise");
        Connect(e, "Position", position);
        e.Properties["Scale"] = noise.Scale;
        e.Properties["Quality"] = 1;
        e.Properties["NoiseFunction"] = noise.Simplex ? "ENoiseFunction::NOISEFUNCTION_SimplexTex" : "ENoiseFunction::NOISEFUNCTION_GradientTex3D";
        e.Properties["bTurbulence"] = noise.Turbulence;
        e.Properties["Levels"] = noise.Levels;
        e.Properties["OutputMin"] = noise.OutputMin;
        e.Properties["OutputMax"] = noise.OutputMax;
        e.Properties["LevelScale"] = noise.LevelScale;
        e.Properties["bTiling"] = false;
        if (noise.FilterWidth != 0) Connect(e, "FilterWidth", Constant(noise.FilterWidth));
        var value = Out(e);
        _noiseValues[noise] = value;
        return value;
    }
}
