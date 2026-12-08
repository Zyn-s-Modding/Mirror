using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using FluentAvalonia.UI.Controls;

using Serilog;

using Mirror.Framework.Models;
using Mirror.Models.Assets;
using Mirror.Models.Profiles;
using Mirror.Services;
using Mirror.WindowModels;

namespace Mirror.ViewModels;

/* Every asset the open profile mounts, and the way to send one to Unreal through Reflection */
public partial class AssetBrowserViewModel : ViewModelBase
{
    /* Search results shown at once. The count of everything that matched is still said. */
    private const int SearchLimit = 2000;

    /* A folder this size is asked about before all of it is sent */
    private const int LargeExport = 25;

    public ReflectionBridgeService Bridge => Mirror.Services.Framework.AppServices.Bridge;

    public ObservableCollection<AssetFolder> Roots { get; } = [];
    public ObservableCollection<AssetFolder> Breadcrumbs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyPropertyChangedFor(nameof(IsFolderEmpty))]
    [NotifyPropertyChangedFor(nameof(TotalLabel))]
    private AssetIndex? _index;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _isIndexing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(HasNoProfile))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private Profile? _profile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(EmptyTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private bool _isProfileLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentFolder))]
    [NotifyPropertyChangedFor(nameof(SearchWatermark))]
    [NotifyPropertyChangedFor(nameof(CanSearchInFolder))]
    private AssetFolder? _currentFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoItems))]
    [NotifyPropertyChangedFor(nameof(IsFolderEmpty))]
    private IReadOnlyList<AssetEntry> _items = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching))]
    [NotifyPropertyChangedFor(nameof(IsFolderEmpty))]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchWatermark))]
    private bool _searchInFolder;

    [ObservableProperty] private bool _isSearchRunning;
    [ObservableProperty] private string _listLabel = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    private AssetDetails? _details;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(HasMultipleSelection))]
    [NotifyPropertyChangedFor(nameof(ExportLabel))]
    private int _selectionCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedJob))]
    private ExportJobItem? _selectedJob;

    [ObservableProperty] private bool _isActivityOpen;

    public bool IsReady => Index is not null && !IsIndexing;
    public bool ShowEmptyState => !IsProfileLoaded || Profile is null;
    public bool HasNoProfile => Profile is null;
    public bool HasCurrentFolder => CurrentFolder is not null;
    public bool IsSearching => SearchText.Trim().Length > 0;
    public bool CanSearchInFolder => CurrentFolder is not null;
    public bool HasNoItems => Items.Count == 0;

    /* A folder with nothing in it, as opposed to a search that found nothing, which says so itself */
    public bool IsFolderEmpty => HasNoItems && IsReady && !IsSearching;
    public bool HasDetails => Details is not null;
    public bool HasSelection => SelectionCount > 0;
    public bool HasMultipleSelection => SelectionCount > 1;
    public bool HasSelectedJob => SelectedJob is not null;

    public string ExportLabel => SelectionCount > 1 ? $"Export {SelectionCount:N0} To UE" : "Export To UE";

    public string SearchWatermark => SearchInFolder && CurrentFolder is not null
        ? $"Search in {CurrentFolder.Name}"
        : "Search every asset";

    public string TotalLabel => Index is null ? string.Empty : $"{Index.AssetCount:N0} assets";

    public string EmptyTitle => Profile is null ? "no profile open" : "just a moment…";

    public string EmptyMessage => Profile is null
        ? "Start a profile and its assets show up here."
        : $"{Profile.Name} is still loading its files.";

    [ObservableProperty] private string _indexingLabel = string.Empty;

    private List<AssetEntry> selected = [];
    private CancellationTokenSource? indexCancellation;
    private CancellationTokenSource? listCancellation;
    private CancellationTokenSource? detailsCancellation;
    private bool watching;

    public override Task Initialize()
    {
        if (watching) return Task.CompletedTask;

        watching = true;

        Dispatcher.UIThread.Post(() =>
        {
            MainWM.PropertyChanged += OnMainWindowChanged;
            Bridge.PropertyChanged += OnBridgeChanged;

            Bridge.Jobs.CollectionChanged += (_, _) =>
            {
                if (SelectedJob is not null && !Bridge.Jobs.Contains(SelectedJob)) SelectedJob = Bridge.Jobs.FirstOrDefault();
            };

            TrackProfile();
        });

        return Task.CompletedTask;
    }

    private void OnMainWindowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainWindowModel.CurrentProfile) or nameof(MainWindowModel.IsProfileInitialized))
        {
            Dispatcher.UIThread.Post(TrackProfile);
        }
    }

    /* Rebuilt for each profile that finishes loading, and dropped the moment it goes, since its files
     * go with it */
    private void TrackProfile()
    {
        var profile = MainWM.CurrentProfile;
        var loaded = profile is { IsInitialized: true } && profile.Provider is not null;

        if (ReferenceEquals(profile, Profile) && loaded == IsProfileLoaded) return;

        Profile = profile;
        IsProfileLoaded = loaded;

        ClearIndex();

        if (loaded) _ = BuildIndexAsync(profile!);
    }

    private void ClearIndex()
    {
        indexCancellation?.Cancel();
        listCancellation?.Cancel();
        detailsCancellation?.Cancel();

        Index = null;
        SearchText = string.Empty;
        SearchInFolder = false;
        Roots.Clear();
        Breadcrumbs.Clear();
        CurrentFolder = null;
        Items = [];
        Details = null;
        selected = [];
        SelectionCount = 0;
        ListLabel = string.Empty;
    }

    private async Task BuildIndexAsync(Profile profile)
    {
        var cancellation = new CancellationTokenSource();
        indexCancellation = cancellation;

        IsIndexing = true;
        IndexingLabel = $"Indexing {profile.Provider.Files.Count:N0} files…";

        try
        {
            var index = await Task.Run(() => AssetIndex.Build(profile.Provider, cancellation.Token), cancellation.Token);

            if (cancellation.IsCancellationRequested || !ReferenceEquals(profile, Profile)) return;

            Index = index;

            foreach (var root in index.Roots) Roots.Add(root);

            /* A game keeps nearly everything under one root, which is the folder worth opening first */
            var start = index.Roots.Count == 1 ? index.Roots[0] : null;

            if (start is not null)
            {
                start.IsExpanded = true;
            }

            Navigate(start);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Asset browser could not index {Profile}", profile.Name);

            Info.Message("Couldn't list assets", exception.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (ReferenceEquals(indexCancellation, cancellation)) IsIndexing = false;
        }
    }

    /* Navigation ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    partial void OnCurrentFolderChanged(AssetFolder? value)
    {
        Breadcrumbs.Clear();

        if (value is not null)
        {
            foreach (var folder in value.Lineage()) Breadcrumbs.Add(folder);
        }

        /* Searching inside a folder follows it around; searching everywhere doesn't care */
        if (IsSearching && !SearchInFolder) return;

        RefreshList();
    }

    [RelayCommand]
    public void Navigate(AssetFolder? folder)
    {
        /* Everything above it is opened in the tree, so the tree shows where the list is */
        if (folder is not null)
        {
            foreach (var parent in folder.Lineage().SkipLast(1)) parent.IsExpanded = true;
        }

        if (IsSearching && !SearchInFolder) SearchText = string.Empty;

        if (ReferenceEquals(CurrentFolder, folder))
        {
            RefreshList();

            return;
        }

        CurrentFolder = folder;
    }

    [RelayCommand]
    public void GoUp()
    {
        if (CurrentFolder?.Parent is { } parent) Navigate(parent);
    }

    /* A folder is gone into, and an asset opened in a window of its own to look through. An asset
     * is only ever sent on purpose, since sending one writes over whatever the project has at its
     * path, so opening it never does. */
    [RelayCommand]
    public void Open(AssetEntry? entry)
    {
        switch (entry)
        {
            case { IsFolder: true }:
                Navigate(entry.Folder);
                break;

            case { IsAsset: true } when Index is { } index:
                Windows.AssetViewerWindow.Open(index.Provider, entry.Path);
                break;
        }
    }

    partial void OnSearchTextChanged(string oldValue, string newValue)
    {
        RefreshList();

        if (string.IsNullOrWhiteSpace(oldValue) != string.IsNullOrWhiteSpace(newValue)) MainWM.UpdateDiscordActivity();
    }

    /* What was picked was picked out of the list that just went, so the details and the export
     * button stop pointing at it */
    partial void OnItemsChanged(IReadOnlyList<AssetEntry> value) => SetSelection([]);

    partial void OnSearchInFolderChanged(bool value)
    {
        if (IsSearching) RefreshList();
    }

    [RelayCommand]
    public void ClearSearch() => SearchText = string.Empty;

    private void RefreshList()
    {
        if (Index is not { } index) return;

        listCancellation?.Cancel();

        var cancellation = new CancellationTokenSource();
        listCancellation = cancellation;

        var query = SearchText.Trim();
        var folder = CurrentFolder;

        if (query.Length > 0)
        {
            _ = SearchAsync(index, query, SearchInFolder ? folder : null, cancellation.Token);
        }
        else
        {
            _ = ListFolderAsync(index, folder, cancellation.Token);
        }
    }

    private async Task ListFolderAsync(AssetIndex index, AssetFolder? folder, CancellationToken cancellationToken)
    {
        IsSearchRunning = false;

        try
        {
            var entries = await Task.Run(() =>
            {
                var list = new List<AssetEntry>();

                var subFolders = folder?.SubFolders ?? index.Roots;
                list.AddRange(subFolders.Select(AssetEntry.ForFolder));

                if (folder is not null)
                {
                    foreach (var at in folder.Assets)
                    {
                        if ((list.Count & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

                        list.Add(AssetEntry.ForAsset(index, index.Paths[at], false));
                    }
                }

                return list;
            }, cancellationToken);

            if (cancellationToken.IsCancellationRequested) return;

            Items = entries;

            var folders = folder?.SubFolders.Count ?? index.Roots.Count;
            var assets = folder?.Assets.Count ?? 0;

            ListLabel = folder is null
                ? $"{folders:N0} folder{(folders == 1 ? "" : "s")}"
                : $"{Count(assets, "asset")}{(folders > 0 ? $"  ·  {Count(folders, "folder")}" : "")}  ·  {folder.CountLabel} in all";
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SearchAsync(AssetIndex index, string query, AssetFolder? under, CancellationToken cancellationToken)
    {
        try
        {
            /* Let typing settle before reading a million paths */
            await Task.Delay(180, cancellationToken);

            IsSearchRunning = true;

            var (entries, total) = await Task.Run(() =>
            {
                var (hits, matched) = index.Search(query, under, SearchLimit, cancellationToken);

                return (hits.Select(at => AssetEntry.ForAsset(index, index.Paths[at], true)).ToList(), matched);
            }, cancellationToken);

            if (cancellationToken.IsCancellationRequested) return;

            Items = entries;

            var scope = under is null ? string.Empty : $" in {under.Name}";

            ListLabel = total == 0
                ? $"Nothing matches \"{query}\"{scope}"
                : total > entries.Count
                    ? $"Showing {entries.Count:N0} of {total:N0} matches{scope}"
                    : $"{Count(total, "match", "matches")}{scope}";
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested) IsSearchRunning = false;
        }
    }

    private static string Count(int count, string one, string? many = null) =>
        $"{count:N0} {(count == 1 ? one : many ?? one + "s")}";

    /* Selection ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    public void SetSelection(IEnumerable<AssetEntry> entries)
    {
        selected = entries.Where(entry => entry.IsAsset).ToList();
        SelectionCount = selected.Count;

        detailsCancellation?.Cancel();

        if (selected.Count != 1 || Index is not { } index)
        {
            Details = null;

            return;
        }

        var cancellation = new CancellationTokenSource();
        detailsCancellation = cancellation;

        var details = new AssetDetails(index, selected[0].Path);
        Details = details;

        _ = details.ReadAsync(index, cancellation.Token);

        AskWhere(details);
    }

    /* Exporting ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    [RelayCommand]
    public void ExportSelected()
    {
        if (selected.Count == 0) return;

        Send(selected.Select(entry => entry.Path).ToList());
    }

    [RelayCommand]
    public void Export(AssetEntry? entry)
    {
        if (entry is null) return;

        if (entry.IsFolder)
        {
            _ = ExportFolder(entry.Folder);

            return;
        }

        /* Exporting one of several selected sends the lot, the way a context menu on a selection does */
        if (selected.Count > 1 && selected.Contains(entry))
        {
            ExportSelected();

            return;
        }

        Send([entry.Path]);
    }

    [RelayCommand]
    public async Task ExportFolder(AssetFolder? folder)
    {
        if (folder is null || Index is not { } index) return;

        var paths = AssetsUnder(index, folder);

        if (paths.Count == 0) return;

        if (paths.Count > LargeExport)
        {
            var dialog = new ContentDialog
            {
                Title = $"Export all of {folder.Name}?",
                Content = $"That sends {paths.Count:N0} assets to Unreal in one go, and Reflection imports every one of them along with whatever they reference.",
                PrimaryButtonText = $"Export {paths.Count:N0}",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };

            if (await dialog.ShowAsync(MainWM.Window) != ContentDialogResult.Primary) return;
        }

        Send(paths);
    }

    private static List<string> AssetsUnder(AssetIndex index, AssetFolder folder)
    {
        var paths = new List<string>();
        var stack = new Stack<AssetFolder>();
        stack.Push(folder);

        while (stack.Count > 0)
        {
            var next = stack.Pop();

            paths.AddRange(next.Assets.Select(at => index.Paths[at]));

            foreach (var child in next.SubFolders) stack.Push(child);
        }

        paths.Sort(StringComparer.OrdinalIgnoreCase);

        return paths;
    }

    private void Send(IReadOnlyList<string> paths)
    {
        if (Profile is not { } profile || !IsProfileLoaded) return;

        if (!Bridge.IsCloudRunning)
        {
            Info.Message("Cloud is off", "Reflection reaches Mirror through Cloud. Turn it on in Settings, then export again.", InfoBarSeverity.Warning);

            return;
        }

        var job = Bridge.Export(paths, profile);
        if (job is null) return;

        SelectedJob = job;
        IsActivityOpen = true;

        var what = paths.Count == 1 ? AssetIndex.NameOf(paths[0]) : $"{paths.Count:N0} assets";

        if (Bridge.IsConnected)
        {
            Info.Message($"Sent {what} to Unreal", Bridge.Target?.DisplayName ?? Bridge.ConnectionLabel, InfoBarSeverity.Success, closeTime: 1.5f);
        }
        else
        {
            Info.Message($"{what} is waiting for Unreal", "It goes out as soon as an editor running Reflection connects.", InfoBarSeverity.Informational, closeTime: 3.0f);
        }
    }

    [RelayCommand]
    public void CancelJob(ExportJobItem? job)
    {
        if (job is not null) Bridge.Cancel(job);
    }

    [RelayCommand]
    public void ClearFinished()
    {
        Bridge.ClearFinished();

        if (SelectedJob is not null && !Bridge.Jobs.Contains(SelectedJob)) SelectedJob = Bridge.Jobs.FirstOrDefault();
    }

    [RelayCommand]
    public void ToggleActivity() => IsActivityOpen = !IsActivityOpen;

    /* Copying ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    [RelayCommand]
    public void CopyPath(AssetEntry? entry)
    {
        var path = entry?.Path ?? Details?.Path;
        if (path is null) return;

        App.CopyText(path);
        Info.Message("Copied", path, closeTime: 1.0f);
    }

    [RelayCommand]
    public void CopyLanding()
    {
        if (Details?.LandsAt is not { } path) return;

        App.CopyText(path);
        Info.Message("Copied", path, closeTime: 1.0f);
    }

    [RelayCommand]
    public void AskWhereAgain()
    {
        if (Details is { } details) AskWhere(details);
    }

    private void AskWhere(AssetDetails details)
    {
        if (Index is not { } index || Profile is not { } profile || detailsCancellation is null) return;

        _ = details.AskWhereAsync(Bridge, index.Provider.ProjectName, profile.Name, detailsCancellation.Token);
    }

    /* A different editor, or one where there was none, can say something different about where the
     * asset lands, so it is asked again. The same one is not, since it is listed again every few seconds. */
    private void OnBridgeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ReflectionBridgeService.WhereEditor) || Details is not { } details) return;

        if (Bridge.WhereEditor?.Id != details.AskedEditor) AskWhere(details);
    }

    public void CopyJobLog(ExportJobItem? job)
    {
        if (job is null) return;

        App.CopyText(string.Join(Environment.NewLine, job.Lines.Select(line =>
            $"[{line.Time}] {(line.HasCategory ? line.Category + ": " : "")}{line.Text}")));

        Info.Message("Copied", $"{job.Lines.Count:N0} lines of {job.Title}", closeTime: 1.0f);
    }
}
