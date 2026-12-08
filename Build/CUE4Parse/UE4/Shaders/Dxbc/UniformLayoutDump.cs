// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

namespace CUE4Parse.UE4.Shaders.Dxbc;

public sealed class UniformLayoutDump
{
    public const string FileName = "uniform-layouts.json";

    public required string Path { get; init; }
    public required IReadOnlyDictionary<string, UniformLayout> Layouts { get; init; }

    private static readonly ConditionalWeakTable<object, UniformLayoutDump> Registered = new();

    public static void Register(object provider, UniformLayoutDump? dump)
    {
        Registered.Remove(provider);
        if (dump != null) Registered.Add(provider, dump);
    }

    public static UniformLayoutDump? For(object? provider) => provider != null && Registered.TryGetValue(provider, out var dump) ? dump : null;

    public static string? Discover(string archiveDirectory)
    {
        var directory = new DirectoryInfo(archiveDirectory);
        for (var depth = 0; directory != null && depth < 5; depth++, directory = directory.Parent)
        {
            foreach (var candidate in new[] { System.IO.Path.Combine(directory.FullName, FileName), System.IO.Path.Combine(directory.FullName, "Binaries", "Win64", FileName) })
                if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static UniformLayoutDump Load(string path)
    {
        var root = JObject.Parse(File.ReadAllText(path));
        var layouts = new Dictionary<string, UniformLayout>();
        foreach (var s in root["structs"] ?? new JArray())
        {
            var variable = (string?) s["variable"];
            if (variable == null || layouts.ContainsKey(variable)) continue;
            layouts[variable] = ToLayout(s["members"] as JArray ?? []);
        }
        return new UniformLayoutDump { Path = path, Layouts = layouts };
    }

    public static UniformLayout ToLayout(JArray members)
    {
        var values = new List<UniformMember>();
        var resources = new List<string>();
        foreach (var m in members)
        {
            var name = (string) m["name"]!;
            if (name.EndsWith("_UB", StringComparison.Ordinal)) name = name[..^3];
            var baseType = (string) m["baseType"]!;
            switch (baseType)
            {
                case "texture" or "sampler" or "srv" or "uav":
                    resources.Add(name);
                    continue;
                case "struct":
                    continue;
            }
            var components = Math.Max(1, (int) m["rows"]! * (int) m["columns"]!);
            var count = Math.Max(1, (int) m["elements"]!);
            var kind = baseType switch
            {
                "float32" => 'f',
                "int32" => 'i',
                _ => 'u'
            };
            values.Add(new UniformMember(name, (int) m["offset"]!, components, count, kind));
        }
        return new UniformLayout(values.OrderBy(v => v.Offset).ToArray(), resources.ToArray());
    }
}
