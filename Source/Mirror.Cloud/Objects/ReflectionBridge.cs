using Serilog;

namespace Mirror.Cloud.Objects;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Reflection Bridge                                                                                                                */
/*                                                                                                                                  */
/* How Mirror hands an asset to an Unreal Editor running Reflection, and hears back what Reflection said while it imported it.     */
/*                                                                                                                                  */
/* Mirror has no way into the editor: the editor is the one that reaches out. Reflection keeps a request open to                   */
/* /api/bridge/next, which Mirror answers as soon as there is something to export, and then posts what it logs and how each asset */
/* went back against the job it was given. Everything here is that queue and what it has heard, kept in memory for as long as     */
/* Mirror is open.                                                                                                                  */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

public enum EBridgeJobState
{
    /* Nobody has picked it up yet */
    Waiting,

    /* An editor has it, and has not said it started */
    Delivered,

    Running,
    Succeeded,

    /* Some of its assets came across and some didn't */
    Partial,

    Failed,
    Cancelled,

    /* No editor asked for work before it was given up on */
    Undelivered,

    /* The editor that had it stopped answering partway through */
    Lost
}

/* One line Reflection logged while it was working on a job */
public sealed class BridgeLogLine
{
    public long Sequence { get; init; }
    public DateTime Time { get; init; }
    public string Category { get; init; } = string.Empty;
    public string Verbosity { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
}

/* How one asset of a job went */
public sealed class BridgeAssetResult
{
    public string Path { get; init; } = string.Empty;
    public bool Reflected { get; init; }
}

/* Something Reflection's import report held for an asset */
public sealed class BridgeIssue
{
    public string Asset { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public int Count { get; init; } = 1;
}

/* Where an asset would land in an editor, as that editor's own redirects put it */
public sealed class BridgeLanding
{
    public string Path { get; init; } = string.Empty;

    /* The editor path before any redirect */
    public string EditorPath { get; init; } = string.Empty;

    public string Lands { get; init; } = string.Empty;

    /* The redirectors that moved it, in the order they were applied */
    public IReadOnlyList<string> By { get; init; } = [];

    public bool Moved => By.Count > 0 && !Lands.Equals(EditorPath, StringComparison.Ordinal);
}

/* A question for one editor, answered off its redirect settings */
internal sealed class BridgeQuery
{
    public string Id { get; init; } = string.Empty;
    public string Editor { get; init; } = string.Empty;
    public string Project { get; init; } = string.Empty;
    public string Profile { get; init; } = string.Empty;
    public IReadOnlyList<string> Paths { get; init; } = [];

    public bool Sent;

    public TaskCompletionSource<IReadOnlyList<BridgeLanding>> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/* What an editor is handed when it asks: an export, or a question */
internal sealed record BridgeWork(BridgeJob? Job, BridgeQuery? Query);

/* An Unreal Editor that has asked Mirror for work */
public sealed class BridgeEditor
{
    public string Id { get; init; } = string.Empty;

    /* The folder the .uproject sits in, which is what tells two copies of one project apart */
    public string Project { get; internal set; } = string.Empty;
    public string ProjectFile { get; internal set; } = string.Empty;
    public string Engine { get; internal set; } = string.Empty;
    public string PluginVersion { get; internal set; } = string.Empty;

    /* A commandlet serving the bridge, rather than an editor somebody is sat in front of */
    public bool Headless { get; internal set; }

    /* What it says it can answer beyond exports. An older Reflection says nothing, and is only
     * ever sent exports. */
    internal HashSet<string> Capabilities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool CanSayWhere => Capabilities.Contains("where");

    public DateTime LastSeen { get; internal set; }
    internal int OpenRequests;
    public string? RunningJob { get; internal set; }

    /* Asking right now, busy with a job, or between one ask and the next */
    public bool IsConnected =>
        OpenRequests > 0 || RunningJob is not null || DateTime.UtcNow - LastSeen < ReflectionBridge.EditorGrace;

    public string DisplayName => Project.Length > 0 ? Project : "Unreal Editor";
}

public sealed class BridgeJob
{
    public string Id { get; init; } = string.Empty;

    /* The profile the assets are read from, by its file id, which every request of the job is pinned to */
    public string Build { get; init; } = string.Empty;
    public string BuildName { get; init; } = string.Empty;

    public IReadOnlyList<string> Paths { get; init; } = [];

    /* The editor it is meant for. Null is whichever asks first. */
    public string? Target { get; init; }

    public string? Editor { get; internal set; }
    public string? EditorName { get; internal set; }

    public EBridgeJobState State { get; internal set; } = EBridgeJobState.Waiting;
    public string? Message { get; internal set; }

