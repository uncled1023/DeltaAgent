using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Every process's own log of every exchange (<see cref="Episode"/>, the raw material for long-term memory later) and the
/// day's token usage for the budgets (<see cref="UsageDay"/>, <see cref="UsageByKind"/>, <see cref="UsageByJob"/>).
/// </summary>
public sealed class Store(DeltaOptions options)
{
    private readonly Lock _gate = new();

    /// <summary>
    /// A model call: its hour's row, with what it cost. A Claude one counts toward the day's totals too, and toward
    /// <paramref name="budget"/>'s when it has one. A local one costs no credit, so it never counts toward a budget.
    /// </summary>
    /// <param name="at">When, on the user's clock: its day is the one the budgets go by.</param>
    /// <param name="budget">Each kind has its own daily budget; null for a call no budget covers.</param>
    public void AddUsage(DateTime at, ModelCall call, UsageKind? budget = null)
    {
        var day = DateOnly.FromDateTime(at);
        lock (_gate)
        {
            using var db = LocalDb.Open(options);
            var row = db.UsageByJob.Find(day, at.Hour, call.Job, call.Engine, call.Model, call.Effort)
                ?? db.UsageByJob.Add(new UsageByJob
                {
                    Day = day, Hour = at.Hour, Job = call.Job, Engine = call.Engine, Model = call.Model, Effort = call.Effort, CostNanos = 0,
                }).Entity;
            // Priced before the call is added: what the row has so far, whether or not its calls were.
            row.CostNanos = row.Cost + call.Cost;
            row.Add(call.Input, call.Output, call.CacheRead, call.CacheWrite);
            row.Searches += call.Searches;
            row.ElapsedMs += call.ElapsedMs;
            if (call.Engine == ModelEngine.Claude)
            {
                // By the server's day, whatever time zone the user picks: the daily limit goes by it (DailyLimit). What the phone
                // asked on its own comes later, and counts on the day it was asked.
                var counted = call.Job == Jobs.Phone ? day : DateOnly.FromDateTime(DateTime.Now);
                (db.UsageDays.Find(counted) ?? db.UsageDays.Add(new UsageDay { Day = counted }).Entity).Add(call.Input, call.Output, call.CacheRead, call.CacheWrite);
                if (budget is { } kind)
                {
                    (db.UsageByKind.Find(day, kind) ?? db.UsageByKind.Add(new UsageByKind { Day = day, Kind = kind }).Entity)
                        .Add(call.Input, call.Output, call.CacheRead, call.CacheWrite);
                }
            }
            db.SaveChanges();
            if (call.Engine == ModelEngine.Claude && options.Metered is not null)
            {
                var today = DateOnly.FromDateTime(DateTime.Now);
                DailyLimit.Say(options, today, db.UsageDays.AsNoTracking().FirstOrDefault(u => u.Day == today)?.Counted ?? 0);
            }
        }
    }

    /// <summary>Stops a call that would go past the daily limit it counts in (<see cref="DailyLimit"/>).</summary>
    public void WithinLimit()
    {
        if (DailyLimit.Reached(options))
        {
            throw new DailyLimitException();
        }
    }

    /// <summary>Every row from one day through another.</summary>
    public List<UsageByJob> Usage(DateOnly from, DateOnly to)
    {
        using var db = LocalDb.Open(options);
        return [.. db.UsageByJob.AsNoTracking().Where(u => u.Day >= from && u.Day <= to)];
    }

