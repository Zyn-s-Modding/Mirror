using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using CommunityToolkit.Mvvm.ComponentModel;

using Mirror.Cloud.Objects;
using Mirror.Models.Enums;

namespace Mirror.Models.Assets;

/* One line of what Reflection said, already classified so the view is only picking colours */
public sealed class ExportLogLine
{
    public string Time { get; private init; } = string.Empty;

    /* Said only where it is not one of Reflection's own, which is most of them */
    public string Category { get; private init; } = string.Empty;
    public bool HasCategory => Category.Length > 0;

    public string Text { get; private init; } = string.Empty;
    public EBuildLogKind Kind { get; private init; }

    public bool IsWarning => Kind == EBuildLogKind.Warning;
    public bool IsError => Kind == EBuildLogKind.Error;
    public bool IsSuccess => Kind == EBuildLogKind.Success;
    public bool IsNotice => Kind == EBuildLogKind.Notice;
    public bool IsProgress => Kind == EBuildLogKind.Progress;

    public static ExportLogLine From(BridgeLogLine line)
    {
        var verbosity = line.Verbosity;

        var kind = verbosity.Equals("Error", StringComparison.OrdinalIgnoreCase) || verbosity.Equals("Fatal", StringComparison.OrdinalIgnoreCase)
            ? EBuildLogKind.Error
            : verbosity.Equals("Warning", StringComparison.OrdinalIgnoreCase)
                ? EBuildLogKind.Warning
                : verbosity.Equals("Display", StringComparison.OrdinalIgnoreCase)
                    ? EBuildLogKind.Normal
                    : EBuildLogKind.Progress;

        return new ExportLogLine
        {
            Time = line.Time.ToString("HH:mm:ss"),
            Category = line.Category.StartsWith("LogReflect", StringComparison.Ordinal) ? string.Empty : line.Category,
            Text = StripPrefix(line.Text, line.Category),
            Kind = kind
        };
    }

    /* Mirror's own lines about the export, rather than anything Reflection said */
    public static ExportLogLine Notice(string text) => new()
    {
        Time = DateTime.Now.ToString("HH:mm:ss"),
        Text = text,
        Kind = EBuildLogKind.Notice
    };

    public static ExportLogLine Outcome(string text, EBuildLogKind kind) => new()
    {
        Time = DateTime.Now.ToString("HH:mm:ss"),
        Text = text,
        Kind = kind
    };

    /* Some lines arrive already formatted with their category in front, which the gutter says anyway */
    private static string StripPrefix(string text, string category)
    {
        if (category.Length == 0 || !text.StartsWith(category + ":", StringComparison.Ordinal)) return text;

        var rest = text[(category.Length + 1)..].TrimStart();

        foreach (var verbosity in new[] { "Display:", "Warning:", "Error:", "Log:", "Verbose:" })
        {
            if (rest.StartsWith(verbosity, StringComparison.Ordinal)) return rest[verbosity.Length..].TrimStart();
        }

        return rest;
    }
}

/* An export as the activity list shows it, following the bridge job underneath */
public partial class ExportJobItem : ObservableObject
{
    public ExportJobItem(BridgeJob job)
    {
        Job = job;

        Lines.Add(ExportLogLine.Notice(job.Paths.Count == 1
            ? $"Sending {job.Paths[0]} from {job.BuildName}"
            : $"Sending {job.Paths.Count:N0} assets from {job.BuildName}"));

        Refresh(job.State);
    }

    public BridgeJob Job { get; }

    public string Id => Job.Id;

    public ObservableCollection<ExportLogLine> Lines { get; } = [];

    public string Title => Job.Paths.Count == 1 ? AssetIndex.NameOf(Job.Paths[0]) : $"{Job.Paths.Count:N0} assets";