    public DateTime Created { get; init; } = DateTime.UtcNow;
    public DateTime? Delivered { get; internal set; }
    public DateTime? Started { get; internal set; }
    public DateTime? Finished { get; internal set; }

    /* When the editor was last heard from about this job, which is what tells a long import from a lost one */
    internal DateTime LastHeard;

    private readonly List<BridgeLogLine> lines = [];
    private readonly HashSet<long> sequences = [];

    public IReadOnlyList<BridgeAssetResult> Results { get; internal set; } = [];
    public IReadOnlyList<BridgeIssue> Issues { get; internal set; } = [];

    public bool IsFinished => State is EBridgeJobState.Succeeded or EBridgeJobState.Partial or EBridgeJobState.Failed
        or EBridgeJobState.Cancelled or EBridgeJobState.Undelivered or EBridgeJobState.Lost;

    public bool IsActive => State is EBridgeJobState.Delivered or EBridgeJobState.Running;

    public BridgeLogLine[] SnapshotLines()
    {
        lock (lines) return lines.ToArray();
    }

    /* Lines arrive in batches that can overtake one another, so each goes in where its sequence says,
     * and a batch sent twice is only kept once. Hands back the ones that were new. */
    internal List<BridgeLogLine> Append(IEnumerable<BridgeLogLine> incoming)
    {
        var added = new List<BridgeLogLine>();

        lock (lines)
        {
            foreach (var line in incoming.OrderBy(line => line.Sequence))
            {
                if (!sequences.Add(line.Sequence)) continue;

                var at = lines.Count;

                while (at > 0 && lines[at - 1].Sequence > line.Sequence) at--;

                lines.Insert(at, line);
                added.Add(line);
            }
        }

        return added;
    }
}

public static class ReflectionBridge
{
    /* How long an editor counts as connected after its last request ended. It asks again straight
     * away, so this only has to cover the gap between one request and the next. */
    public static readonly TimeSpan EditorGrace = TimeSpan.FromSeconds(20);

    /* How long a job waits for an editor before it is given up on. Long enough to open the editor
     * after asking, short enough that an export never lands long after anyone remembers asking. */
    public static TimeSpan DeliveryTimeout = TimeSpan.FromMinutes(5);

    /* How long an editor can say nothing about a job it has before the job counts as lost. Generous,
     * since one asset can keep the editor busy compiling without anything to report. */
    public static TimeSpan SilenceTimeout = TimeSpan.FromMinutes(10);

    /* Finished jobs kept for the activity list */
    private const int KeptJobs = 200;

    public static event Action<BridgeJob>? JobChanged;
    public static event Action<BridgeJob, IReadOnlyList<BridgeLogLine>>? LinesAdded;
    public static event Action? EditorsChanged;

    private static readonly object Gate = new();
    private static readonly List<BridgeJob> Jobs = [];
    private static readonly Dictionary<string, BridgeEditor> KnownEditors = new(StringComparer.Ordinal);
    private static readonly List<BridgeQuery> Queries = [];

    /* Completed and swapped whenever there is new work, which is what a waiting editor is woken by */
    private static TaskCompletionSource WorkArrived = NewSignal();