    /// <summary>Per-job usage for the last <paramref name="days"/> days (today included), a day's together: newest first, biggest first.</summary>
    public List<UsageByJob> JobUsageSince(int days)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        return [.. Usage(today.AddDays(1 - Math.Max(1, days)), DateOnly.MaxValue).GroupBy(u => (u.Day, u.Job, u.Engine, u.Model)).Select(g => new UsageByJob
        {
            Day = g.Key.Day, Job = g.Key.Job, Engine = g.Key.Engine, Model = g.Key.Model, Requests = g.Sum(u => u.Requests),
            InputTokens = g.Sum(u => u.InputTokens), OutputTokens = g.Sum(u => u.OutputTokens), CacheReadTokens = g.Sum(u => u.CacheReadTokens),
            CacheWriteTokens = g.Sum(u => u.CacheWriteTokens), ElapsedMs = g.Sum(u => u.ElapsedMs), Searches = g.Sum(u => u.Searches),
        }).OrderByDescending(u => u.Day).ThenByDescending(u => u.Counted)];
    }

    /// <summary>Job names for <see cref="AddUsage"/>.</summary>
    public static class Jobs
    {
        public const string Chat = "chat";
        public const string Guest = "guest";
        public const string TopicCheck = "topic-check";
        public const string TopicPackage = "topic-package";
        public const string Brief = "brief";
        public const string EmailTriage = "email-triage";
        public const string EmailRecheck = "email-recheck";
        public const string EmailSent = "email-sent";
        public const string MeetingNotes = "meeting-notes";
        public const string Bookings = "bookings";
        public const string Texts = "texts";
        public const string TextsRecheck = "texts-recheck";
        public const string Ingest = "ingest";
        public const string LoopQuotes = "loop-quotes";
        public const string ErrandKinds = "errand-kinds";
        public const string CalendarKinds = "calendar-kinds";
        public const string FlightStatus = "flight-status";
        public const string TripNotes = "trip-notes";
        public const string TopicCategorize = "topic-categorize";
        /// <summary>Re-checking open loops like one the user just corrected (<see cref="LoopReview"/>).</summary>
        public const string LoopReview = "loop-review";
        /// <summary>Measuring what the user's corrections change (POST /api/learning/eval).</summary>
        public const string LearningEval = "learning-eval";
        /// <summary>Reading bill, renewal and delivery emails (<see cref="MailNotices"/>).</summary>
        public const string MailNotices = "mail-notices";
        /// <summary>The watchtower's daily "what did I miss" pass.</summary>
        public const string InsightReview = "insight-review";
        /// <summary>Checking new mail and texts against what the user asked Delta to keep an eye out for.</summary>
        public const string Watches = "watches";
        /// <summary>The nightly reflection: facts and lessons Delta proposes (<see cref="Reflection"/>).</summary>
        public const string Reflection = "reflection";
        /// <summary>Weekly memory, lesson and specialist-note curation (<see cref="Curation"/>).</summary>
        public const string Curation = "curation";
        /// <summary>Drafting and measuring item-spotting rules (<see cref="SelfTuning"/>).</summary>
        public const string SelfTune = "self-tune";
        /// <summary>Drafting specialist brief refinements from standing notes and insight ratings (<see cref="SpecialistTuner"/>).</summary>
        public const string SpecialistTune = "specialist-tune";
        /// <summary>Weekly synthesis of the living State of Life profile (<see cref="LifeProfile"/>).</summary>
        public const string LifeProfile = "life-profile";
        /// <summary>Reading shipping and delivery emails into packages (<see cref="Packages"/>).</summary>
        public const string Packages = "packages";
        /// <summary>Reading scanned envelopes from Informed Delivery, and photos of pickup slips (vision).</summary>
        public const string MailScans = "mail-scans";
        /// <summary>Learning about the people the user deals with (<see cref="People"/>).</summary>
        public const string People = "people";
        /// <summary>Drafting replies in the user's voice (<see cref="ReplyDrafts"/>).</summary>
        public const string Drafts = "drafts";
        /// <summary>A specialist's daily look or a question to it ("specialist:finance", <see cref="Specialists"/>).</summary>
        public const string Specialist = "specialist";
        /// <summary>Telling whether two open loops are the same task (<see cref="LoopMerge"/>).</summary>
        public const string LoopMerge = "loop-merge";
        /// <summary>Reading what the user saved: meetings, notes, documents, photos (<see cref="Captures"/>).</summary>
        public const string Captures = "captures";
        /// <summary>The phone asking Claude itself because it couldn't reach Delta (reported when it syncs).</summary>
        public const string Phone = "phone";
        /// <summary>Cleaning a question before it goes to a workspace, to what that workspace may receive (<see cref="Delta.Workspaces.WorkspaceIngress"/>).</summary>
        public const string WorkspaceIngress = "workspace-ingress";
        /// <summary>A workspace's own agent answering what Delta asked it.</summary>
        public const string WorkspaceAnswer = "workspace-answer";
        /// <summary>Cleaning a workspace's answer before it goes to Delta.</summary>
        public const string WorkspaceCleaner = "workspace-cleaner";
        /// <summary>Turning text into vectors for search, on the local embedding model (<see cref="MemoryIndex"/>).</summary>
        public const string Embeddings = "embeddings";
    }

    /// <summary>Tokens of that kind counted against its budget that day (cache reads count at a tenth).</summary>
    public long TokensUsed(DateOnly day, UsageKind kind)
    {
        using var db = LocalDb.Open(options);
        return db.UsageByKind.AsNoTracking().FirstOrDefault(u => u.Day == day && u.Kind == kind)?.Counted ?? 0;
    }

    public void AddEpisode(string source, string conversation, string question, string answer, IEnumerable<string> tools,
        long inputTokens, long outputTokens, long cacheReadTokens, long elapsedMs)
    {
        using var db = LocalDb.Open(options);
        db.Episodes.Add(new Episode
        {
            At = DateTimeOffset.Now, Source = source, Conversation = conversation, Question = question, Answer = answer, Tools = [.. tools],
            InputTokens = inputTokens, OutputTokens = outputTokens, CacheReadTokens = cacheReadTokens, ElapsedMs = elapsedMs,
        });
        db.SaveChanges();
    }
}
