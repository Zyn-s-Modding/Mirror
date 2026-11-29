using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

using CUE4Parse.UE4.Assets;

using Serilog;

using Mirror.Cloud.Objects;
using Mirror.Services;

namespace Mirror.Models.Assets;

public sealed class AssetExportInfo
{
    public string Name { get; init; } = string.Empty;
    public string Class { get; init; } = string.Empty;

    /* The export named after the package, which is the asset itself rather than something inside it */
    public bool IsMain { get; init; }
}

public enum ELandingState
{
    Asking,
    Known,

    /* No editor connected that can be asked */
    NoEditor,

    /* Asked, and nothing came back in time */
    NoAnswer
}

/* What the details pane says about the selected asset.
 *
 * Its path and size are known straight off the file list. What class it is takes reading the
 * package's export table, which is done off the UI thread once it is selected. Where it lands is the
 * editor's to say, since that is where the redirects that move it are set. */
public partial class AssetDetails : ObservableObject
{
    public AssetDetails(AssetIndex index, string path)
    {
        Path = path;
        Name = AssetIndex.NameOf(path);
        Folder = AssetIndex.FolderOf(path);

        var extension = index.IsMap(path) ? "umap" : "uasset";
        Extension = "." + extension;

        long size = 0;

        /* The package and what is split off beside it */
        foreach (var suffix in new[] { extension, "uexp", "ubulk", "uptnl" })
        {
            if (index.Provider.Files.TryGetValue(path + "." + suffix, out var file)) size += file.Size;
        }

        SizeLabel = size > 0 ? FormatSize(size) : "—";
    }

    public string Name { get; }

    /* The name with places to break it, after an underscore or where a word starts, so a long one
     * wraps between words rather than partway through one */
    public string WrappableName => BreakableName(Name);

    public string Path { get; }
    public string Folder { get; }
    public string Extension { get; }
    public string SizeLabel { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasClass))]
    [NotifyPropertyChangedFor(nameof(ClassLabel))]
    private string? _mainClass;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClassLabel))]
    private bool _isReading = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExports))]
    [NotifyPropertyChangedFor(nameof(HasExportSection))]
    [NotifyPropertyChangedFor(nameof(ExportCountLabel))]
    private IReadOnlyList<AssetExportInfo> _exports = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReadError))]
    [NotifyPropertyChangedFor(nameof(HasExportSection))]
    private string? _readError;

    public bool HasClass => !string.IsNullOrEmpty(MainClass);
    public bool HasExports => Exports.Count > 0;
    public bool HasReadError => !string.IsNullOrEmpty(ReadError);

    /* Said only once there is something to say: what it holds, or why that couldn't be read */
    public bool HasExportSection => HasExports || HasReadError;

    public string ClassLabel => MainClass ?? (IsReading ? "Reading…" : "Unknown");

    public string ExportCountLabel => Exports.Count == 1 ? "1 export" : $"{Exports.Count:N0} exports";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLandingKnown))]
    [NotifyPropertyChangedFor(nameof(IsAskingWhere))]
    [NotifyPropertyChangedFor(nameof(CanAskAgain))]
    private ELandingState _landingState = ELandingState.Asking;

    [ObservableProperty] private string? _landsAt;
    [ObservableProperty] private string _landingNote = string.Empty;

    public bool IsLandingKnown => LandingState == ELandingState.Known;
    public bool IsAskingWhere => LandingState == ELandingState.Asking;
    public bool CanAskAgain => LandingState == ELandingState.NoAnswer;

    /* The editor the answer came from, so a change of editor is told apart from the same one again */
    public string? AskedEditor { get; private set; }

    /* Asks the editor exports go to where this would land, which it works out from its own redirects */
    public async Task AskWhereAsync(ReflectionBridgeService bridge, string project, string profile, CancellationToken cancellationToken)
    {
        var editor = bridge.WhereEditor;
        AskedEditor = editor?.Id;

        if (editor is null)
        {
            LandsAt = null;
            LandingState = ELandingState.NoEditor;
            LandingNote = "Open the project in Unreal with Reflection installed to see where it lands.";

            return;
        }

        LandingState = ELandingState.Asking;
        LandingNote = $"Asking {editor.DisplayName}…";

        var landings = await ReflectionBridge.WhereAsync(editor, project, profile, [Path], TimeSpan.FromSeconds(4), cancellationToken);

        if (cancellationToken.IsCancellationRequested) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (landings?.FirstOrDefault() is not { } landing)
            {
                LandsAt = null;
                LandingState = ELandingState.NoAnswer;
                LandingNote = $"{editor.DisplayName} didn't answer. It may be busy importing.";

                return;
            }

            LandsAt = landing.Lands;
            LandingState = ELandingState.Known;
            LandingNote = landing.Moved
                ? $"Redirected by {string.Join(", ", landing.By)} in {editor.DisplayName}"
                : $"Not redirected in {editor.DisplayName}";
        });
    }

    public async Task ReadAsync(AssetIndex index, CancellationToken cancellationToken)
    {
        try
        {
            var exports = await Task.Run(() => ReadExports(index, Path), cancellationToken);

            if (cancellationToken.IsCancellationRequested) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Exports = exports;
                MainClass = (exports.FirstOrDefault(export => export.IsMain) ?? exports.FirstOrDefault())?.Class;
                IsReading = false;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Warning("Asset browser could not read {Path}: {Message}", Path, exception.Message);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ReadError = exception.Message;
                IsReading = false;
            });
        }
    }

    /* The export table only: names and classes, without reading any export's properties */
    private static List<AssetExportInfo> ReadExports(AssetIndex index, string path)
    {
        var provider = index.Provider;
        var file = provider.Files.GetValueOrDefault(path + (index.IsMap(path) ? ".umap" : ".uasset"));

        if (file is null || !provider.TryLoadPackage(file, out var package) || package is null) return [];

        var name = AssetIndex.NameOf(path);
        var exports = new List<AssetExportInfo>();

        switch (package)
        {
            case IoPackage io:
                foreach (var export in io.ExportMap)
                {
                    var exportName = io.CreateFNameFromMappedName(export.ObjectName).Text;

                    exports.Add(new AssetExportInfo
                    {
                        Name = exportName,
                        Class = io.ResolveObjectIndex(export.ClassIndex)?.Name.Text ?? "Unknown",
                        IsMain = exportName.Equals(name, StringComparison.OrdinalIgnoreCase)
                    });
                }

                break;

            case Package pak:
                foreach (var export in pak.ExportMap)
                {
                    var exportName = export.ObjectName.Text;

                    exports.Add(new AssetExportInfo
                    {
                        Name = exportName,
                        Class = string.IsNullOrEmpty(export.ClassName) ? "Unknown" : export.ClassName,
                        IsMain = exportName.Equals(name, StringComparison.OrdinalIgnoreCase)
                    });
                }

                break;
        }

        /* The asset first, then whatever it holds */
        return exports.OrderByDescending(export => export.IsMain).ToList();
    }

    private static string BreakableName(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length + 8);

        for (var at = 0; at < name.Length; at++)
        {
            if (at > 0 && char.IsUpper(name[at]) && char.IsLower(name[at - 1])) builder.Append('\u200B');

            builder.Append(name[at]);

            if (name[at] == '_') builder.Append('\u200B');
        }

        return builder.ToString();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double) (1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double) (1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double) (1L << 10):0.#} KB",
        _ => $"{bytes} B"
    };
}