    private static readonly Timer Sweep = new(_ => SweepJobs(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static IReadOnlyList<BridgeEditor> Editors
    {
        get
        {
            lock (Gate) return KnownEditors.Values.OrderByDescending(editor => editor.LastSeen).ToList();
        }
    }

    public static IReadOnlyList<BridgeEditor> ConnectedEditors => Editors.Where(editor => editor.IsConnected).ToList();

    public static IReadOnlyList<BridgeJob> AllJobs
    {
        get
        {
            lock (Gate) return Jobs.ToList();
        }
    }

    public static BridgeJob? Find(string id)
    {
        lock (Gate) return Jobs.FirstOrDefault(job => job.Id == id);
    }

    /* Queues an export. Each path is one asset, in the form the export endpoint takes. */
    public static BridgeJob Enqueue(IEnumerable<string> paths, string build, string buildName, string? target = null)
    {
        var job = new BridgeJob
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Build = build,
            BuildName = buildName,
            Paths = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Target = target
        };

        lock (Gate)
        {
            Jobs.Add(job);

            /* Only finished ones are let go, oldest first */
            while (Jobs.Count > KeptJobs && Jobs.FirstOrDefault(it => it.IsFinished) is { } oldest)
            {
                Jobs.Remove(oldest);
            }

            Wake();
        }

        Log.Information("[Mirror.Cloud]: Export {Id} queued for Reflection, {Count} asset(s) from {Build}", job.Id, job.Paths.Count, buildName);

        JobChanged?.Invoke(job);

        return job;
    }

    /* Only one nobody has picked up yet. One an editor already has is the editor's to finish. */
    public static bool Cancel(string id)
    {
        BridgeJob? job;

        lock (Gate)
        {
            job = Jobs.FirstOrDefault(it => it.Id == id);
            if (job is null || job.State != EBridgeJobState.Waiting) return false;

            job.State = EBridgeJobState.Cancelled;
            job.Message = "Cancelled before an editor picked it up";
            job.Finished = DateTime.UtcNow;
        }

        JobChanged?.Invoke(job);

        return true;
    }

    /* Takes the finished ones off the list */
    public static void ClearFinished()
    {
        List<BridgeJob> removed;

        lock (Gate)
        {
            removed = Jobs.Where(job => job.IsFinished).ToList();
            Jobs.RemoveAll(job => job.IsFinished);
        }

        foreach (var job in removed) JobChanged?.Invoke(job);
    }

    private static void Wake()
    {
        var signal = WorkArrived;
        WorkArrived = NewSignal();
        signal.TrySetResult();
    }

    /* Editor side ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

    internal static BridgeEditor Touch(string id, string? project, string? projectFile, string? engine, string? plugin, bool headless, string? can = null)
    {
        bool added;
        BridgeEditor editor;

        lock (Gate)
        {
            added = !KnownEditors.TryGetValue(id, out editor!);

            if (added)
            {
                editor = new BridgeEditor { Id = id };
                KnownEditors[id] = editor;
            }

            if (!string.IsNullOrWhiteSpace(project)) editor.Project = project;
            if (!string.IsNullOrWhiteSpace(projectFile)) editor.ProjectFile = projectFile;
            if (!string.IsNullOrWhiteSpace(engine)) editor.Engine = engine;
            if (!string.IsNullOrWhiteSpace(plugin)) editor.PluginVersion = plugin;

            editor.Headless = headless;
            editor.Capabilities = new HashSet<string>((can ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
            editor.LastSeen = DateTime.UtcNow;
        }

        if (added)
        {
            Log.Information("[Mirror.Cloud]: Reflection connected from {Project} ({Engine})", editor.DisplayName, editor.Engine);

            EditorsChanged?.Invoke();
        }

        return editor;
    }

    /* Holds the editor's request until there is something for it or Wait runs out. Questions go
     * ahead of exports, since somebody is looking at the screen waiting on the answer. */
    internal static async Task<BridgeWork?> WaitForWorkAsync(BridgeEditor editor, TimeSpan wait, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + wait;
        var wasConnected = editor.IsConnected;

        Interlocked.Increment(ref editor.OpenRequests);

        if (!wasConnected) EditorsChanged?.Invoke();

        try
        {
            while (true)
            {
                Task signal;
                BridgeJob? job;

                lock (Gate)
                {
                    if (Queries.FirstOrDefault(it => !it.Sent && it.Editor == editor.Id) is { } query)
                    {
                        query.Sent = true;

                        return new BridgeWork(null, query);
                    }

                    job = Jobs.FirstOrDefault(it => it.State == EBridgeJobState.Waiting && (it.Target is null || it.Target == editor.Id));

                    if (job is not null)
                    {
                        job.State = EBridgeJobState.Delivered;
                        job.Editor = editor.Id;
                        job.EditorName = editor.DisplayName;
                        job.Delivered = job.LastHeard = DateTime.UtcNow;

                        editor.RunningJob = job.Id;
                    }

                    signal = WorkArrived.Task;
                }

                if (job is not null)
                {
                    JobChanged?.Invoke(job);

                    return new BridgeWork(job, null);
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return null;

                await Task.WhenAny(signal, Task.Delay(remaining, cancellationToken));

                if (cancellationToken.IsCancellationRequested) return null;
            }
        }
        catch (TaskCanceledException)
        {
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref editor.OpenRequests);
            editor.LastSeen = DateTime.UtcNow;
        }
    }

    /* Where Paths would land in Editor, which works it out from its own redirect settings. Null when
     * the editor can't be asked or doesn't answer in time, which is mostly an editor busy importing. */
    public static async Task<IReadOnlyList<BridgeLanding>?> WhereAsync(BridgeEditor editor, string project, string profile,
        IReadOnlyList<string> paths, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!editor.CanSayWhere || paths.Count == 0) return null;

        var query = new BridgeQuery
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Editor = editor.Id,
            Project = project,
            Profile = profile,
            Paths = paths
        };

        lock (Gate)
        {
            Queries.Add(query);
            Wake();
        }

        try
        {
            var answered = await Task.WhenAny(query.Answer.Task, Task.Delay(timeout, cancellationToken));

            return answered == query.Answer.Task ? await query.Answer.Task : null;
        }
        catch (TaskCanceledException)
        {
            return null;
        }
        finally
        {
            lock (Gate) Queries.Remove(query);
        }
    }

