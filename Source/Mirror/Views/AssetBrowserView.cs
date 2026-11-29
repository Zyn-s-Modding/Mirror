using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using CommunityToolkit.Mvvm.Input;

using Mirror.Framework.Models;
using Mirror.Models.Assets;
using Mirror.ViewModels;

namespace Mirror.Views;

public partial class AssetBrowserView : ViewBase<AssetBrowserViewModel>
{
    /* Set while the tree is being made to show the list's folder, so that is not taken for a click */
    private bool syncingTree;

    private ExportJobItem? followedJob;

    /* How tall the activity panel is, kept across closing it and the page being rebuilt */
    private static double activityHeight = 280;

    public AssetBrowserView()
    {
        InitializeComponent();

        var focusSearch = new RelayCommand(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        });

        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control), Command = focusSearch });
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        ViewModel.PropertyChanged -= OnViewModelChanged;
        ViewModel.PropertyChanged += OnViewModelChanged;

        ShowFolderInTree(ViewModel.CurrentFolder);
        Follow(ViewModel.SelectedJob);
        ApplyActivityRow();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(AssetBrowserViewModel.CurrentFolder):
                ShowFolderInTree(ViewModel.CurrentFolder);
                Dispatcher.UIThread.Post(() => CrumbScroller.ScrollToEnd(), DispatcherPriority.Background);
                break;

            case nameof(AssetBrowserViewModel.SelectedJob):
                Follow(ViewModel.SelectedJob);
                break;

            case nameof(AssetBrowserViewModel.IsActivityOpen):
                ApplyActivityRow();
                break;
        }
    }

    /* Tree ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private void OnFolderSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (syncingTree) return;

        /* A folder whose row is not built yet can come back as nothing, which is not somebody asking for the top */
        if (FolderTree.SelectedItem is AssetFolder folder && !ReferenceEquals(folder, ViewModel.CurrentFolder))
        {
            ViewModel.Navigate(folder);
        }
    }

    private void ShowFolderInTree(AssetFolder? folder)
    {
        if (ReferenceEquals(FolderTree.SelectedItem, folder)) return;

        syncingTree = true;

        try
        {
            FolderTree.SelectedItem = folder;
        }
        finally
        {
            syncingTree = false;
        }

        if (folder is not null) BringFolderIntoView(folder, 20);
    }

    /* The rows of the folders opened to get there are built over the next few layout passes, one
     * level at a time, so this waits for the row to exist rather than giving up the first time */
    private void BringFolderIntoView(AssetFolder folder, int triesLeft)
    {
        DispatcherTimer.RunOnce(() =>
        {
            if (!ReferenceEquals(ViewModel.CurrentFolder, folder)) return;

            if (FolderTree.TreeContainerFromItem(folder) is TreeViewItem item)
            {
                item.BringIntoView();

                /* Selected now its row exists, which is what lights it up */
                if (!ReferenceEquals(FolderTree.SelectedItem, folder)) ShowFolderInTree(folder);

                return;
            }

            if (triesLeft > 0) BringFolderIntoView(folder, triesLeft - 1);
        }, TimeSpan.FromMilliseconds(50));
    }

    private void ExportFolderFromTree(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AssetFolder folder) _ = ViewModel.ExportFolder(folder);
    }

    private void CopyFolderPath(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not AssetFolder folder) return;

        App.CopyText(folder.Path);
        Info.Message("Copied", folder.Path, closeTime: 1.0f);
    }

    /* List ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    private void OnAssetSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        ViewModel.SetSelection(AssetList.SelectedItems?.OfType<AssetEntry>() ?? []);
    }

    private void OnAssetDoubleTapped(object? sender, TappedEventArgs e)
    {
        var entry = (e.Source as Control)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext as AssetEntry;

        ViewModel.Open(entry);
    }

    private static AssetEntry? EntryOf(object? sender) => (sender as Control)?.DataContext as AssetEntry;

    private void ExportFromMenu(object? sender, RoutedEventArgs e) => ViewModel.Export(EntryOf(sender));

    private void OpenFromMenu(object? sender, RoutedEventArgs e) => ViewModel.Open(EntryOf(sender));

    private void CopyPathFromMenu(object? sender, RoutedEventArgs e) => ViewModel.CopyPath(EntryOf(sender));


    /* The activity panel has a row of its own the splitter resizes, and none at all while it is closed */
    private void ApplyActivityRow()
    {
        var row = Page.RowDefinitions[3];
        var browser = Page.RowDefinitions[1];

        if (ViewModel.IsActivityOpen)
        {
            browser.MinHeight = 220;
            row.MinHeight = 170;
            row.Height = new GridLength(activityHeight);

            ScrollLogToEnd();

            return;
        }

        if (row.Height.IsAbsolute && row.Height.Value > 0) activityHeight = row.ActualHeight > 0 ? row.ActualHeight : row.Height.Value;

        row.MinHeight = 0;
        row.Height = new GridLength(0);
    }

    /* Activity ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    /* Keeps the console on the tail of the export being looked at, unless the reader turned that off */
    private void Follow(ExportJobItem? job)
    {
        if (followedJob is not null) followedJob.Lines.CollectionChanged -= OnLinesChanged;

        followedJob = job;

        if (job is null) return;

        job.Lines.CollectionChanged += OnLinesChanged;

        ScrollLogToEnd();
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add) ScrollLogToEnd();
    }

    private void ScrollLogToEnd()
    {
        if (FollowOutput.IsChecked != true) return;

        /* Queued behind the row the change is about to build */
        Dispatcher.UIThread.Post(() =>
        {
            if (followedJob?.Lines.LastOrDefault() is not { } last) return;

            LogList.ScrollIntoView(last);

            /* A wrapped line is only as tall as it really is once it has been laid out, so the
             * bottom is gone to again after that */
            Dispatcher.UIThread.Post(() => (LogList.Scroll as ScrollViewer)?.ScrollToEnd(), DispatcherPriority.Background);
        }, DispatcherPriority.Background);
    }

    private void CopyJobLog(object? sender, RoutedEventArgs e) => ViewModel.CopyJobLog(ViewModel.SelectedJob);

    private void OpenProfiles(object? sender, RoutedEventArgs e) => Navigation.App.Open(typeof(Profiles.ProfileSelectionView));

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);

        /* The page is built again each time it is opened, and the model outlives it */
        ViewModel.PropertyChanged -= OnViewModelChanged;
        Follow(null);
    }
}
