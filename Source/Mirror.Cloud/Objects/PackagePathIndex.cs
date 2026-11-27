using System.Runtime.CompilerServices;

using Mirror.Resources.Framework.Base;

namespace Mirror.Cloud.Objects;

/* Every package path a provider mounts, sorted, and the same paths by the asset's own name.
 *
 * Finding the assets under a folder, or every asset with a name, used to read every file the game
 * mounts on every request: well over a million of them for a large game, most of them not packages
 * at all. Sorted, the paths under a folder sit next to each other and are found by a binary search,
 * and the paths for a name are one lookup.
 *
 * Built the first time a provider is asked and again whenever it has mounted more since, which is
 * what its file count says. */
internal sealed class PackagePathIndex
{
    private static readonly ConditionalWeakTable<BaseProvider, PackagePathIndex> Indexes = new();
    private static readonly object BuildGate = new();

    private readonly int filesCount;

    /* Package paths without their extension, each once, in OrdinalIgnoreCase order */
    public string[] Paths { get; }

    /* Package paths by the name of the asset file (Foo for .../Foo.uasset), .uasset only */
    private readonly Dictionary<string, List<string>> byName;

    private PackagePathIndex(BaseProvider provider)
    {
        filesCount = provider.Files.Count;

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in provider.Files.Values)
        {
            if (file is null || !file.IsUePackage) continue;

            var path = file.PathWithoutExtension;

            if (!paths.Add(path)) continue;

            if (!file.Extension.Equals("uasset", StringComparison.OrdinalIgnoreCase)) continue;

            var slash = path.LastIndexOf('/');
            var name = slash < 0 ? path : path[(slash + 1)..];

            if (!byName.TryGetValue(name, out var named)) byName[name] = named = [];

            named.Add(path);
        }

        Paths = paths.ToArray();
        Array.Sort(Paths, StringComparer.OrdinalIgnoreCase);
    }

    public static PackagePathIndex For(BaseProvider provider)
    {
        if (Indexes.TryGetValue(provider, out var index) && index.filesCount == provider.Files.Count) return index;

        /* One build at a time: a second request arriving while it is built waits for it rather
         * than building its own */
        lock (BuildGate)
        {
            if (Indexes.TryGetValue(provider, out index) && index.filesCount == provider.Files.Count) return index;

            index = new PackagePathIndex(provider);
            Indexes.AddOrUpdate(provider, index);

            return index;
        }
    }

    /* Every path starting with Prefix, in order */
    public IEnumerable<string> StartingWith(string prefix)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        int low = 0, high = Paths.Length;

        /* The first path not ordered before the prefix */
        while (low < high)
        {
            var middle = low + (high - low) / 2;

            if (comparer.Compare(Paths[middle], prefix) < 0) low = middle + 1;
            else high = middle;
        }

        for (var at = low; at < Paths.Length && Paths[at].StartsWith(prefix, StringComparison.OrdinalIgnoreCase); at++)
        {
            yield return Paths[at];
        }
    }

    /* Every .uasset package named Name, wherever it sits */
    public IReadOnlyList<string> Named(string name) =>
        byName.TryGetValue(name, out var named) ? named : [];
}
