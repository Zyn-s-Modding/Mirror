using System.Collections.Generic;
using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

namespace Mirror.Models.Assets;

/* One folder of the mounted files, as the asset browser's tree shows it.
 *
 * A large game mounts tens of thousands of folders, so the tree only builds the children of a
 * folder once somebody opens it. Until then it holds a single stand-in, which is what gives the
 * row its expander. */
public partial class AssetFolder : ObservableObject
{
    private static readonly AssetFolder Placeholder = new(string.Empty, string.Empty, null);

    public AssetFolder(string name, string path, AssetFolder? parent)
    {
        Name = name;
        Path = path;
        Parent = parent;
    }

    public string Name { get; }

    /* The way the mounted files spell it, "FortniteGame/Content/Athena" */
    public string Path { get; }

    public AssetFolder? Parent { get; }

    internal List<AssetFolder> SubFolders { get; } = [];

    /* Positions in AssetIndex.Paths of the assets sitting directly in this folder */
    internal List<int> Assets { get; } = [];

    /* Assets here and in every folder below */
    public int TotalCount { get; internal set; }

    public string CountLabel => TotalCount.ToString("N0");

    public bool HasSubFolders => SubFolders.Count > 0;

    public ObservableCollection<AssetFolder> Children { get; } = [];

    private bool materialized;

    [ObservableProperty] private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value) Materialize();
    }

    /* Shows the expander without building what is under it */
    internal void Prime()
    {
        if (SubFolders.Count > 0 && Children.Count == 0) Children.Add(Placeholder);
    }

    internal void Materialize()
    {
        if (materialized) return;

        materialized = true;

        Children.Clear();

        foreach (var folder in SubFolders)
        {
            folder.Prime();
            Children.Add(folder);
        }
    }

    /* From the top down to this one */
    public IReadOnlyList<AssetFolder> Lineage()
    {
        var lineage = new List<AssetFolder>();

        for (var folder = this; folder is not null; folder = folder.Parent) lineage.Insert(0, folder);

        return lineage;
    }
}
