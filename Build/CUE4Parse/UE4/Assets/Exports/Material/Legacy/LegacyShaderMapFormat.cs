// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System.Collections.Generic;
using System.Linq;

namespace CUE4Parse.UE4.Assets.Exports.Material.Legacy;

public sealed record LegacyShaderMapFormat(
    bool ParameterInfoIndex,
    bool MaterialLayers,
    bool PermutationDependencies,
    bool ExtendedCompilationOutput,
    bool AbsoluteShaderEnd,
    bool TrailingInt)
{
    public static readonly LegacyShaderMapFormat UE416 = new(false, false, false, false, false, false);
    public static readonly LegacyShaderMapFormat UE420 = new(true, true, true, true, true, true);

    private bool[] Flags => [ParameterInfoIndex, MaterialLayers, PermutationDependencies, ExtendedCompilationOutput, AbsoluteShaderEnd, TrailingInt];

    private static readonly string[] FlagNames =
        ["parameter info index", "material layers", "permutation dependencies", "extended compilation output", "absolute shader end", "trailing int"];

    public int Distance(LegacyShaderMapFormat other) => Flags.Zip(other.Flags).Count(p => p.First != p.Second);

    public LegacyShaderMapFormat Nearest
    {
        get
        {
            var to416 = Distance(UE416);
            var to420 = Distance(UE420);
            return to416 < to420 || to416 == to420 && !ExtendedCompilationOutput ? UE416 : UE420;
        }
    }

    public bool IsKnown => this == UE416 || this == UE420;

    public string Describe()
    {
        var nearest = Nearest;
        var name = nearest == UE416 ? "4.16" : "4.20";
        var differs = Flags.Select((f, i) => (f, i)).Where(p => p.f != nearest.Flags[p.i]).Select(p => (p.f ? "with " : "without ") + FlagNames[p.i]);
        return $"{name} layout {string.Join(", ", differs)}";
    }

    public static IEnumerable<LegacyShaderMapFormat> All()
    {
        for (var bits = 0; bits < 1 << 6; bits++)
            yield return new LegacyShaderMapFormat((bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0, (bits & 8) != 0, (bits & 16) != 0, (bits & 32) != 0);
    }

    public static IEnumerable<LegacyShaderMapFormat> Candidates(LegacyShaderMapFormat preferred) =>
        All().OrderBy(f => f.Distance(preferred)).ThenBy(f => f.Distance(preferred.Nearest));
}
