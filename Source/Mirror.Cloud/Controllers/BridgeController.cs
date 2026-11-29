using Microsoft.AspNetCore.Mvc;

using Mirror.Cloud.Objects;

/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */
/* Mirror Cloud Controller: Bridge                                                                                                  */
/*                                                                                                                                  */
/* The editor's half of the Reflection bridge (see ReflectionBridge). Reflection asks /bridge/next for work, holding the request   */
/* open until there is some, and reports back against the job it was handed: when it starts, what it logs, how it went.          */
/* ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~ */

namespace Mirror.Cloud.Controllers;

public sealed class BridgeLogLineBody
{
    public long Seq { get; set; }
    public double Time { get; set; }
    public string? Category { get; set; }
    public string? Verbosity { get; set; }
    public string? Text { get; set; }
}

public sealed class BridgeLogBody
{
    public string? Editor { get; set; }
    public BridgeLogLineBody[]? Lines { get; set; }
}

public sealed class BridgeResultBody
{
    public string? Path { get; set; }
    public bool Reflected { get; set; }
}

public sealed class BridgeIssueBody
{
    public string? Asset { get; set; }
    public string? Path { get; set; }
    public string? Type { get; set; }
    public string? Kind { get; set; }
    public string? Summary { get; set; }
    public string? Detail { get; set; }
    public int Count { get; set; } = 1;
}

public sealed class BridgeFinishBody
{
    public string? Editor { get; set; }
    public string? Message { get; set; }
    public BridgeLogLineBody[]? Lines { get; set; }
    public BridgeResultBody[]? Results { get; set; }
    public BridgeIssueBody[]? Issues { get; set; }
}

public sealed class BridgeLandingBody
{
    public string? Path { get; set; }
    public string? EditorPath { get; set; }
    public string? Lands { get; set; }
    public string[]? By { get; set; }
}

public sealed class BridgeAnswerBody
{
    public string? Editor { get; set; }
    public BridgeLandingBody[]? Results { get; set; }
}

public sealed class BridgeEnqueueBody
{
    public string[]? Paths { get; set; }

    /* A profile by its file id or name. Left out, the one Mirror has open. */
    public string? Build { get; set; }

    /* An editor by the id it asks with. Left out, whichever asks first. */
    public string? Target { get; set; }
}

public partial class CloudApiController
{
    /* The longest an editor's request is held. Reflection asks for less; this is only a ceiling. */
    private static readonly TimeSpan BridgeMaxWait = TimeSpan.FromSeconds(30);

    private static readonly JsonResult NoSuchJobResponse =
        new(new
        {
            errorCode = "cloud.bridge.no_job",
            errorMessage = "Mirror has no export by that id",
            numericErrorCode = 1010
        })
        {
            StatusCode = StatusCodes.Status404NotFound
        };

    /* Waits for the next export meant for this editor. 204 when there was none in time, which is
     * the editor's cue to ask again. */
    [HttpGet("bridge/next")]
    public async Task<ActionResult> GetNextBridgeJob(string? editor, string? project, string? projectFile, string? engine,
        string? plugin, bool headless = false, int wait = 10, string? can = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(editor)) return BadRequest(new
        {
            errorCode = "cloud.bridge.no_editor",
            errorMessage = "Say which editor is asking",
            numericErrorCode = 1011
        });

        var asking = ReflectionBridge.Touch(editor, project, projectFile, engine, plugin, headless, can);
        var held = TimeSpan.FromSeconds(Math.Clamp(wait, 0, (int) BridgeMaxWait.TotalSeconds));

        var work = await ReflectionBridge.WaitForWorkAsync(asking, held, cancellationToken);

        if (work?.Query is { } query)
        {
            return new JsonResult(new
            {
                kind = "where",
                id = query.Id,
                project = query.Project,
                profile = query.Profile,
                paths = query.Paths
            });
        }

        if (work?.Job is not { } job) return NoContent();

