using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Serilog;

using Mirror.Cloud.Controllers;
using Mirror.Framework.Models;
using Mirror.Models.Assets;
using Mirror.Models.Graphs;
using Mirror.Resources.Framework.Base;

namespace Mirror.WindowModels;

public enum EViewerTab
{
    Json,
    Graph
}

/* One asset opened from the browser: every property it has as json, and its graphs */
public partial class AssetViewerWindowModel : WindowModelBase
{
    public AssetViewerWindowModel()
    {
        Path = string.Empty;
        Name = string.Empty;
        Folder = string.Empty;
    }

    public AssetViewerWindowModel(BaseProvider provider, string path)
    {
        this.provider = provider;

        Path = path;
        Name = AssetIndex.NameOf(path);
        Folder = AssetIndex.FolderOf(path);
    }

    private readonly BaseProvider? provider;
    private readonly CancellationTokenSource cancellation = new();

    public string Path { get; }
    public string Name { get; }
    public string Folder { get; }

    public string Title => $"{Name} - {APP_NAME}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyPropertyChangedFor(nameof(ShowJsonView))]
    [NotifyPropertyChangedFor(nameof(ShowGraphView))]
    private bool _isLoading = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyPropertyChangedFor(nameof(ShowJsonView))]
    [NotifyPropertyChangedFor(nameof(ShowGraphView))]
    private string? _error;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasClass))]
    [NotifyPropertyChangedFor(nameof(KindLabel))]
    private string? _className;

    [ObservableProperty] private string _exportsLabel = string.Empty;
    [ObservableProperty] private string _sizeLabel = string.Empty;

    /* The json as it is shown, handed to the editor by the window */
    public string? JsonText { get; private set; }

    public JArray? Exports { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsJsonTab))]
    [NotifyPropertyChangedFor(nameof(IsGraphTab))]
    [NotifyPropertyChangedFor(nameof(ShowJsonView))]
    [NotifyPropertyChangedFor(nameof(ShowGraphView))]
    private EViewerTab _tab = EViewerTab.Graph;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGraph))]
    [NotifyPropertyChangedFor(nameof(HasNoGraph))]
    [NotifyPropertyChangedFor(nameof(ShowSidebar))]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    [NotifyPropertyChangedFor(nameof(NoticeText))]
    private GraphDocument? _graphs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedGraphData))]
    [NotifyPropertyChangedFor(nameof(SelectedGraphName))]
    [NotifyPropertyChangedFor(nameof(SelectedGraphDetail))]
    [NotifyPropertyChangedFor(nameof(SelectedGraphGlyph))]
    private GraphEntry? _selectedGraph;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedNode))]
    [NotifyPropertyChangedFor(nameof(SelectedNodeTitle))]
    [NotifyPropertyChangedFor(nameof(SelectedNodeDetail))]
    private GraphNode? _selectedNode;

    [ObservableProperty] private string _zoomLabel = "100%";

    public ObservableCollection<GraphSection> Sections { get; } = [];

    public bool IsReady => !IsLoading && !HasError;
    public bool HasError => !string.IsNullOrEmpty(Error);
    public bool HasClass => !string.IsNullOrEmpty(ClassName);
    public bool IsJsonTab => Tab == EViewerTab.Json;
    public bool IsGraphTab => Tab == EViewerTab.Graph;
    public bool ShowJsonView => IsReady && IsJsonTab;
    public bool ShowGraphView => IsReady && IsGraphTab;
    public bool HasGraph => Graphs is not null;
    public bool HasNoGraph => Graphs is null;
    public bool HasNotice => !string.IsNullOrEmpty(Graphs?.Notice);
    public string NoticeText => Graphs?.Notice ?? string.Empty;

    /* What the asset is, the way the editor's content browser names the kind */
    public string KindLabel => ClassName switch
    {
        null => string.Empty,
        "BlueprintGeneratedClass" => "Blueprint",
        "AnimBlueprintGeneratedClass" => "Animation Blueprint",
        "WidgetBlueprintGeneratedClass" => "Widget Blueprint",
        "ControlRigBlueprintGeneratedClass" or "RigVMBlueprintGeneratedClass" => "Control Rig",
        "GameplayAbilityBlueprintGeneratedClass" => "Gameplay Ability Blueprint",
        { } other when other.EndsWith("GeneratedClass", StringComparison.Ordinal) => JsonValues.Friendly(other[..^"GeneratedClass".Length]),
        { } other => JsonValues.Friendly(other)
    };

    /* A material has one graph and nothing to jump to in it, so it gets the whole window */
    public bool ShowSidebar => Graphs is { } graphs && (graphs.GraphCount > 1 || graphs.AllEntries.Any(entry => entry.HasBookmarks));

    public GraphData? SelectedGraphData => SelectedGraph?.Data;
    public string SelectedGraphName => SelectedGraph?.Name ?? string.Empty;
    public string SelectedGraphDetail => SelectedGraph?.Detail ?? string.Empty;
    public FluentIcons.Common.Icon SelectedGraphGlyph => SelectedGraph?.Glyph ?? FluentIcons.Common.Icon.Flowchart;

    public bool HasSelectedNode => SelectedNode is not null;
    public string SelectedNodeTitle => SelectedNode?.Title ?? string.Empty;
    public string SelectedNodeDetail => SelectedNode is null ? string.Empty : SelectedNode.Kind ?? string.Empty;

    /* Asks the window to bring a node into view, once the graph holding it is showing */
    public event Action<GraphNode>? FocusRequested;

    public event Action? JsonReady;

    public async Task LoadAsync()
    {
        if (provider is null) return;

        IsLoading = true;
        Error = null;

        try
        {
            var token = cancellation.Token;
            var editorTypes = CloudApiController.EditorTypesFor(provider);

            var (exports, json, graphs) = await Task.Run(() =>
            {
                var read = CloudApiController.ReadPackageExports(Path, provider);
                token.ThrowIfCancellationRequested();

                var text = read.ToString(Formatting.Indented);
                token.ThrowIfCancellationRequested();

                GraphDocument? document = null;

                try
                {
                    document = GraphReader.Read(read, Name, editorTypes);
                }
                catch (Exception exception)
                {
                    Log.Warning(exception, "Could not read the graphs of {Path}", Path);
                }

                return (read, text, document);
            }, token);

            if (token.IsCancellationRequested) return;

            Exports = exports;
            JsonText = json;

            /* The asset itself: the export named after it, or for a blueprint the class it generates */
            var main = exports.OfType<JObject>().FirstOrDefault(export => string.Equals((string?) export["Name"], Name, StringComparison.OrdinalIgnoreCase))
                       ?? exports.OfType<JObject>().FirstOrDefault(export => ((string?) export["Type"])?.EndsWith("GeneratedClass", StringComparison.Ordinal) == true)
                       ?? exports.OfType<JObject>().FirstOrDefault();

            ClassName = (string?) main?["Type"];
            ExportsLabel = exports.Count == 1 ? "1 export" : $"{exports.Count:N0} exports";
            SizeLabel = FormatSize(json.Length);

            Graphs = graphs;

            Sections.Clear();

            if (graphs is not null)
            {
                foreach (var section in graphs.Sections.Where(section => !section.IsEmpty)) Sections.Add(section);

                SelectGraph(graphs.Initial ?? graphs.AllEntries.FirstOrDefault());
            }

            Tab = graphs is null ? EViewerTab.Json : EViewerTab.Graph;

            JsonReady?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Asset viewer could not read {Path}", Path);

            Error = exception.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public void ShowJson() => Tab = EViewerTab.Json;

    [RelayCommand]
    public void ShowGraph()
    {
        if (HasGraph) Tab = EViewerTab.Graph;
    }

    [RelayCommand]
    public void SelectGraph(GraphEntry? entry)
    {
        if (entry is null) return;

        if (SelectedGraph is { } previous) previous.IsSelected = false;

        entry.IsSelected = true;
        SelectedGraph = entry;
        SelectedNode = null;
    }

    [RelayCommand]
    public void JumpTo(GraphBookmark? bookmark)
    {
        if (bookmark is null || Graphs is null) return;

        var owner = Graphs.AllEntries.FirstOrDefault(entry => entry.Bookmarks.Contains(bookmark));

        if (owner is not null && !ReferenceEquals(owner, SelectedGraph)) SelectGraph(owner);

        /* After the canvas has taken the graph */
        Dispatcher.UIThread.Post(() => FocusRequested?.Invoke(bookmark.Node), DispatcherPriority.Background);
    }

    [RelayCommand]
    public void CopyPath()
    {
        App.CopyText(Path);
        Flash("Copied the path");
    }

    [RelayCommand]
    public void CopyJson()
    {
        if (JsonText is null) return;

        App.CopyText(JsonText);
        Flash("Copied the json");
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    private string? _toast;

    public bool HasToast => !string.IsNullOrEmpty(Toast);

    private int toastGeneration;

    /* Said for a moment in the corner of this window, rather than in the main one */
    public void Flash(string message)
    {
        Toast = message;

        var generation = ++toastGeneration;
        DispatcherTimer.RunOnce(() =>
        {
            if (generation == toastGeneration) Toast = null;
        }, TimeSpan.FromSeconds(1.6));
    }

    public override Task OnViewExited()
    {
        cancellation.Cancel();

        return Task.CompletedTask;
    }

    private static string FormatSize(long characters) => characters switch
    {
        >= 1L << 20 => $"{characters / (double) (1L << 20):0.#} MB of json",
        >= 1L << 10 => $"{characters / (double) (1L << 10):0.#} KB of json",
        _ => $"{characters} B of json"
    };
}
