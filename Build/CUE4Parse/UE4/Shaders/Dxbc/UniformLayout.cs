// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System.Collections.Generic;

namespace CUE4Parse.UE4.Shaders.Dxbc;

public readonly record struct UniformMember(string Name, int Offset, int Components, int Count, char Kind);

public sealed class UniformLayout(UniformMember[] members, string[] resources)
{
    public UniformMember[] Members { get; } = members;
    public IReadOnlyList<string> Resources { get; } = resources;

    public string? ResourceName(int index) => index >= 0 && index < Resources.Count ? Resources[index] : null;

    public bool TryResolve(int row, int component, out UniformMember member, out int element, out int index)
        => Resolve(Members, row, component, out member, out element, out index);

    public static bool Resolve(UniformMember[] members, int row, int component, out UniformMember member, out int element, out int index)
    {
        var offset = row * 16 + component * 4;
        member = default;
        element = 0;
        index = 0;
        var lo = 0;
        var hi = members.Length - 1;
        var found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (members[mid].Offset <= offset)
            {
                found = mid;
                lo = mid + 1;
            }
            else hi = mid - 1;
        }
        if (found < 0) return false;
        member = members[found];
        var local = offset - member.Offset;
        var stride = member.Count > 1 ? (member.Components * 4 + 15) / 16 * 16 : member.Components * 4;
        element = stride > 0 ? local / stride : 0;
        var within = stride > 0 ? local % stride : local;
        index = within / 4;
        return element < member.Count && index < member.Components;
    }

    public static string Label(string prefix, UniformMember member, int element, int index)
    {
        var label = member.Count > 1 ? $"{prefix}.{member.Name}[{element}]" : $"{prefix}.{member.Name}";
        return label + member.Components switch
        {
            1 => "",
            16 => $"[{index / 4}][{index % 4}]",
            12 => $"[{index / 4}][{index % 4}]",
            _ => "." + "xyzw"[index]
        };
    }
}