        return new JsonResult(new
        {
            kind = "export",
            id = job.Id,
            build = job.Build,
            buildName = job.BuildName,
            paths = job.Paths
        });
    }

    [HttpPost("bridge/jobs/{id}/start")]
    public ActionResult StartBridgeJob(string id, [FromBody] BridgeLogBody? body)
    {
        var job = ReflectionBridge.Start(id, body?.Editor ?? string.Empty);
        if (job is null) return NoSuchJobResponse;

        if (body?.Lines is { Length: > 0 } lines) ReflectionBridge.AddLines(id, body.Editor ?? string.Empty, ToLines(lines));

        return new JsonResult(new { id, state = job.State.ToString() });
    }

    [HttpPost("bridge/jobs/{id}/log")]
    public ActionResult PostBridgeLog(string id, [FromBody] BridgeLogBody? body)
    {
        var job = ReflectionBridge.AddLines(id, body?.Editor ?? string.Empty, ToLines(body?.Lines));
        if (job is null) return NoSuchJobResponse;

        return new JsonResult(new { id, state = job.State.ToString() });
    }

    [HttpPost("bridge/jobs/{id}/finish")]
    public ActionResult FinishBridgeJob(string id, [FromBody] BridgeFinishBody? body)
    {
        var editor = body?.Editor ?? string.Empty;

        /* What was still waiting to be sent goes in ahead of the outcome, so the log is whole by the
         * time anything shows it as done */
        if (ReflectionBridge.AddLines(id, editor, ToLines(body?.Lines)) is null) return NoSuchJobResponse;

        var results = (body?.Results ?? [])
            .Where(result => !string.IsNullOrWhiteSpace(result.Path))
            .Select(result => new BridgeAssetResult { Path = result.Path!, Reflected = result.Reflected })
            .ToList();

        var issues = (body?.Issues ?? [])
            .Select(issue => new BridgeIssue
            {
                Asset = issue.Asset ?? string.Empty,
                Path = issue.Path ?? string.Empty,
                Type = issue.Type ?? string.Empty,
                Kind = issue.Kind ?? string.Empty,
                Summary = issue.Summary ?? string.Empty,
                Detail = issue.Detail ?? string.Empty,
                Count = Math.Max(1, issue.Count)
            })
            .ToList();

        var job = ReflectionBridge.Finish(id, editor, results, issues, body?.Message);
        if (job is null) return NoSuchJobResponse;

        return new JsonResult(new { id, state = job.State.ToString() });
    }

    /* An editor's answer to where paths would land */
    [HttpPost("bridge/queries/{id}")]
    public ActionResult AnswerBridgeQuery(string id, [FromBody] BridgeAnswerBody? body)
    {
        var landings = (body?.Results ?? [])
            .Where(result => !string.IsNullOrWhiteSpace(result.Path))
            .Select(result => new BridgeLanding
            {
                Path = result.Path!,
                EditorPath = result.EditorPath ?? string.Empty,
                Lands = string.IsNullOrWhiteSpace(result.Lands) ? result.EditorPath ?? string.Empty : result.Lands,
                By = result.By ?? []
            })
            .ToList();

        /* Asked too long ago, and given up on */
        if (!ReflectionBridge.Answer(id, landings)) return NotFound();

        return new JsonResult(new { id, answered = landings.Count });
    }

    /* Where paths would land in a connected editor, for trying the question from outside the app */
    [HttpGet("bridge/where")]
    public async Task<ActionResult> GetBridgeWhere(string? path, string? editor, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || MainProfile is not { IsInitialized: true } profile) return NotInitializedResponse;

        var asked = ReflectionBridge.ConnectedEditors.FirstOrDefault(it => it.CanSayWhere && (editor is null || it.Id == editor));
        if (asked is null) return NotFoundResponse;

        var landings = await ReflectionBridge.WhereAsync(asked, profile.Provider.ProjectName, profile.Name, [path], TimeSpan.FromSeconds(5), cancellationToken);

        return new JsonResult(new { editor = asked.DisplayName, answered = landings is not null, landings });
    }

    /* Queues an export from outside the app, the same as its asset browser does */
    [HttpPost("bridge/jobs")]
    public ActionResult EnqueueBridgeJob([FromBody] BridgeEnqueueBody? body)
    {
        var paths = body?.Paths?.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray() ?? [];

        if (paths.Length == 0) return BadRequest(new
        {
            errorCode = "cloud.bridge.no_paths",
            errorMessage = "No paths supplied",
            numericErrorCode = 1012
        });

        BaseProfileOrNull(body?.Build, out var profile, out var error);
        if (error is not null) return error;
        if (profile is null) return NotInitializedResponse;

        var job = ReflectionBridge.Enqueue(paths, profile.FileID, profile.Name, body?.Target);

        return new JsonResult(new { id = job.Id, state = job.State.ToString(), paths = job.Paths });
    }

    [HttpGet("bridge/jobs/{id}")]
    public ActionResult GetBridgeJob(string id)
    {
        var job = ReflectionBridge.Find(id);
        if (job is null) return NoSuchJobResponse;

        return new JsonResult(new
        {
            id = job.Id,
            state = job.State.ToString(),
            message = job.Message,
            build = job.Build,
            editor = job.EditorName,
            paths = job.Paths,
            created = job.Created,
            started = job.Started,
            finished = job.Finished,
            results = job.Results,
            issues = job.Issues,
            lines = job.SnapshotLines()
        });
    }

    /* Who is connected, and what has been asked of them */
    [HttpGet("bridge/status")]
    public ActionResult GetBridgeStatus()
    {
        return new JsonResult(new
        {
            editors = ReflectionBridge.Editors.Select(editor => new
            {
                id = editor.Id,
                project = editor.Project,
                projectFile = editor.ProjectFile,
                engine = editor.Engine,
                plugin = editor.PluginVersion,
                headless = editor.Headless,
                connected = editor.IsConnected,
                lastSeen = editor.LastSeen,
                runningJob = editor.RunningJob
            }),
            jobs = ReflectionBridge.AllJobs.Select(job => new
            {
                id = job.Id,
                state = job.State.ToString(),
                editor = job.EditorName,
                paths = job.Paths.Count,
                created = job.Created,
                finished = job.Finished
            })
        });
    }

    /* The build an export names, or the one Mirror has open */
    private static void BaseProfileOrNull(string? named, out Mirror.Resources.Framework.Base.BaseProfile? profile, out ActionResult? error)
    {
        error = null;
        profile = null;

        if (string.IsNullOrWhiteSpace(named))
        {
            profile = MainProfile is { IsInitialized: true } ? MainProfile : null;

            return;
        }

        var matches = BuildsNamed(named);

        if (matches.Count == 0)
        {
            error = NotFoundResponse;

            return;
        }

        if (matches.Count > 1)
        {
            error = AmbiguousBuildResponse;

            return;
        }

        profile = matches[0];
    }

    private static IEnumerable<BridgeLogLine> ToLines(IEnumerable<BridgeLogLineBody>? lines) =>
        (lines ?? []).Select(line => new BridgeLogLine
        {
            Sequence = line.Seq,
            Time = line.Time > 0 ? DateTime.UnixEpoch.AddSeconds(line.Time).ToLocalTime() : DateTime.Now,
            Category = line.Category ?? string.Empty,
            Verbosity = line.Verbosity ?? string.Empty,
            Text = line.Text ?? string.Empty
        });
}
