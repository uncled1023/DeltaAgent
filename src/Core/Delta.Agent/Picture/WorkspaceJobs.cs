using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Delta.Workspaces;
using Delta.Agent.Data;

namespace Delta.Agent.Picture;

/// <summary>A job's answer: the cleaned line for Delta, the sealed part's ref for the devices, or why there's none.</summary>
public sealed record JobResult(string Line, string? Card, string? Problem, DateTimeOffset At);

/// <summary>
/// Jobs for the workspaces (docs/orchestrator.md, the protocol's <c>job</c>): Delta's checks ask a workspace to work out
/// its side of something ("what's your event that overlaps the dentist?") and use the answer the next time they run, so a
/// check never waits on a workspace. Each job is asked once per key (the key names its inputs: when they change, it's a
/// new job); one that got no answer is asked again after <see cref="RetryAfter"/>.
/// </summary>
public sealed class WorkspaceJobs
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    private readonly DeltaOptions _options;
    private readonly ILogger<WorkspaceJobs> _log;
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);

    /// <summary>Gives the job to the workspace (its hub, or a test's): name, kind, question, what's sent with it.</summary>
    public Func<string, string, string, JsonObject, CancellationToken, Task<WorkspaceAnswer>> Give { get; set; }

    public WorkspaceJobs(DeltaOptions options, ILogger<WorkspaceJobs> log, WorkspaceHub? hub = null)
    {
        _options = options;
        _log = log;
        Give = (name, kind, question, given, ct) => hub?.JobAsync(name, kind, question, given, ct)
            ?? Task.FromResult(new WorkspaceAnswer("", null, "No workspaces here."));
    }

    /// <summary>The job's answer, if it has one.</summary>
    public JobResult? Result(string key)
    {
        using var db = PictureDb.Open(_options);
        return db.JobAnswers.Find(key)?.ToResult();
    }

    /// <summary>
    /// The job's answer if it has one (a line or a card); otherwise asks for it in the background (unless it's on its way,
    /// or it got no answer less than an hour ago) and returns null: the check uses it next time.
    /// </summary>
    public JobResult? Answer(string key, string workspace, string kind, string question, JsonObject given)
    {
        var known = Result(key);
        if (known is { Problem: null })
        {
            return known;
        }
        if (known is null || DateTimeOffset.Now - known.At >= RetryAfter)
        {
            _running.GetOrAdd(key, k => Task.Run(async () =>
            {
                try
                {
                    await RunAsync(k, workspace, kind, question, given, CancellationToken.None);
                }
                finally
                {
                    _running.TryRemove(k, out _);
                }
            }));
        }
        return null;
    }

    /// <summary>Gives the job now and keeps its answer.</summary>
    public async Task<JobResult> RunAsync(string key, string workspace, string kind, string question, JsonObject given, CancellationToken ct)
    {
        JobResult result;
        try
        {
            var answer = await Give(workspace, kind, question, given, ct);
            result = answer.Problem is { } problem
                ? new JobResult("", null, problem, DateTimeOffset.Now)
                : new JobResult(Quarantine.Clip(answer.ForDelta, 400), answer.Ref, answer.ForDelta.Length == 0 && answer.Ref is null ? "nothing came back" : null, DateTimeOffset.Now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new JobResult("", null, ex.Message, DateTimeOffset.Now);
        }
        if (result.Problem is { } why)
        {
            _log.LogInformation("The {Kind} job for {Workspace} got no answer: {Why}", kind, workspace, why);
        }
        using (var db = PictureDb.Open(_options))
        {
            if (db.JobAnswers.Find(key) is not { } row)
            {
                row = db.JobAnswers.Add(new JobAnswer { Key = key, Workspace = workspace, Kind = kind }).Entity;
            }
            (row.Line, row.Card, row.Problem, row.At) = (result.Line, result.Card, result.Problem, result.At);
            db.SaveChanges();
        }
        return result;
    }

    /// <summary>Waits for the jobs on their way (tests).</summary>
    public Task Settled() => Task.WhenAll(_running.Values);
}