    internal static bool Answer(string id, IReadOnlyList<BridgeLanding> landings)
    {
        BridgeQuery? query;

        lock (Gate) query = Queries.FirstOrDefault(it => it.Id == id);

        return query is not null && query.Answer.TrySetResult(landings);
    }

    internal static BridgeJob? Start(string id, string editorId)
    {
        BridgeJob? job;

        lock (Gate)
        {
            job = Jobs.FirstOrDefault(it => it.Id == id);
            if (job is null) return null;

            if (job.State is EBridgeJobState.Delivered or EBridgeJobState.Lost)
            {
                job.State = EBridgeJobState.Running;
                job.Started ??= DateTime.UtcNow;
            }

            job.LastHeard = DateTime.UtcNow;

            if (KnownEditors.TryGetValue(editorId, out var editor))
            {
                editor.LastSeen = DateTime.UtcNow;
                editor.RunningJob = job.Id;
            }
        }

        JobChanged?.Invoke(job);

        return job;
    }

    internal static BridgeJob? AddLines(string id, string editorId, IEnumerable<BridgeLogLine> lines)
    {
        BridgeJob? job;
        var revived = false;

        lock (Gate)
        {
            job = Jobs.FirstOrDefault(it => it.Id == id);
            if (job is null) return null;

            job.LastHeard = DateTime.UtcNow;

            /* Thought lost, and wasn't */
            if (job.State == EBridgeJobState.Lost)
            {
                job.State = EBridgeJobState.Running;
                job.Message = null;
                job.Finished = null;
                revived = true;
            }

            if (KnownEditors.TryGetValue(editorId, out var editor)) editor.LastSeen = DateTime.UtcNow;
        }

        var added = job.Append(lines);

        if (revived) JobChanged?.Invoke(job);
        if (added.Count > 0) LinesAdded?.Invoke(job, added);

        return job;
    }

    internal static BridgeJob? Finish(string id, string editorId, IReadOnlyList<BridgeAssetResult> results, IReadOnlyList<BridgeIssue> issues, string? message)
    {
        BridgeJob? job;

        lock (Gate)
        {
            job = Jobs.FirstOrDefault(it => it.Id == id);
            if (job is null) return null;

            var reflected = results.Count(result => result.Reflected);

            job.Results = results;
            job.Issues = issues;
            job.Finished = DateTime.UtcNow;
            job.Started ??= job.Delivered ?? job.Finished;
            job.Message = string.IsNullOrWhiteSpace(message) ? null : message;
            job.State = results.Count == 0 || reflected == 0
                ? EBridgeJobState.Failed
                : reflected == results.Count ? EBridgeJobState.Succeeded : EBridgeJobState.Partial;

            if (KnownEditors.TryGetValue(editorId, out var editor))
            {
                editor.LastSeen = DateTime.UtcNow;
                if (editor.RunningJob == job.Id) editor.RunningJob = null;
            }
        }

        Log.Information("[Mirror.Cloud]: Export {Id} finished in {Editor}: {State}", job.Id, job.EditorName, job.State);

        JobChanged?.Invoke(job);

        return job;
    }

    /* Gives up on what nobody picked up, and on what an editor stopped talking about */
    private static void SweepJobs()
    {
        var changed = new List<BridgeJob>();

        try
        {
            lock (Gate)
            {
                var now = DateTime.UtcNow;

                foreach (var job in Jobs)
                {
                    if (job.State == EBridgeJobState.Waiting && now - job.Created > DeliveryTimeout)
                    {
                        job.State = EBridgeJobState.Undelivered;
                        job.Message = "No Unreal Editor running Reflection asked for it";
                        job.Finished = now;
                        changed.Add(job);
                    }
                    else if (job.IsActive && now - job.LastHeard > SilenceTimeout)
                    {
                        job.State = EBridgeJobState.Lost;
                        job.Message = $"{job.EditorName ?? "The editor"} stopped answering";
                        job.Finished = now;
                        changed.Add(job);

                        if (job.Editor is not null && KnownEditors.TryGetValue(job.Editor, out var editor) && editor.RunningJob == job.Id)
                        {
                            editor.RunningJob = null;
                        }
                    }
                }

                /* An editor that went quiet a while ago is no longer worth listing */
                foreach (var gone in KnownEditors.Values.Where(editor => !editor.IsConnected && now - editor.LastSeen > TimeSpan.FromMinutes(10)).ToList())
                {
                    KnownEditors.Remove(gone.Id);
                }
            }
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "[Mirror.Cloud]: Could not sweep the Reflection bridge");
        }

        foreach (var job in changed) JobChanged?.Invoke(job);

        /* Connection is read off the clock rather than set, so whoever is showing it is told to look again */
        EditorsChanged?.Invoke();
    }
}
