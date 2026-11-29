using FluentIcons.Common;

namespace Mirror.Models.Assets;

/* One row of the asset list: a folder to go into, or an asset */
public sealed class AssetEntry
{
    public bool IsFolder { get; private init; }
    public bool IsAsset => !IsFolder;

    public AssetFolder? Folder { get; private init; }

    public string Name { get; private init; } = string.Empty;

    /* The package path, the way the export endpoint takes it */
    public string Path { get; private init; } = string.Empty;

    /* Where it sits, said for search results, which come from all over */
    public string Location { get; private init; } = string.Empty;
    public bool HasLocation => Location.Length > 0;

    public bool IsMap { get; private init; }

    public bool IsPlainAsset => IsAsset && !IsMap;

    public string Trailing { get; private init; } = string.Empty;

    public Icon Icon => IsFolder ? Icon.Folder : IsMap ? Icon.Map : Icon.Document;

    public static AssetEntry ForFolder(AssetFolder folder) => new()
    {
        IsFolder = true,
        Folder = folder,
        Name = folder.Name,
        Path = folder.Path,
        Trailing = folder.CountLabel
    };

    public static AssetEntry ForAsset(AssetIndex index, string path, bool showLocation)
    {
        var isMap = index.IsMap(path);

        return new AssetEntry
        {
            Name = AssetIndex.NameOf(path),
            Path = path,
            Location = showLocation ? AssetIndex.FolderOf(path) : string.Empty,
            IsMap = isMap,
            Trailing = isMap ? "Level" : string.Empty
        };
    }
}
