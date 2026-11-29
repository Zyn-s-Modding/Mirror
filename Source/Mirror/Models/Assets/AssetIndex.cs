using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Mirror.Cloud.Objects;
using Mirror.Resources.Framework.Base;

namespace Mirror.Models.Assets;

/* Every asset a profile mounts, laid out as folders.
 *
 * Read off the same sorted package index the Cloud answers folder requests from, so the browser and
 * Reflection see one list. Sorted, everything under a folder sits in one run of it, which is what lets
 * a folder be searched without reading the rest. */
public sealed class AssetIndex
{
    private AssetIndex(BaseProvider provider, string[] paths)
    {
        Provider = provider;
        Paths = paths;
    }

    public BaseProvider Provider { get; }

    /* Package paths without their extension, in OrdinalIgnoreCase order */
    public string[] Paths { get; }

    public List<AssetFolder> Roots { get; } = [];

    public int AssetCount { get; private set; }

    public int FolderCount { get; private set; }

    private readonly Dictionary<string, AssetFolder> folders = new(StringComparer.OrdinalIgnoreCase);

    public static AssetIndex Build(BaseProvider provider, CancellationToken cancellationToken)
    {
        var index = new AssetIndex(provider, PackagePathIndex.For(provider).Paths);

        AssetFolder? last = null;

        for (var at = 0; at < index.Paths.Length; at++)
        {
            if ((at & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            var path = index.Paths[at];

            /* Editor-only side files ("Foo.o.uasset") are not assets of their own */
            if (path.EndsWith(".o", StringComparison.OrdinalIgnoreCase)) continue;

            var slash = path.LastIndexOf('/');
            if (slash <= 0) continue;

            /* Sorted, so the next asset is most often in the folder of the last one */
            var folder = last is not null && path.AsSpan(0, slash).Equals(last.Path, StringComparison.OrdinalIgnoreCase)
                ? last
                : index.FolderFor(path[..slash]);

            folder.Assets.Add(at);
            index.AssetCount++;

            last = folder;
        }

        foreach (var root in index.Roots) Total(root);

        Sort(index.Roots);

        foreach (var root in index.Roots) root.Prime();

        index.FolderCount = index.folders.Count;

        return index;
    }

    public AssetFolder? Find(string path) => folders.GetValueOrDefault(path.Trim('/'));

    private AssetFolder FolderFor(string path)
    {
        if (folders.TryGetValue(path, out var known)) return known;

        var slash = path.LastIndexOf('/');
        var parent = slash > 0 ? FolderFor(path[..slash]) : null;

        var folder = new AssetFolder(slash > 0 ? path[(slash + 1)..] : path, path, parent);
        folders[path] = folder;

        if (parent is null) Roots.Add(folder);
        else parent.SubFolders.Add(folder);

        return folder;
    }

    private static int Total(AssetFolder folder)
    {
        var total = folder.Assets.Count;

        foreach (var child in folder.SubFolders) total += Total(child);

        folder.TotalCount = total;

        Sort(folder.SubFolders);

        return total;
    }

    private static void Sort(List<AssetFolder> list) =>
        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

    /* The run of Paths under Folder, or all of them */
    private (int Start, int End) RangeOf(AssetFolder? folder)
    {
        if (folder is null) return (0, Paths.Length);

        var prefix = folder.Path + "/";

        return (LowerBound(prefix), UpperBound(prefix));
    }

    private int LowerBound(string prefix)
    {
        int low = 0, high = Paths.Length;

        while (low < high)
        {
            var middle = low + (high - low) / 2;

            if (string.Compare(Paths[middle], prefix, StringComparison.OrdinalIgnoreCase) < 0) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    private int UpperBound(string prefix)
    {
        var at = LowerBound(prefix);

        while (at < Paths.Length && Paths[at].StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) at++;

        return at;
    }

    /* Every asset whose path holds each of the terms somewhere, so "pickaxe assassin" finds the one
     * asset rather than everything either word is in. Hands back how many matched in all, and the
     * first Limit of them. */
    public (List<int> Hits, int Total) Search(string query, AssetFolder? under, int limit, CancellationToken cancellationToken)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = new List<int>();
        var total = 0;

        if (terms.Length == 0) return (hits, 0);

        var (start, end) = RangeOf(under);

        for (var at = start; at < end; at++)
        {
            if ((at & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            var path = Paths[at];

            if (path.EndsWith(".o", StringComparison.OrdinalIgnoreCase)) continue;

            var matched = true;

            foreach (var term in terms)
            {
                if (path.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;

                matched = false;

                break;
            }

            if (!matched) continue;

            total++;

            if (hits.Count < limit) hits.Add(at);
        }

        /* Assets whose own name holds the whole query come first, then the rest in path order */
        var whole = query.Trim();

        var ordered = hits
            .OrderByDescending(at => NameOf(Paths[at]).Contains(whole, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(at => NameOf(Paths[at]).StartsWith(terms[0], StringComparison.OrdinalIgnoreCase))
            .ToList();

        return (ordered, total);
    }

    public static string NameOf(string path)
    {
        var slash = path.LastIndexOf('/');

        return slash < 0 ? path : path[(slash + 1)..];
    }

    public static string FolderOf(string path)
    {
        var slash = path.LastIndexOf('/');

        return slash < 0 ? string.Empty : path[..slash];
    }

    /* Whether the package is a level, which is the one kind of asset its file says itself */
    public bool IsMap(string path) => Provider.Files.ContainsKey(path + ".umap");
}
