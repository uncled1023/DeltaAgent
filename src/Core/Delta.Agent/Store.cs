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

    /// <summary>A Claude call: counts toward the day's totals, its kind's budget, and its job's row.</summary>
    /// <param name="kind">Each kind has its own daily budget.</param>
    /// <param name="job">What the call was for (see <see cref="Jobs"/>), so usage can be broken down.</param>
    public void AddUsage(DateOnly day, long input, long output, long cacheRead, long cacheWrite, UsageKind kind, string job, string model,
        long elapsedMs)
    {
        lock (_gate)
        {
            using var db = LocalDb.Open(options);
            Job(db, day, job, model, input, output, cacheRead, cacheWrite, elapsedMs);
            (db.UsageDays.Find(day) ?? db.UsageDays.Add(new UsageDay { Day = day }).Entity).Add(input, output, cacheRead, cacheWrite);
            (db.UsageByKind.Find(day, kind) ?? db.UsageByKind.Add(new UsageByKind { Day = day, Kind = kind }).Entity).Add(input, output, cacheRead, cacheWrite);
            db.SaveChanges();
        }
    }

    /// <summary>
    /// Per-job row only. Local (Ollama) calls go here alone: they cost no credit, so they never count
    /// toward a budget, but their volume and speed are kept for comparison.
    /// </summary>
    public void AddJobUsage(DateOnly day, string job, string model, long input, long output, long cacheRead, long cacheWrite, long elapsedMs)
    {
        lock (_gate)
        {
            using var db = LocalDb.Open(options);
            Job(db, day, job, model, input, output, cacheRead, cacheWrite, elapsedMs);
            db.SaveChanges();
        }
    }

    private static void Job(LocalDb db, DateOnly day, string job, string model, long input, long output, long cacheRead, long cacheWrite, long elapsedMs)
    {
        var row = db.UsageByJob.Find(day, job, model) ?? db.UsageByJob.Add(new UsageByJob { Day = day, Job = job, Model = model }).Entity;
        row.Add(input, output, cacheRead, cacheWrite);
        row.ElapsedMs += elapsedMs;
    }

    /// <summary>Per-job usage for the last <paramref name="days"/> days (today included), newest first, biggest first.</summary>
    public List<UsageByJob> JobUsageSince(int days)
    {
        var since = DateOnly.FromDateTime(DateTime.Today.AddDays(1 - Math.Max(1, days)));
        using var db = LocalDb.Open(options);
        return [.. db.UsageByJob.AsNoTracking().Where(u => u.Day >= since).AsEnumerable()
            .OrderByDescending(u => u.Day).ThenByDescending(u => u.Counted)];
    }

    /// <summary>Job names for <see cref="AddUsage"/> / <see cref="AddJobUsage"/>.</summary>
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