    public string PathsLabel => Job.Paths.Count == 1 ? Job.Paths[0] : string.Join(", ", Job.Paths.Take(3).Select(AssetIndex.NameOf)) + (Job.Paths.Count > 3 ? "…" : string.Empty);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateLabel))]
    [NotifyPropertyChangedFor(nameof(IsWaiting))]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(IsSucceeded))]
    [NotifyPropertyChangedFor(nameof(IsPartial))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(IsInactive))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    private EBridgeJobState _state;

    [ObservableProperty] private string _subtitle = string.Empty;
    [ObservableProperty] private string _elapsed = string.Empty;
    [ObservableProperty] private int _warnings;
    [ObservableProperty] private int _errors;

    public bool IsWaiting => State == EBridgeJobState.Waiting;
    public bool IsWorking => State is EBridgeJobState.Delivered or EBridgeJobState.Running;
    public bool IsBusy => IsWaiting || IsWorking;
    public bool IsSucceeded => State == EBridgeJobState.Succeeded;
    public bool IsPartial => State == EBridgeJobState.Partial;
    public bool IsFailed => State is EBridgeJobState.Failed or EBridgeJobState.Undelivered or EBridgeJobState.Lost;
    public bool IsInactive => State == EBridgeJobState.Cancelled;
    public bool CanCancel => State == EBridgeJobState.Waiting;

    public string StateLabel => State switch
    {
        EBridgeJobState.Waiting => "Waiting for editor",
        EBridgeJobState.Delivered => "Sent",
        EBridgeJobState.Running => "Reflecting",
        EBridgeJobState.Succeeded => "Done",
        EBridgeJobState.Partial => $"{Job.Results.Count(result => result.Reflected)} of {Job.Results.Count}",
        EBridgeJobState.Failed => "Failed",
        EBridgeJobState.Cancelled => "Cancelled",
        EBridgeJobState.Undelivered => "Not delivered",
        EBridgeJobState.Lost => "Lost",
        _ => State.ToString()
    };

    private EBridgeJobState? announced;

    /* Takes in the state the job moved to, adding a line of Mirror's own whenever it moves on.
     *
     * The state is the one the job had when it changed rather than the one it has by now: lines and
     * changes come in on the server's threads and are handed over one after another, and reading
     * the job as it is now would put a finished export's outcome ahead of its last lines. */
    public void Refresh(EBridgeJobState state)
    {
        var previous = announced;
        State = state;

        UpdateClock();

        if (previous != state)
        {
            announced = state;

            switch (state)
            {
                case EBridgeJobState.Delivered when previous is not null:
                    Lines.Add(ExportLogLine.Notice($"Picked up by {Job.EditorName}"));
                    break;

                case EBridgeJobState.Running when previous is not EBridgeJobState.Running:
                    Lines.Add(ExportLogLine.Notice($"Reflecting in {Job.EditorName}"));
                    break;

                case EBridgeJobState.Succeeded:
                case EBridgeJobState.Partial:
                case EBridgeJobState.Failed:
                    AddIssues();
                    Lines.Add(ExportLogLine.Outcome(OutcomeText(state), state switch
                    {
                        EBridgeJobState.Succeeded => EBuildLogKind.Success,
                        EBridgeJobState.Partial => EBuildLogKind.Warning,
                        _ => EBuildLogKind.Error
                    }));
                    break;

                case EBridgeJobState.Cancelled:
                case EBridgeJobState.Undelivered:
                case EBridgeJobState.Lost:
                    Lines.Add(ExportLogLine.Outcome(Job.Message ?? StateLabel, EBuildLogKind.Error));
                    break;
            }
        }
    }

    public void Append(IEnumerable<BridgeLogLine> lines)
    {
        foreach (var line in lines)
        {
            var added = ExportLogLine.From(line);

            if (added.IsWarning) Warnings++;
            if (added.IsError) Errors++;

            Lines.Add(added);
        }
    }

    /* The clock in the list, and who has it */
    public void UpdateClock()
    {
        var started = Job.Started ?? Job.Delivered ?? Job.Created;
        var ended = Job.Finished ?? DateTime.UtcNow;
        var span = ended - (IsWaiting ? Job.Created : started);

        Elapsed = span.TotalMinutes >= 1 ? $"{(int) span.TotalMinutes}m {span.Seconds:00}s" : $"{Math.Max(0, span.TotalSeconds):0.0}s";

        var who = Job.EditorName ?? (IsWaiting ? "Any editor" : "—");
        Subtitle = $"{who}  ·  {Job.Created.ToLocalTime():HH:mm}";
    }

    private void AddIssues()
    {
        foreach (var issue in Job.Issues)
        {
            var count = issue.Count > 1 ? $" (x{issue.Count})" : string.Empty;
            var detail = issue.Detail.Length > 0 ? $": {issue.Detail}" : string.Empty;

            Lines.Add(ExportLogLine.Outcome($"[{issue.Kind}] {issue.Asset} · {issue.Summary}{count}{detail}", EBuildLogKind.Warning));
        }

        foreach (var result in Job.Results.Where(result => !result.Reflected))
        {
            Lines.Add(ExportLogLine.Outcome($"Not reflected: {result.Path}", EBuildLogKind.Error));
        }
    }

    private string OutcomeText(EBridgeJobState state)
    {
        var reflected = Job.Results.Count(result => result.Reflected);
        var issues = Job.Issues.Count;
        var issueText = issues > 0 ? $", {issues} issue{(issues == 1 ? "" : "s")} reported" : string.Empty;

        return state switch
        {
            EBridgeJobState.Succeeded when Job.Results.Count == 1 => $"Reflected in {Elapsed}{issueText}",
            EBridgeJobState.Succeeded => $"Reflected all {reflected} in {Elapsed}{issueText}",
            EBridgeJobState.Partial => $"Reflected {reflected} of {Job.Results.Count}{issueText}",
            _ => Job.Message ?? $"Nothing was reflected{issueText}"
        };
    }
}
