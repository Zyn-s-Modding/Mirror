using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

using Mirror.Cloud.Objects;
using Mirror.Framework;
using Mirror.Models.Assets;
using Mirror.Resources.Framework.Base;
using Mirror.WindowModels;

namespace Mirror.Services;

/* The app's side of the Reflection bridge: which editors are connected, and every export sent to
 * one, kept as the UI shows them. The queue itself lives in Mirror.Cloud (ReflectionBridge), since
 * that is where the editor's requests arrive. */
public partial class ReflectionBridgeService : ObservableObject, IService
{
    public ObservableCollection<ExportJobItem> Jobs { get; } = [];

    public ObservableCollection<BridgeEditor> Editors { get; } = [];

    /* Who an export goes to. Null is whichever connected editor asks first. */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetLabel))]
    [NotifyPropertyChangedFor(nameof(WhereEditor))]
    private BridgeEditor? _target;

    /* The editor asked where an asset would land: the one exports go to, or the one that would take
     * them. Only one that can answer is asked. */
    public BridgeEditor? WhereEditor => Target is { CanSayWhere: true } ? Target : Target is null ? Editors.FirstOrDefault(editor => editor.CanSayWhere) : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionLabel))]
    [NotifyPropertyChangedFor(nameof(ConnectionDetail))]
    [NotifyPropertyChangedFor(nameof(TargetLabel))]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    private bool _isConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionLabel))]
    [NotifyPropertyChangedFor(nameof(ConnectionDetail))]
    private bool _isCloudRunning;

    [ObservableProperty] private bool _hasSeveralEditors;
    [ObservableProperty] private bool _hasActiveJobs;
    [ObservableProperty] private bool _hasJobs;
    [ObservableProperty] private bool _hasFinishedJobs;

    /* The export an editor is on right now, if any */
    [ObservableProperty] private ExportJobItem? _workingJob;

    public bool IsDisconnected => !IsConnected;

    public string ConnectionLabel => !IsCloudRunning
        ? "Cloud is off"
        : !IsConnected
            ? "No editor connected"
            : Editors.Count == 1
                ? Editors[0].DisplayName
                : $"{Editors.Count} editors";

    public string ConnectionDetail => !IsCloudRunning
        ? "Reflection reaches Mirror through Cloud. Turn it on in Settings to export to Unreal."
        : !IsConnected
            ? "Open a project with Reflection installed and it connects by itself. Exports wait a few minutes for it."
            : string.Join("\n", Editors.Select(editor => $"{editor.DisplayName}  ·  UE {editor.Engine}{(editor.Headless ? "  ·  headless" : "")}{(editor.RunningJob is not null ? "  ·  busy" : "")}"));

    public string TargetLabel => Target?.DisplayName ?? (Editors.Count switch
    {
        0 => "the next editor that connects",
        1 => Editors[0].DisplayName,
        _ => "whichever editor asks first"
    });

    private bool initialized;
    private readonly Dictionary<string, ExportJobItem> byId = new();
    private DispatcherTimer? clock;

    public void Initialize()
    {
        if (initialized) return;

        initialized = true;

        /* The state is read where the change happened, since the job may have moved on again by the
         * time the UI thread gets to it */
        ReflectionBridge.JobChanged += job =>
        {
            var state = job.State;

            Dispatcher.UIThread.Post(() => OnJobChanged(job, state));
        };

        ReflectionBridge.LinesAdded += (job, lines) => Dispatcher.UIThread.Post(() => OnLinesAdded(job, lines));
        ReflectionBridge.EditorsChanged += () => Dispatcher.UIThread.Post(RefreshEditors);

        /* Whatever was queued from outside before anything here was listening */
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var job in ReflectionBridge.AllJobs) OnJobChanged(job, job.State);

            RefreshEditors();
        });

        clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        clock.Tick += (_, _) =>
        {
            foreach (var job in Jobs.Where(job => job.IsBusy)) job.UpdateClock();
        };
        clock.Start();
    }

    /* Sends assets of Profile to the editor picked, or whichever asks first */
    public ExportJobItem? Export(IReadOnlyList<string> paths, BaseProfile profile)
    {
        if (paths.Count == 0) return null;

        var job = ReflectionBridge.Enqueue(paths, profile.FileID, profile.Name, Target?.Id);

        /* Raised from the queue already, but the caller wants the item now to show it */
        OnJobChanged(job, EBridgeJobState.Waiting);

        return byId.GetValueOrDefault(job.Id);
    }

    public void Cancel(ExportJobItem item) => ReflectionBridge.Cancel(item.Id);

    public void ClearFinished()
    {
        ReflectionBridge.ClearFinished();

        foreach (var item in Jobs.Where(job => !job.IsBusy).ToList())
        {
            Jobs.Remove(item);
            byId.Remove(item.Id);
        }

        UpdateFlags();
    }

    private void OnJobChanged(BridgeJob job, EBridgeJobState state)
    {
        if (!byId.TryGetValue(job.Id, out var item))
        {
            /* Taken off the list while it was being told about */
            if (ReflectionBridge.Find(job.Id) is null) return;

            item = new ExportJobItem(job);
            byId[job.Id] = item;
            Jobs.Insert(0, item);
        }

        item.Refresh(state);

        UpdateFlags();
    }

    private void OnLinesAdded(BridgeJob job, IReadOnlyList<BridgeLogLine> lines)
    {
        /* Lines only come from an editor working on it */
        if (!byId.TryGetValue(job.Id, out var item))
        {
            OnJobChanged(job, EBridgeJobState.Running);

            if (!byId.TryGetValue(job.Id, out item)) return;
        }

        item.Append(lines);
    }

    /* Cloud started or stopped, which is the whole of whether anything can connect */
    public void RefreshConnection() => RefreshEditors();

    private void RefreshEditors()
    {
        var connected = ReflectionBridge.ConnectedEditors;

        /* Kept as the same objects where nothing changed, so a picked target stays picked */
        for (var at = Editors.Count - 1; at >= 0; at--)
        {
            if (connected.All(editor => editor.Id != Editors[at].Id)) Editors.RemoveAt(at);
        }

        foreach (var editor in connected)
        {
            if (Editors.All(known => known.Id != editor.Id)) Editors.Add(editor);
        }

        if (Target is not null && Editors.All(editor => editor.Id != Target.Id)) Target = null;

        IsCloudRunning = MainWindowModel.IsAPIServiceRunning;
        IsConnected = Editors.Count > 0;
        HasSeveralEditors = Editors.Count > 1;

        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(ConnectionDetail));
        OnPropertyChanged(nameof(TargetLabel));
        OnPropertyChanged(nameof(WhereEditor));
    }

    private void UpdateFlags()
    {
        HasJobs = Jobs.Count > 0;
        HasActiveJobs = Jobs.Any(job => job.IsBusy);
        HasFinishedJobs = Jobs.Any(job => !job.IsBusy);
        WorkingJob = Jobs.LastOrDefault(job => job.IsWorking);
    }
}
