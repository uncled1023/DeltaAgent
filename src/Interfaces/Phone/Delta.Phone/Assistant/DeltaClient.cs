using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant.Offline;

namespace Delta.Phone.Assistant;

/// <param name="Cards">Cards shown under a reply ({kind, data}: "package", "draft").</param>
/// <param name="Tools">The tools used for a reply (or what made it: "brief", "nudge"); empty for the user's.</param>
public sealed record ThreadEntry(long Id, DateTimeOffset Time, long TopicId, string Role, string Text, IReadOnlyList<string> Tools, string Source,
    IReadOnlyList<JsonObject>? Cards = null);

public sealed record DeltaModel(string Provider, string Model, string Label);

/// <summary>
/// Something to show Delta with a question. Kind: "image" (Data = base64 JPEG), "pdf" (Data =
/// base64), "text" (Text = a file's text), "screen" (Text = the text on screen; Name = the app).
/// </summary>
public sealed record AskAttachment(string Kind, string? MediaType, string? Data, string? Text, string Name)
{
    public JsonObject ToJson() => new()
    {
        ["kind"] = Kind, ["mediaType"] = MediaType, ["data"] = Data, ["text"] = Text, ["name"] = Name,
    };
}

public sealed record UploadRelation(string Name, string Type);

/// <summary>
/// A notification from Delta's outbox. Message is the plain text (what the watch shows); Lead and Items are the
/// same with its structure kept (an opening line, then one entry per thing), for the phone's notification.
/// </summary>
/// <remarks>
/// Kind "nudge" interrupts (the alerting channel, mirrored to the watch); review, note, alert and wakeword are quiet.
/// Kind "command" isn't a notification: Delta asks the phone to do something (Title is the action, Message its arguments as JSON).
/// </remarks>
/// <param name="Subject">What it's about ("loop:450"), for its buttons.</param>
/// <param name="Actions">Its buttons (Done, Later…, Not a thing...).</param>
public sealed record DeltaEvent(long Id, string Kind, string Title, string Message, string Tag,
    string Lead = "", IReadOnlyList<NoticeItem>? Items = null, DateTimeOffset Created = default, string Subject = "",
    IReadOnlyList<NoticeAction>? Actions = null);

/// <summary>
/// A button on a notification or a review row: Id done, later, notAThing, drop (or review: open the review), on
/// <paramref name="Subject"/> ("loop:450", several joined with commas). Opens: the app opens to finish it (Later: pick when).
/// </summary>
public sealed record NoticeAction(string Id, string Label, string Subject, bool Opens = false);

/// <summary>A row of the evening review: something open, and what can be done about it.</summary>
public sealed record ReviewItem(string Subject, string Title, string Detail, string When, string Category, string Person, string? Link,
    IReadOnlyList<NoticeAction> Actions)
{
    /// <summary>A Sealed workspace's: its sealed card (a ref), which this phone opens if it's approved.</summary>
    public string? Card { get; init; }
}

/// <summary>One thing in a notification: a short title, the specifics, when, and its kind (a brief category: "owe", "schedule"...).</summary>
public sealed record NoticeItem(string Title, string Detail = "", string When = "", string Category = "note");

/// <summary>An open loop: Direction "mine" (the user owes it) or "theirs" (waiting on someone).</summary>
/// <param name="Due">When it's meant to happen (YYYY-MM-DD); with no <paramref name="Deadline"/>, also the latest.</param>
/// <param name="Origins">Where it came from: itself, and any loops merged into it as the same task (Delta's LoopMerge).</param>
/// <param name="Deadline">The latest it can happen: only overdue after this.</param>
public sealed record LoopItem(long Id, string Direction, string Source, string Account, string Person, string What, string? Due,
    DateTimeOffset Since, string Context, string? Link, string? Quote = null, IReadOnlyList<LoopItem>? Origins = null, string? Deadline = null)
{
    /// <summary>Its global id (owner:kind:id); null from an older Delta.</summary>
    public string? Gid { get; init; }

    /// <summary>The workspace it belongs to ("personal", "hgc", "work").</summary>
    public string Workspace { get; init; } = "personal";

    /// <summary>A Sealed workspace's: only its dates are known here ("Something in Work").</summary>
    public bool Sealed { get; init; }

    /// <summary>A Sealed workspace's card (a sealed ref): what and who, which this phone opens if it's approved.</summary>
    public string? Card { get; init; }

    /// <summary>Who does it, where several people share it: either, one, both.</summary>
    public string Doing { get; init; } = "either";

    /// <summary>The same as Delta says it ("For Robin"); null when there's nothing to say.</summary>
    public string? DoingText { get; init; }

    /// <summary>Whether it's still the user's to do; someone else's, or their own part done, is one they wait on.</summary>
    public bool ForMe { get; init; } = true;

    public bool MyPartDone { get; init; }

    /// <summary>From whom at home it's hidden, when it is (<see cref="Workspaces.SharedWith"/>).</summary>
    public JsonNode? Hidden { get; init; }

    /// <summary>The user shared it, so they can take it back.</summary>
    public bool ByMe { get; init; }

    /// <summary>One the user shared from something Delta found: their own, where what it came from is.</summary>
    public string? Original { get; init; }

    /// <summary>Which list it's in: mine or theirs.</summary>
    public string Side => ForMe ? Direction : "theirs";

    /// <summary>What the page keys it by.</summary>
    public string Key => Gid ?? Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>How changes name it (by global id when it has one).</summary>
    public LoopRef Ref => new(Id, Gid);

    /// <summary>The day that matters on <paramref name="today"/>: when, until it passes; then the deadline (it rolls on); else when (overdue).</summary>
    public (DateTime? Day, bool IsDeadline) Next(DateTime today)
    {
        var due = Parse(Due);
        var deadline = Parse(Deadline);
        return due is { } d && d >= today.Date ? (d, false) : deadline is { } x ? (x, true) : (due, false);
    }

    private static DateTime? Parse(string? day) =>
        DateTime.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d.Date : null;
}

/// <summary>
/// A loop Delta closed by itself as not the user's (it learned from a correction, or re-read the email), for the user
/// to look over. Reason: someoneElse, noAsk, wrongDirection, inTheMoment, other; Note: Delta's own explanation.
/// </summary>
public sealed record DeltaClosure(LoopItem Item, string Reason, string? Note);

/// <summary>Something Delta noticed the user does regularly ("You pay CPL on about the 2nd of the month").</summary>
/// <param name="Thin">Delta isn't sure of it: worth asking "is this right?".</param>
/// <param name="Delta">Delta's own (from what it does in chat), apart from the workspace's once Delta has no engine.</param>
public sealed record PatternItem(string Key, string Text, int Support, double Confidence, bool Hidden, bool Thin = false, string? Verdict = null,
    bool Delta = false);

/// <summary>A routine Delta runs for the user; <paramref name="Delta"/>: Delta's own, apart from the workspace's.</summary>
public sealed record RoutineItem(long Id, string Text, bool Delta = false);

/// <summary>Something Delta learned and proposes keeping: a fact (person, preference, default, fact) or a lesson (How I work).</summary>
/// <param name="Why">The evidence, for the user.</param>
/// <param name="Confidence">high, or medium (a guess).</param>
/// <param name="Setting">For a measured change to Delta's own settings (kind tuning): which one.</param>
/// <param name="Gid">A workspace's own suggestion (its reflection's): its global id; null for Delta's.</param>
/// <param name="Workspace">Whose it is.</param>
/// <param name="Card">A Sealed workspace's: its sealed card (the text is in it, opened on the phone).</param>
/// <param name="Value">A question about one of the user's details (kind detail): the answer it proposes, on one line.</param>
public sealed record SuggestionItem(long Id, string Kind, string Text, string Why, string Confidence, string? Setting = null,
    string? Gid = null, string? Workspace = null, string? Card = null, string? Value = null, TierStep? Upgrade = null)
{
    /// <summary>Delta did one kind of thing well a few times in a row, and asks to do it with less asking.</summary>
    public bool IsUpgrade => Kind == "autonomyUpgrade";

    public bool IsDetail => Kind == "detail";

    public bool IsLesson => Kind == "lesson";
    public bool IsTuning => Kind == "tuning";
    public bool IsRoutine => Kind == "routine";

    /// <summary>Shown under How I work (rules and Delta's own settings) rather than About you.</summary>
    public bool IsHowIWork => IsLesson || IsTuning || IsRoutine || IsUpgrade;
}

/// <summary>What may be done with less asking, from which tier to which (<see cref="ActionForm.Tiers"/>).</summary>
public sealed record TierStep(string Title, string From, string To);

/// <summary>Something Delta was sure enough of to keep by itself (only from what the user said or did): it can be undone.</summary>
public sealed record AutoKeptItem(long Id, string Text, string Why, DateTimeOffset Created);

/// <summary>One of the settings Delta tunes about itself, as it is now and how it last changed.</summary>
/// <param name="Tried">What Delta last measured for it: "Dec 15 · not better, kept as it is. …"; empty when nothing.</param>
/// <param name="Changed">"Changed by Delta · Nov 27 · was 7:30 AM · why", or "As it started".</param>
public sealed record TuningItem(string Key, string Name, string Shown, string Changed, bool CanUndo, string? Was, string Tried = "");

/// <summary>A rule Delta follows in every conversation (How I work).</summary>
/// <param name="SuggestionId">The suggestion of Delta's it was kept from, if any (none: the user added it).</param>
/// <param name="SharedFrom">The workspace's suggestion it was kept from (its global id), if any.</param>
public sealed record LessonItem(long Id, string Text, DateTimeOffset Created, long? SuggestionId = null, string? SharedFrom = null);

/// <summary>One contact as read from the phone (see PhoneContacts).</summary>
public sealed record UploadContact(string Id, string Name, List<string> Nicknames, string? Birthday, List<UploadRelation> Relations,
    List<string> Emails, List<string> Phones, string? City, string? Organization, string? Notes, bool IsMe);

/// <summary>A lasting fact in the Notebook's "About you" section (always in Delta's context).</summary>
/// <summary>
/// An "About you" fact. Where it came from: the memory it was kept from (<paramref name="TopicId"/>), the suggestion the user
/// kept (<paramref name="SuggestionId"/>) or the workspace that shared it (<paramref name="SharedFrom"/>); none, the user added it.
/// </summary>
/// <param name="House">For a fact about the house, the workspace that keeps it for everyone it's shared with; null for one about the user.</param>
public sealed record NotebookFact(long Id, string Text, DateTimeOffset Created, bool Pinned, long? TopicId = null, long? SuggestionId = null,
    string? SharedFrom = null, string? House = null);

/// <summary>A finished topic Delta filed away as a memory.</summary>
/// <param name="Category">What it was about (schedule, travel, weather…), for its icon.</param>
public sealed record NotebookMemory(long Id, DateTimeOffset Started, string Title, string Summary,
    IReadOnlyList<string> Facts, IReadOnlyList<string> OpenItems, string? Category = null);

/// <summary>One message. Sender null + FromMe = the user. Address = the sender's phone number (SMS/MMS).</summary>
public sealed record TextIn(string? Sender, bool FromMe, string Text, DateTimeOffset Time, string? Address = null)
{
    public JsonObject ToJson() => new()
    {
        ["sender"] = Sender, ["fromMe"] = FromMe, ["text"] = Text, ["time"] = Time.ToString("o"), ["address"] = Address,
    };

    public static TextIn FromJson(JsonNode? n) => new((string?)n?["sender"], (bool?)n?["fromMe"] ?? false, (string?)n?["text"] ?? "",
        DateTimeOffset.TryParse((string?)n?["time"], out var t) ? t : DateTimeOffset.Now, (string?)n?["address"]);
}

/// <summary>
/// New messages from one conversation, or one voicemail transcript (Kind "voicemail").
/// Participants = the other people's phone numbers when known (lets Delta reconcile threads).
/// </summary>
public sealed record TextBatch(string App, string Conversation, bool IsGroup, string Kind, List<TextIn> Messages,
    List<string>? Participants = null)
{
    public JsonObject ToJson()
    {
        var messages = new JsonArray();
        foreach (var m in Messages)
        {
            messages.Add(m.ToJson());
        }
        var participants = new JsonArray();
        foreach (var p in Participants ?? [])
        {
            participants.Add(p);
        }
        return new JsonObject
        {
            ["app"] = App, ["conversation"] = Conversation, ["isGroup"] = IsGroup, ["kind"] = Kind,
            ["messages"] = messages, ["participants"] = participants,
        };
    }

    public static TextBatch FromJson(JsonNode? n) => new((string?)n?["app"] ?? "", (string?)n?["conversation"] ?? "",
        (bool?)n?["isGroup"] ?? false, (string?)n?["kind"] ?? "text",
        (n?["messages"] as JsonArray ?? []).Select(TextIn.FromJson).ToList(),
        (n?["participants"] as JsonArray ?? []).Select(p => (string?)p ?? "").Where(p => p.Length > 0).ToList());
}

/// <summary>A store the phone watches with a geofence.</summary>
public sealed record StoreFence(long Id, string Name, string Kind, double Lat, double Lon, int Radius);

/// <param name="EndedTopics">Topics Delta has filed away (the rest is the open one).</param>
/// <param name="UserName">The user's name, for the greeting.</param>
/// <param name="Turns">Questions without an answer: being written now, or cut off just now.</param>
/// <param name="TopicIdleHours">After this long without messages, the next message starts a new topic.</param>
public sealed record DeltaThreadPage(IReadOnlyList<ThreadEntry> Messages, IReadOnlyDictionary<long, string?> TopicTitles,
    IReadOnlySet<long> EndedTopics, string UserName, double TopicIdleHours, IReadOnlyList<OpenTurn> Turns);

/// <summary>A question Delta has no answer to yet. Status: running, failed or interrupted (Delta was restarted).</summary>
public sealed record OpenTurn(long Id, DateTimeOffset Created, string Text, string Status, string? Error);

public sealed record AssistantReply(
    string Text,
    string ResponseType,
    string? ErrorCode,
    string? ConversationId,
    bool ContinueConversation,
    string AgentId,
    TimeSpan Elapsed)
{
    /// <summary>Tools Delta used for this reply (empty for Home Assistant's built-in commands).</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>Cards to show under the reply ({kind, data}: "package" cards, "draft" replies).</summary>
    public IReadOnlyList<JsonObject> Cards { get; init; } = [];
}

/// <summary>This phone as Delta knows it (from pairing).</summary>
public sealed record DeltaDevice(long Id, string Name, string Kind, DateTimeOffset Paired);

/// <summary>This phone isn't paired with Delta (never was, or Delta no longer knows it).</summary>
public sealed class NotPairedException(string message) : InvalidOperationException(message);

/// <summary>
/// Talks to Delta, the personal agent service on the home server. There is one
/// continuous conversation, kept by Delta, shared by the app and the watch.
/// Delta is the only thing the phone talks to: it holds the credentials for Home
/// Assistant and every other service. The phone authenticates with its own device
/// token, from pairing (<see cref="PairAsync"/>).
/// </summary>
public sealed partial class DeltaClient
{
    // Fail fast when Delta isn't reachable (e.g. away from home) so callers
    // can fall back quickly.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(3) })
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    // For questions: a connection of their own each time (TurnFollower says why).
    private static readonly HttpClient Asking = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(3), PooledConnectionLifetime = TimeSpan.Zero,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,  // TurnFollower knows when a connection is dead
    };

    private readonly AssistantSettings _settings;
    private readonly TurnFollower _turns;

    public DeltaClient(AssistantSettings settings)
    {
        _settings = settings;
        _turns = new TurnFollower(Asking, Bases, RequireTokenAsync, address =>
        {
            _lastGood = address;
            MarkReachable(true);
        }, () => MarkReachable(false));
        Offline = new OfflineStore(Path.Combine(FileSystem.AppDataDirectory, "offline"));
        OfflineLog.FilePath = Path.Combine(FileSystem.AppDataDirectory, "offline", "log.txt");
    }

    /// <summary>Adds a message to the conversation and returns Delta's reply (the watch, a notification's Reply).</summary>
    public Task<AssistantReply> AskAsync(string text, string source = "watch", CancellationToken ct = default,
        IReadOnlyList<AskAttachment>? attachments = null) => AskStreamingAsync(text, source, null, ct, attachments);

    /// <summary>
    /// Asks Delta. The reply streams in: <paramref name="onEvent"/> gets ("text", piece), ("tool", name) and ("reset", "") as
    /// Delta works, ("turn", id) once Delta has the question (for <see cref="StopAsync"/>), and ("lost", "") and ("back", "")
    /// when the connection drops. Returns the final reply. Only a question that never reached Delta is answered on the phone;
    /// one that did is Delta's to answer (<see cref="AnswerPendingException"/> when it can't be heard from here).
    /// </summary>
    public async Task<AssistantReply> AskStreamingAsync(string text, string source, Action<string, string>? onEvent, CancellationToken ct = default,
        IReadOnlyList<AskAttachment>? attachments = null)
    {
        if (RecentlyUnreachable && LocalAssistant is { } offline)
        {
            return await offline.AskAsync(text, source, onEvent, attachments, ct);
        }
        await FlushBeforeAskAsync(ct);
        var body = new JsonObject { ["text"] = text, ["source"] = source };
        if (attachments is { Count: > 0 })
        {
            body["attachments"] = new JsonArray([.. attachments.Select(a => (JsonNode)a.ToJson())]);
        }
        try
        {
            return await AnswerAsync(() => _turns.AskAsync(body, onEvent ?? Ignore, ct));
        }
        catch (Exception ex) when (IsUnreachable(ex, ct) && LocalAssistant is { } local)
        {
            MarkReachable(false);
            return await local.AskAsync(text, source, onEvent, attachments, ct);
        }
    }

    /// <summary>The answer to a question Delta is already working on (<see cref="DeltaThreadPage.Turns"/>), from its start.</summary>
    public Task<AssistantReply> FollowAsync(long turn, Action<string, string> onEvent, CancellationToken ct = default) =>
        AnswerAsync(() => _turns.FollowAsync(turn, onEvent, ct));

    /// <summary>Delta stops answering this one. Only this ends an answer early: leaving the screen doesn't.</summary>
    public async Task StopAsync(string turn, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Post, $"/api/turns/{turn}/stop", null, ct);

    private static void Ignore(string kind, string value)
    {
    }

    private async Task<AssistantReply> AnswerAsync(Func<Task<JsonObject>> ask)
    {
        if (ForceOffline)
        {
            throw new HttpRequestException("Offline (test mode in Settings).");
        }
        var started = DateTime.UtcNow;
        JsonObject data;
        try
        {
            data = await ask();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            throw NotRecognised();
        }
        return new AssistantReply(((string?)data["reply"])?.Trim() ?? "", "delta", null, ((long?)data["topicId"])?.ToString(), false, "delta",
            DateTime.UtcNow - started)
        {
            Tools = (data["tools"] as JsonArray)?.Select(t => (string?)t ?? "").Where(t => t.Length > 0).ToList() ?? [],
            Cards = Cards(data["cards"]),
        };
    }

    /// <summary>A reply's cards as sent ({kind, data}), detached so the views can keep them.</summary>
    private static List<JsonObject> Cards(JsonNode? node) =>
        [.. (node as JsonArray ?? []).OfType<JsonObject>().Select(c => (JsonObject)c.DeepClone())];

    /// <summary>The latest <paramref name="limit"/> messages, oldest first, with topic titles.</summary>
    public async Task<DeltaThreadPage> GetThreadAsync(int limit = 100, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, $"/api/thread?limit={limit}", null, ct);
        var messages = (json?["messages"] as JsonArray ?? []).Select(m => new ThreadEntry(
            (long?)m?["id"] ?? 0,
            DateTimeOffset.TryParse((string?)m?["time"], out var t) ? t : DateTimeOffset.MinValue,
            (long?)m?["topicId"] ?? 0,
            (string?)m?["role"] ?? "",
            (string?)m?["text"] ?? "",
            Strings(m?["tools"]),
            (string?)m?["source"] ?? "",
            Cards(m?["cards"]))).ToList();
        var topics = json?["topics"] as JsonArray ?? [];
        var titles = topics.ToDictionary(t => (long?)t?["id"] ?? 0, t => (string?)t?["title"]);
        var ended = topics.Where(t => (string?)t?["ended"] is { Length: > 0 }).Select(t => (long?)t?["id"] ?? 0).ToHashSet();
        // From the phone's saved copy they're old news: only Delta knows what it's answering now.
        var turns = LastSavedAt is not null ? [] : (json?["turns"] as JsonArray ?? []).Select(t => new OpenTurn((long?)t?["id"] ?? 0,
            DateTimeOffset.TryParse((string?)t?["created"], out var at) ? at : DateTimeOffset.Now,
            (string?)t?["text"] ?? "", (string?)t?["status"] ?? "", (string?)t?["error"])).ToList();
        return new DeltaThreadPage(messages, titles, ended, (string?)json?["name"] ?? "", (double?)json?["topicIdleHours"] ?? 2, turns);
    }

    /// <summary>The models Delta can use (Claude + local Ollama models) and the current one.</summary>
    public async Task<(DeltaModel Current, IReadOnlyList<DeltaModel> Models)> GetModelsAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, "/api/models", null, ct);
        var models = (json?["models"] as JsonArray ?? []).Select(ToModel).ToList();
        return (ToModel(json?["current"]), models);
    }

    /// <summary>Switches the model Delta uses (takes effect on the next message, persists on Delta).</summary>
    public async Task<DeltaModel> SetModelAsync(DeltaModel model, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, "/api/model",
            new JsonObject { ["provider"] = model.Provider, ["model"] = model.Model }, ct);
        return ToModel(json?["current"]);
    }

    private static DeltaModel ToModel(JsonNode? n) =>
        new((string?)n?["provider"] ?? "", (string?)n?["model"] ?? "", (string?)n?["label"] ?? (string?)n?["model"] ?? "");

    // ---- Notifications from Delta (long poll) --------------------------------

    /// <summary>Waits (up to ~50 s on Delta's side) for notifications after <paramref name="afterId"/>.</summary>
    public async Task<(IReadOnlyList<DeltaEvent> Items, long LastId)> GetEventsAsync(long afterId, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, $"/api/events?after={afterId}", null, ct);
        var items = (json?["items"] as JsonArray ?? []).Select(i => new DeltaEvent(
            (long?)i?["id"] ?? 0, (string?)i?["kind"] ?? "", (string?)i?["title"] ?? "Delta", (string?)i?["message"] ?? "",
            (string?)i?["tag"] ?? "", (string?)i?["lead"] ?? "", NoticeItems(i?["items"]),
            DateTimeOffset.TryParse((string?)i?["created"], out var created) ? created : DateTimeOffset.Now,
            (string?)i?["subject"] ?? "", NoticeActions(i?["actions"]))).ToList();
        return (items, (long?)json?["lastId"] ?? afterId);
    }

    private static List<NoticeAction> NoticeActions(JsonNode? actions) => (actions as JsonArray ?? [])
        .Select(a => new NoticeAction((string?)a?["id"] ?? "", (string?)a?["label"] ?? "", (string?)a?["subject"] ?? "", (bool?)a?["opens"] ?? false))
        .Where(a => a.Id.Length > 0 && a.Label.Length > 0).ToList();

    /// <summary>
    /// Does a button's action: done, later (with <paramref name="until"/>, a local day and time), notAThing or drop, on a
    /// subject. <paramref name="eventId"/>: the notification it was on, if any. <paramref name="via"/>: notification, review.
    /// </summary>
    public Task ActAsync(string subject, string action, DateTime? until = null, long eventId = 0, string via = "app", CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/act", new JsonObject
        {
            ["subject"] = subject, ["action"] = action,
            ["until"] = until?.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            ["event"] = eventId > 0 ? eventId : null, ["via"] = via,
        }, ct);

    /// <summary>The evening review: the evening's line and what's worth a look, each with its buttons.</summary>
    public async Task<(string Blurb, List<ReviewItem> Items)> GetReviewAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, "/api/review", null, ct);
        var items = (json?["items"] as JsonArray ?? []).OfType<JsonObject>().Select(i => new ReviewItem(
            (string?)i["subject"] ?? "", (string?)i["title"] ?? "", (string?)i["detail"] ?? "", (string?)i["when"] ?? "",
            (string?)i["category"] ?? "note", (string?)i["person"] ?? "", (string?)i["link"], NoticeActions(i["actions"]))
            {
                Card = (string?)i["card"],
            }).ToList();
        return ((string?)json?["blurb"] ?? "", items);
    }

    /// <summary>Tells Delta what the phone did with its command (it's waiting, to confirm to the user or fall back).</summary>
    public Task AnswerCommandAsync(long id, bool ok, string text, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/commands/{id}", new JsonObject { ["ok"] = ok, ["text"] = text }, ct);

    private static List<NoticeItem> NoticeItems(JsonNode? items) => (items as JsonArray ?? [])
        .Select(n => new NoticeItem((string?)n?["title"] ?? "", (string?)n?["detail"] ?? "", (string?)n?["when"] ?? "",
            (string?)n?["category"] ?? "note"))
        .Where(n => n.Title.Length > 0).ToList();

    /// <summary>
    /// The Today screen's data (see Delta's TodaySummary): parts may be null if a source is down.
    /// With the phone's location, the weather is for where you are.
    /// </summary>
    public async Task<JsonObject> GetTodayAsync((double Lat, double Lon, string? Place)? at = null, CancellationToken ct = default)
    {
        var query = at is { } p
            ? FormattableString.Invariant($"?lat={p.Lat:0.######}&lon={p.Lon:0.######}") + (p.Place is { Length: > 0 } place ? "&place=" + Uri.EscapeDataString(place) : "")
            : "";
        return await SendAsync(HttpMethod.Get, "/api/today" + query, null, ct) as JsonObject ?? [];
    }

    /// <summary>Tells Delta where the phone is (the background location reporter).</summary>
    public Task ReportLocationAsync(double lat, double lon, string? place, double? accuracy, double? altitude, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/location", new JsonObject
        {
            ["lat"] = lat, ["lon"] = lon, ["place"] = place, ["accuracy"] = accuracy, ["altitude"] = altitude,
        }, ct);

    // ---- Trips (bookings from confirmation emails) --------------------------------

    /// <summary>The Trips tab: trips (destination, dates, weather there, top heads-up, bookings) and plans.</summary>
    public async Task<JsonObject> GetTripsAsync(CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, "/api/trips", null, ct) as JsonObject ?? [];

    /// <summary>When the morning brief and evening wrap-up go out (24-hour "HH:mm").</summary>
    public async Task<(TimeSpan Morning, TimeSpan Evening)> GetBriefTimesAsync(CancellationToken ct = default) =>
        BriefTimes(await SendAsync(HttpMethod.Get, "/api/briefs/times", null, ct));

    /// <summary>Changes one or both brief times; returns what's set now.</summary>
    public async Task<(TimeSpan Morning, TimeSpan Evening)> SetBriefTimesAsync(TimeSpan? morning, TimeSpan? evening, CancellationToken ct = default) =>
        BriefTimes(await SendAsync(HttpMethod.Post, "/api/briefs/times", new JsonObject
        {
            ["morning"] = morning?.ToString(@"hh\:mm"),
            ["evening"] = evening?.ToString(@"hh\:mm"),
        }, ct));

    private static (TimeSpan, TimeSpan) BriefTimes(JsonNode? node) =>
        (TimeSpan.TryParse((string?)node?["morning"], out var m) ? m : new TimeSpan(7, 0, 0),
         TimeSpan.TryParse((string?)node?["evening"], out var e) ? e : new TimeSpan(20, 0, 0));

    /// <summary>What's coming by day: calendar, appointments and plans from any source, trip bookings.</summary>
    /// <param name="days">At least this many days.</param>
    /// <param name="items">And on (up to 90 days) until there are this many things.</param>
    public async Task<JsonObject> GetScheduleAsync(int days, int items, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, $"/api/schedule?days={days}&items={items}", null, ct) as JsonObject ?? [];

    /// <summary>A trip's page: Delta's take, weather by day, the schedule with travel times.</summary>
    public async Task<JsonObject?> GetTripAsync(string key, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, $"/api/trips/{Uri.EscapeDataString(key)}", null, ct) as JsonObject;

    /// <summary>A booking's page: details, distances, a flight's status and live position.</summary>
    /// <param name="key">A booking's key: Delta's own booking's number, or another workspace's global id.</param>
    public async Task<JsonObject?> GetBookingAsync(string key, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, $"/api/bookings/{Uri.EscapeDataString(key)}", null, ct) as JsonObject;

    /// <summary>
    /// A booking's key from a trip's booking ("key", "id") or a schedule row ("bookingKey", "bookingId"); null when there's none
    /// to open (a calendar event), or it's a Sealed workspace's (only its times are known: "Work flight").
    /// </summary>
    public static string? BookingKey(JsonObject item)
    {
        if ((bool?)item["sealed"] == true)
        {
            return null;
        }
        if (((string?)item["key"] ?? (string?)item["bookingKey"]) is { Length: > 0 } key)
        {
            return key;
        }
        return ((long?)item["id"] ?? (long?)item["bookingId"]) is { } id && id > 0 ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    /// <summary>An airline or travel app's notification (gate change, delay, boarding), for flight status.</summary>
    public Task SendFlightNotificationAsync(string app, string title, string text, DateTimeOffset time, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/flights/notification",
            new JsonObject { ["app"] = app, ["title"] = title, ["text"] = text, ["time"] = time.ToString("o") }, ct);

    // ---- Person reminders ("next time I talk to…") -------------------------------

    /// <summary>A call with this number is happening: who it is and their pending reminders.</summary>
    public async Task<(string? Person, IReadOnlyList<NoticeItem> Reminders)> PresenceAsync(string number, string channel, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, "/api/presence", new JsonObject { ["number"] = number, ["channel"] = channel }, ct);
        var reminders = (json?["reminders"] as JsonArray ?? [])
            .Select(r => new NoticeItem((string?)r?["what"] ?? "", When: (string?)r?["when"] ?? "", Category: (string?)r?["category"] ?? "owe"))
            .Where(r => r.Title.Length > 0).ToList();
        return ((string?)json?["person"], reminders);
    }

    // ---- Texts and voicemail (from notifications) ------------------------------

    public Task SendTextsAsync(TextBatch batch, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/texts", batch.ToJson(), ct);

    // ---- Places (store geofences for location nudges) -------------------------

    /// <summary>
    /// The stores nearest to (lat, lon) to watch, and how far the phone can move before asking
    /// again. Loading = Delta is still fetching this area; ask again in a few minutes.
    /// </summary>
    public async Task<(IReadOnlyList<StoreFence> Fences, int RefreshMeters, bool Loading)> GetFencesAsync(
        double lat, double lon, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, FormattableString.Invariant($"/api/places/fences?lat={lat:0.######}&lon={lon:0.######}"), null, ct);
        var fences = (json?["fences"] as JsonArray ?? []).Select(f => new StoreFence(
            (long?)f?["id"] ?? 0, (string?)f?["name"] ?? "", (string?)f?["kind"] ?? "",
            (double?)f?["lat"] ?? 0, (double?)f?["lon"] ?? 0, (int?)f?["radius"] ?? 100)).ToList();
        return (fences, (int?)json?["refreshMeters"] ?? 5000, (bool?)json?["loading"] ?? false);
    }

    /// <summary>Tells Delta the phone has been at this store for a couple of minutes (it may notify).</summary>
    public Task ArriveAsync(long placeId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/places/{placeId}/arrive", new JsonObject(), ct);

    // ---- Open loops (things the user owes / is waiting on) -----------------

    public async Task<IReadOnlyList<LoopItem>> GetLoopsAsync(CancellationToken ct = default) =>
        ReadLoops(await SendAsync(HttpMethod.Get, "/api/loops", null, ct));

    /// <summary>Every pattern found, most regular first: Delta's own (once it has no engine), then the chosen workspace's.</summary>
    public async Task<IReadOnlyList<PatternItem>> GetPatternsAsync(CancellationToken ct = default)
    {
        static IEnumerable<PatternItem> Read(JsonNode? body, bool delta) => (body as JsonArray ?? [])
            .Select(p => new PatternItem((string?)p?["key"] ?? "", (string?)p?["text"] ?? "", (int?)p?["support"] ?? 0,
                (double?)p?["confidence"] ?? 0, (bool?)p?["hidden"] ?? false, (bool?)p?["thin"] ?? false, (string?)p?["verdict"], delta))
            .Where(p => p.Key.Length > 0);
        var own = Read(await SendAsync(HttpMethod.Get, "/api/delta/patterns", null, ct), true);
        return [.. own, .. Read(await SendAsync(HttpMethod.Get, await EngineAsync("/api/patterns", ct), null, ct), false)];
    }

    /// <summary>Delta's own habits' page, or the chosen workspace's.</summary>
    private async Task<string> HabitsAsync(string path, bool delta, CancellationToken ct) =>
        delta ? $"/api/delta{path}" : await EngineAsync($"/api{path}", ct);

    /// <summary>The user's answer to "is this right?" for a pattern Delta isn't sure of.</summary>
    public async Task PatternVerdictAsync(string key, bool right, bool delta = false, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Post, await HabitsAsync("/patterns/verdict", delta, ct), new JsonObject { ["key"] = key, ["right"] = right }, ct);

    /// <summary>Routines Delta runs for the user ("Every weekday at 6:30 AM: alarm"): Delta's own, then the chosen workspace's.</summary>
    public async Task<IReadOnlyList<RoutineItem>> GetRoutinesAsync(CancellationToken ct = default)
    {
        static IEnumerable<RoutineItem> Read(JsonNode? body, bool delta) => (body as JsonArray ?? [])
            .Select(r => new RoutineItem((long?)r?["id"] ?? 0, (string?)r?["text"] ?? "", delta)).Where(r => r.Id > 0);
        var own = Read(await SendAsync(HttpMethod.Get, "/api/delta/routines", null, ct), true);
        return [.. own, .. Read(await SendAsync(HttpMethod.Get, await EngineAsync("/api/routines", ct), null, ct), false)];
    }

    public async Task RemoveRoutineAsync(long id, bool delta = false, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Delete, await HabitsAsync($"/routines/{id}", delta, ct), null, ct);

    /// <summary>Hides a pattern (Delta won't mention it, but still uses it as a baseline) or shows it again.</summary>
    public async Task HidePatternAsync(string key, bool hidden, bool delta = false, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Post, await HabitsAsync("/patterns/hide", delta, ct), new JsonObject { ["key"] = key, ["hidden"] = hidden }, ct);

    /// <summary>
    /// What Delta learned on its own and is waiting for the user to keep or turn down: its own suggestions, then each workspace's
    /// own reflection's (a Sealed one's text in its card). And what it kept by itself this week.
    /// </summary>
    public async Task<(IReadOnlyList<SuggestionItem> Waiting, IReadOnlyList<AutoKeptItem> AutoKept)> GetSuggestionsAsync(CancellationToken ct = default)
    {
        var body = await SendAsync(HttpMethod.Get, "/api/suggestions", null, ct);
        var own = (body?["pending"] as JsonArray ?? [])
            .Select(s => new SuggestionItem((long?)s?["id"] ?? 0, (string?)s?["kind"] ?? "fact", (string?)s?["text"] ?? "", (string?)s?["why"] ?? "",
                (string?)s?["confidence"] ?? "medium", (string?)s?["setting"], Value: (string?)s?["line"],
                Upgrade: s?["upgrade"] is JsonObject u ? new TierStep((string?)u["title"] ?? "", (string?)u["fromTier"] ?? "", (string?)u["toTier"] ?? "") : null))
            .Where(s => s.Id > 0 && s.Text.Length > 0);
        var elsewhere = (body?["elsewhere"] as JsonArray ?? [])
            .Select(s => new SuggestionItem(0, (string?)s?["kind"] ?? "fact", (string?)s?["text"] ?? "", (string?)s?["why"] ?? "",
                (bool?)s?["guess"] == false ? "high" : "medium", null, (string?)s?["gid"], (string?)s?["workspace"], (string?)s?["card"]))
            .Where(s => s.Gid is { Length: > 0 } && (s.Text.Length > 0 || s.Card is not null));
        var kept = (body?["autoKept"] as JsonArray ?? [])
            .Select(s => new AutoKeptItem((long?)s?["id"] ?? 0, (string?)s?["text"] ?? "", (string?)s?["why"] ?? "", ActionForm.Time(s?["created"]) ?? DateTimeOffset.MinValue))
            .Where(s => s.Id > 0);
        return ([.. own, .. elsewhere], [.. kept]);
    }

    /// <summary>Takes back something Delta kept by itself; it isn't suggested again.</summary>
    public Task UndoAutoKeptAsync(long id, CancellationToken ct = default) => SendAsync(HttpMethod.Post, $"/api/suggestions/{id}/undo", null, ct);

    /// <summary>Goes over Delta's own settings now; what it looked at, a line each.</summary>
    public async Task<IReadOnlyList<string>> RunTuningAsync(CancellationToken ct = default) =>
        [.. (await SendAsync(HttpMethod.Post, "/api/tuning/run", null, ct) as JsonArray ?? []).Select(l => (string?)l ?? "").Where(l => l.Length > 0)];

    /// <summary>Keeps a workspace's suggestion there (in <paramref name="text"/>'s words, if given) or turns it down.</summary>
    public Task AnswerWorkspaceSuggestionAsync(string gid, bool keep, string? text = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/items/{Uri.EscapeDataString(gid)}/{(keep ? "keep" : "turn-down")}",
            keep && text is not null ? new JsonObject { ["text"] = text } : null, ct);

    /// <summary>Keeps a workspace's suggestion there and in Delta's own (How I work or About you), for every workspace.</summary>
    public Task ShareSuggestionAsync(string gid, string text, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/suggestions/share", new JsonObject { ["gid"] = gid, ["text"] = text }, ct);

    /// <summary>Keeps a suggestion (in <paramref name="text"/>'s words, if given) or turns it down for good.</summary>
    public Task AnswerSuggestionAsync(long id, bool keep, string? text = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/suggestions/{id}", new JsonObject { ["answer"] = keep ? "keep" : "turnDown", ["text"] = text }, ct);

    /// <summary>How I work: the rules Delta follows in every conversation (needs Delta).</summary>
    public async Task<IReadOnlyList<LessonItem>> GetLessonsAsync(CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Get, "/api/lessons", null, ct) as JsonArray ?? [])
            .Select(l => new LessonItem((long?)l?["id"] ?? 0, (string?)l?["text"] ?? "",
                DateTimeOffset.TryParse((string?)l?["created"], out var at) ? at : DateTimeOffset.MinValue, (long?)l?["suggestionId"], (string?)l?["sharedFrom"]))
            .Where(l => l.Id > 0).ToList();

    public Task AddLessonAsync(string text, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/lessons", new JsonObject { ["text"] = text }, ct);

    public Task UpdateLessonAsync(long id, string text, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"/api/lessons/{id}", new JsonObject { ["text"] = text }, ct);

    public Task DeleteLessonAsync(long id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"/api/lessons/{id}", null, ct);

    /// <summary>What the user pays regularly: subscriptions, bills and payments, with monthly totals.</summary>
    public async Task<JsonObject?> GetSpendingAsync(CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, await EngineAsync("/api/spending", ct), null, ct) as JsonObject;

    /// <summary>What Delta noticed, of some kinds only ("money,budget,cashPlan"), best first.</summary>
    public async Task<JsonArray> GetInsightsAsync(string kinds, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, $"/api/insights?kinds={Uri.EscapeDataString(kinds)}", null, ct) as JsonArray ?? [];

    /// <summary>
    /// A correction or adjustment to a specialist's finding: kept for that specialist, which looks again now. By its global id
    /// (<paramref name="gid"/>), so whoever has it takes it: /api/insights/{id} is an engine page, which goes to the default
    /// workspace once Delta runs no engine, where Delta's own finding's number means nothing. Returns the specialist's title
    /// when Delta says it.
    /// </summary>
    public async Task<string?> CorrectInsightAsync(long id, string? gid, string text, CancellationToken ct = default)
    {
        var body = new JsonObject { ["text"] = text };
        if (gid is { Length: > 0 })
        {
            await SendAsync(HttpMethod.Post, $"/api/items/{Uri.EscapeDataString(gid)}/note", body, ct);
            return null;
        }
        return (string?)(await SendAsync(HttpMethod.Post, $"/api/insights/{id}/correct", body, ct))?["specialist"];
    }

    /// <summary>
    /// Saves a card as the user set it (replacing its terms): card, accountId, apr, paidInFull, dueDay, promoApr, promoEnds, promoKind,
    /// promoBalance.
    /// </summary>
    public async Task SetCardAsync(JsonObject card, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Put, await EngineAsync("/api/cards", ct), card, ct);

    /// <summary>Forgets a card, by its Monarch account or the name it's saved under.</summary>
    public async Task DeleteCardAsync(string card, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Delete, await EngineAsync($"/api/cards/{Uri.EscapeDataString(card)}", ct), null, ct);

    /// <summary>
    /// A notice's own chat: the notice ({title, detail, when, from, status}) and what's been said about it ({role, text, tools,
    /// time}). <paramref name="notice"/> is its global id (any workspace's), or the number of one of Delta's own.
    /// </summary>
    public async Task<JsonObject?> GetNoticeTalkAsync(string notice, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, long.TryParse(notice, out var id) ? $"/api/insights/{id}/talk" : $"/api/notices/{Uri.EscapeDataString(notice)}/talk",
            null, ct) as JsonObject;

    /// <summary>
    /// Says something in a notice's own chat, streamed like <see cref="AskStreamingAsync"/>. It's a thread of its own on Delta,
    /// never the main conversation; it needs Delta (the phone can't act on a notice offline).
    /// </summary>
    public Task<AssistantReply> AskAboutNoticeAsync(string notice, string text, Action<string, string> onEvent, CancellationToken ct = default) =>
        AnswerAsync(() => _turns.AskAsync(long.TryParse(notice, out var id)
            ? new JsonObject { ["text"] = text, ["source"] = "app", ["notice"] = id }
            : new JsonObject { ["text"] = text, ["source"] = "app", ["noticeGid"] = notice }, onEvent, ct));

    /// <summary>What the user shares of their accounts at home, and what they could (Delta's MoneyShares); null from an older Delta, or offline.</summary>
    public async Task<JsonObject?> GetMoneySharesAsync(CancellationToken ct = default)
    {
        try
        {
            return await SendLiveAsync(HttpMethod.Get, "/api/money-shares", null, ct) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>All that's shared from one workspace from now on. True: it's still on its way.</summary>
    public async Task<bool> ShareMoneyAsync(string workspace, IEnumerable<string> accounts, bool budget, CancellationToken ct = default) =>
        (bool?)(await SendLiveAsync(HttpMethod.Put, "/api/money-shares", new JsonObject
        {
            ["workspace"] = workspace, ["accounts"] = new JsonArray([.. accounts.Select(a => (JsonNode)a)]), ["budget"] = budget,
        }, ct))?["moving"] == true;

    /// <summary>What the user shares of their own calendars at home, and what they could (Delta's CalendarShares); null from an older Delta, or offline.</summary>
    public async Task<JsonObject?> GetCalendarSharesAsync(CancellationToken ct = default)
    {
        try
        {
            return await SendLiveAsync(HttpMethod.Get, "/api/calendar-shares", null, ct) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>All that's shared from one workspace from now on (<see cref="CalendarSharing.Request"/>). True: it's still on its way.</summary>
    public async Task<bool> ShareCalendarsAsync(JsonObject request, CancellationToken ct = default) =>
        (bool?)(await SendLiveAsync(HttpMethod.Put, "/api/calendar-shares", request, ct))?["moving"] == true;

    /// <summary>Who sees a trip (its key) or a plan (its booking's) of the user's own, and who could; null from an older Delta, offline, or when it isn't theirs to share.</summary>
    public async Task<JsonObject?> GetTripShareAsync(string key, CancellationToken ct = default)
    {
        try
        {
            return await SendLiveAsync(HttpMethod.Get, $"/api/trip-shares/{Uri.EscapeDataString(key)}", null, ct) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Who sees it from now on (<see cref="TripSharing.Request"/>). True: it's still on its way.</summary>
    public async Task<bool> ShareTripAsync(string key, JsonObject request, CancellationToken ct = default) =>
        (bool?)(await SendLiveAsync(HttpMethod.Put, $"/api/trip-shares/{Uri.EscapeDataString(key)}", request, ct))?["moving"] == true;

    /// <summary>
    /// Who sees one of the user's own packages (its global id), or all of them (null), and who could; null from an older Delta,
    /// offline, or when it isn't theirs to share.
    /// </summary>
    public async Task<JsonObject?> GetDeliveryShareAsync(string? gid, CancellationToken ct = default)
    {
        try
        {
            return await SendLiveAsync(HttpMethod.Get, DeliverySharing.Page(gid), null, ct) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Who sees it from now on (<see cref="DeliverySharing.Request"/>). True: it's still on its way.</summary>
    public async Task<bool> ShareDeliveryAsync(string? gid, JsonObject request, CancellationToken ct = default) =>
        (bool?)(await SendLiveAsync(HttpMethod.Put, DeliverySharing.Page(gid), request, ct))?["moving"] == true;

    /// <summary>
    /// Who sees one of the user's people (their global id), or all of them with who each is shared with (null); null from an older
    /// Delta, offline, or when they aren't the user's to share.
    /// </summary>
    public async Task<JsonObject?> GetPersonShareAsync(string? gid, CancellationToken ct = default)
    {
        try
        {
            return await SendLiveAsync(HttpMethod.Get, PersonSharing.Page(gid), null, ct) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Who sees them from now on (<see cref="PersonSharing.Request"/>, or for several <see cref="PersonSharing.Changes"/>). True: it's still on its way.</summary>
    public async Task<bool> SharePeopleAsync(string? gid, JsonObject request, CancellationToken ct = default) =>
        (bool?)(await SendLiveAsync(HttpMethod.Put, PersonSharing.Page(gid), request, ct))?["moving"] == true;

    /// <summary>This month's budget in the chosen workspace; none from an older one.</summary>
    public async Task<JsonArray> GetBudgetAsync(CancellationToken ct = default)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, await EngineAsync("/api/budget", ct), null, ct) as JsonArray ?? [];
        }
        catch (HttpRequestException)
        {
            return [];
        }
    }

    /// <summary>The latest transactions of the chosen workspace's accounts, or those that match some words; null from an older one.</summary>
    public async Task<JsonObject?> GetTransactionsAsync(string? search = null, CancellationToken ct = default)
    {
        try
        {
            var path = "/api/transactions" + (search is { Length: > 0 } ? $"?search={Uri.EscapeDataString(search)}" : "");
            return await SendAsync(HttpMethod.Get, await EngineAsync(path, ct), null, ct) as JsonObject;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>The cash plan (what's free for the cards, what stays for what's coming); null until Monarch is connected.</summary>
    public async Task<JsonObject?> GetCashPlanAsync(CancellationToken ct = default)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, await EngineAsync("/api/cashplan", ct), null, ct) as JsonObject;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Everyone Delta has learned something about, and the facts it noticed that wait for the user's OK.</summary>
    public async Task<JsonObject?> GetPeopleAsync(CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, "/api/people", null, ct) as JsonObject;

    /// <summary>
    /// One person, as <paramref name="workspace"/> knows them (none: Delta's default): kept facts, noticed ones, what's going on
    /// lately, how you're in touch, what's open between you.
    /// </summary>
    public async Task<JsonObject?> GetPersonAsync(string name, string? workspace = null, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, In($"/api/people/{Uri.EscapeDataString(name)}", workspace), null, ct) as JsonObject;

    /// <summary>What the other workspaces know of someone (all of them but <paramref name="except"/>, whose profile is shown).</summary>
    public async Task<JsonArray> GetPersonElsewhereAsync(string name, string? except, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, $"/api/people/{Uri.EscapeDataString(name)}/elsewhere{(except is { } e ? $"?except={Uri.EscapeDataString(e)}" : "")}",
            null, ct) as JsonArray ?? [];

    /// <summary>
    /// The workspaces someone's profile can be read in: those of theirs that serve their pages (Open ones), the ones waiting for
    /// an answer first; none when only Sealed ones know them.
    /// </summary>
    public async Task<IReadOnlyList<string>> PersonWorkspacesAsync(IReadOnlyList<string>? workspaces, CancellationToken ct = default)
    {
        var places = await GetPagePlacesAsync(false, ct);
        return [.. (workspaces ?? []).Where(w => places?.List.Any(p => p.Name == w) == true)];
    }

    /// <summary>The same name in two workspaces with nothing else in common: one person or two? (Delta never joins on a name alone.)</summary>
    public async Task<JsonArray> GetPersonMatchesAsync(CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, "/api/people/matches", null, ct) as JsonArray ?? [];

    public Task AnswerPersonMatchAsync(string a, string b, bool same, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/people/matches", new JsonObject { ["a"] = a, ["b"] = b, ["same"] = same }, ct);

    // Each in the workspace whose profile it is (GetPersonAsync's).

    public Task AddPersonFactAsync(string name, string text, string? workspace = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, In($"/api/people/{Uri.EscapeDataString(name)}/facts", workspace), new JsonObject { ["text"] = text }, ct);

    public Task AnswerPersonFactAsync(long id, bool keep, string? workspace = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, In($"/api/people/notes/{id}", workspace), new JsonObject { ["answer"] = keep ? "keep" : "turnDown" }, ct);

    public Task ForgetPersonNoteAsync(long id, string? workspace = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, In($"/api/people/notes/{id}", workspace), null, ct);

    /// <summary>"Not right": what Delta thought someone usually needs from the user is dropped and not found again.</summary>
    public Task RemovePersonNeedAsync(long id, string? workspace = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, In($"/api/people/needs/{id}", workspace), null, ct);

    /// <summary>Packages on the way, waiting at the post office or just delivered (as cards), and the last few days' mail.</summary>
    public async Task<JsonObject?> GetPackagesAsync(CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, "/api/packages", null, ct) as JsonObject;

    /// <summary>
    /// One package: its card and its history. <paramref name="key"/> is a card's "key": Delta's own package's number, or
    /// another workspace's global id (its card only; the history stays in that workspace).
    /// </summary>
    public async Task<JsonObject?> GetPackageAsync(string key, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, $"/api/packages/{Uri.EscapeDataString(key)}", null, ct) as JsonObject;

    /// <summary>Picked up from the post office (or it turned up): Delta stops reminding.</summary>
    public Task PackagePickedUpAsync(string key, CancellationToken ct = default) => PackageActAsync(key, "picked-up", ct);

    /// <summary>Not one the user cares about: hidden.</summary>
    public Task HidePackageAsync(string key, CancellationToken ct = default) => PackageActAsync(key, "hide", ct);

    /// <summary>Delta's own package by number; another workspace's by its global id, which Delta sends on to that workspace.</summary>
    private Task PackageActAsync(string key, string verb, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, long.TryParse(key, out var id) ? $"/api/packages/{id}/{verb}" : $"/api/items/{Uri.EscapeDataString(key)}/{verb}", null, ct);

    /// <summary>A package card's key (what <see cref="GetPackageAsync"/> takes): from an older Delta, its number.</summary>
    public static string PackageKey(JsonNode? card) => (string?)card?["key"] ?? ((long?)card?["id"] ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A photo of a notice left in the PO box: the chosen workspace (the one with the PO box, Personal unless changed) reads it
    /// and keeps it as something to pick up. Its card's key is that workspace's global id for it (Delta's own: its number).
    /// </summary>
    public async Task<JsonObject?> SendPickupSlipAsync(string base64, string mediaType, CancellationToken ct = default)
    {
        var card = await SendAsync(HttpMethod.Post, await EngineAsync("/api/packages/slip", ct),
            new JsonObject { ["image"] = base64, ["mediaType"] = mediaType }, ct) as JsonObject;
        if (card is not null && ChosenWorkspace is { } where && (long?)card["id"] is { } id)
        {
            card["key"] = $"{where}:package:{id}";
        }
        return card;
    }

    /// <summary>A travel card's map (its data.map) as a picture, or why there's none. Google's: shown, never saved.</summary>
    public async Task<(byte[]? Image, string? Note)> GetRouteMapAsync(JsonObject map, CancellationToken ct = default)
    {
        var body = await SendAsync(HttpMethod.Post, "/api/route-map", (JsonObject)map.DeepClone(), ct);
        return ((string?)body?["image"] is { } image ? Convert.FromBase64String(image) : null, (string?)body?["note"]);
    }

    /// <summary>The settings Delta tunes about itself, and how each last changed (needs Delta).</summary>
    public async Task<IReadOnlyList<TuningItem>> GetTuningAsync(CancellationToken ct = default)
    {
        var body = await SendAsync(HttpMethod.Get, "/api/tuning", null, ct);
        string Tried(string? key) => (body?["trials"] as JsonArray ?? []).FirstOrDefault(t => (string?)t?["key"] == key) is { } trial
            ? (ActionForm.Time(trial["at"]) is { } on ? $"{on.LocalDateTime:MMM d} · " : "") + (string?)trial["outcome"] switch
            {
                "offered" => "offered to you", "applied" => "changed", "notBetter" => "not better, kept as it is", "notOffered" => "already answered", var other => other,
            } + $". {(string?)trial["detail"]}" : "";
        return (body?["settings"] as JsonArray ?? [])
            .Select(s =>
            {
                var last = s?["last"];
                var changed = last is null ? "As it started"
                    : ((string?)last["action"] == "undo" ? "Undone by you" : (string?)last["by"] == "delta" ? "Changed by Delta" : "You switched it")
                      + (DateTimeOffset.TryParse((string?)last["at"], out var at) ? $" · {at.LocalDateTime:MMM d}" : "")
                      + $" · was {(string?)last["was"]}"
                      + ((string?)last["action"] != "undo" && (string?)last["why"] is { Length: > 0 } why ? $" · {why}" : "");
                return new TuningItem((string?)s?["key"] ?? "", (string?)s?["name"] ?? "", (string?)s?["shown"] ?? "", changed,
                    (bool?)s?["canUndo"] ?? false, (string?)last?["was"], Tried((string?)s?["key"]));
            })
            .Where(t => t.Key.Length > 0).ToList();
    }

    /// <summary>Puts a setting back to what it was before Delta (or the user) last changed it.</summary>
    public Task UndoTuningAsync(string key, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/tuning/{Uri.EscapeDataString(key)}/undo", null, ct);

    /// <summary>What Delta closed by itself and the user hasn't looked at yet.</summary>
    public async Task<IReadOnlyList<DeltaClosure>> GetDeltaClosuresAsync(CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, "/api/loops/closed-by-delta", null, ct) as JsonArray ?? [];
        var items = ReadLoops(json);
        return items.Select((item, i) => new DeltaClosure(item, (string?)json[i]?["reason"] ?? "other", (string?)json[i]?["note"])).ToList();
    }

    private static List<LoopItem> ReadLoops(JsonNode? json) =>
        (json as JsonArray ?? []).Select(l => new LoopItem(
            (long?)l?["id"] ?? 0,
            (string?)l?["direction"] ?? "mine",
            (string?)l?["source"] ?? "",
            (string?)l?["account"] ?? "",
            (string?)l?["person"] ?? "",
            (string?)l?["what"] ?? "",
            (string?)l?["due"],
            DateTimeOffset.TryParse((string?)l?["since"], out var since) ? since : DateTimeOffset.Now,
            (string?)l?["context"] ?? "",
            (string?)l?["link"],
            (string?)l?["quote"],
            l?["origins"] is JsonArray origins && origins.Count > 1 ? ReadLoops(origins) : null,
            (string?)l?["deadline"])
        {
            Gid = (string?)l?["gid"],
            Workspace = (string?)l?["workspace"] ?? "personal",
            Sealed = (bool?)l?["sealed"] ?? false,
            Card = (string?)l?["card"],
            Doing = (string?)l?["doing"] ?? "either",
            DoingText = (string?)l?["doingText"],
            ForMe = (bool?)l?["forMe"] ?? true,
            MyPartDone = (bool?)l?["myPartDone"] ?? false,
            Hidden = l?["hidden"],
            ByMe = (bool?)l?["byMe"] ?? false,
            Original = (string?)l?["original"],
        }).ToList();

    /// <summary>Says who does a shared to-do. Only while Delta can be reached.</summary>
    public Task SetLoopDoingAsync(LoopRef id, DoingChoice who, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/items/{Uri.EscapeDataString(id.Gid ?? "")}/doing", new JsonObject { ["doing"] = who.Doing, ["person"] = who.Person }, ct);

    /// <summary>A to-do for others at home too, in the workspace they share. Only while Delta can be reached: they see it at once.</summary>
    public Task AddSharedLoopAsync(string workspace, string direction, string person, string what, DoingChoice who, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, In("/api/loops", workspace), new JsonObject
        {
            ["direction"] = direction, ["person"] = person, ["what"] = what, ["doing"] = who.Doing, ["doer"] = who.Person,
        }, ct);

    /// <summary>Takes a merged origin back out of its loop: two tasks after all (Delta keeps them apart from then on).</summary>
    public Task SeparateLoopAsync(LoopRef originId, CancellationToken ct = default) =>
        originId.Gid is { } gid
            ? SendLiveAsync(HttpMethod.Post, $"/api/items/{Uri.EscapeDataString(gid)}/separate", null, ct)
            : SendLiveAsync(HttpMethod.Post, $"/api/loops/{originId.Id}/separate", null, ct);

    /// <summary>The sentence the loop came from (Delta finds it on first ask); null if there's none.</summary>
    /// <remarks>Another workspace's, from its own pages (a Sealed one's stays there: none).</remarks>
    public async Task<string?> GetLoopQuoteAsync(LoopRef id, CancellationToken ct = default) =>
        id.Id != 0 ? (string?)(await SendAsync(HttpMethod.Get, $"/api/loops/{id.Id}/quote", null, ct))?["quote"]
        : Parts(id.Gid) is { } gid ? (string?)(await SendAsync(HttpMethod.Get, In($"/api/loops/{gid.Local}/quote", gid.Owner), null, ct))?["quote"]
        : null;

    /// <summary>Hides a loop until a day; null brings it back.</summary>
    public Task SnoozeLoopAsync(LoopRef id, DateTime? until, CancellationToken ct = default) =>
        LoopChangeAsync("loop.snooze", id, "until", "snoozedUntil", until?.ToString("yyyy-MM-dd"), ct);

    /// <summary>Sets or clears a loop's due date.</summary>
    public Task SetLoopDueAsync(LoopRef id, DateTime? due, CancellationToken ct = default) =>
        LoopChangeAsync("loop.due", id, "due", "due", due?.ToString("yyyy-MM-dd"), ct);

    /// <summary>Sets or clears a loop's deadline: the latest it can happen.</summary>
    public Task SetLoopDeadlineAsync(LoopRef id, DateTime? deadline, CancellationToken ct = default) =>
        LoopChangeAsync("loop.deadline", id, "deadline", "deadline", deadline?.ToString("yyyy-MM-dd"), ct);

    /// <summary>status: done, wontDo, or open (undo). Delta learns from "done" (the item was real).</summary>
    public Task SetLoopStatusAsync(LoopRef id, string status, CancellationToken ct = default) =>
        LoopChangeAsync("loop.status", id, "status", "status", status, ct);

    /// <summary>
    /// A status with a reason, which Delta learns from. notMine: why the item is wrong (someoneElse, noAsk,
    /// wrongDirection, inTheMoment, other), or "confirm" to agree with a closure Delta made. open + "reopened": undo one of Delta's.
    /// </summary>
    public Task JudgeLoopAsync(LoopRef id, string status, string reason, CancellationToken ct = default) =>
        LoopChangeAsync("loop.status", id, "status", "status", status, ct, new() { ["reason"] = reason });

    /// <summary>
    /// The user's reaction to something Delta noticed: useful, notUseful, dismiss, done, mute. Through the journal, so it
    /// also works offline; Delta weighs each kind by these.
    /// </summary>
    /// <param name="gid">Its global id: another workspace's has only that (id 0), and Delta sends the reaction on to it.</param>
    public Task ReactToInsightAsync(long id, string action, string? gid = null) =>
        RecordAsync("insight.react", new JsonObject { ["id"] = id == 0 && gid is not null ? gid : id, ["action"] = action });

    /// <summary>A reaction to something Delta sent (kind "notification", subject its outbox id; signal opened, dismissed, replied).</summary>
    public Task RecordFeedbackAsync(string kind, string subject, string signal) =>
        RecordAsync("feedback", new JsonObject { ["kind"] = kind, ["subject"] = subject, ["signal"] = signal });

    public async Task<long> AddLoopAsync(string direction, string person, string what, string? due = null, CancellationToken ct = default,
        string? deadline = null)
    {
        var (id, reference) = Offline.NewLocalId();
        await ChangeAsync("loop.add", new JsonObject
        {
            ["ref"] = reference, ["direction"] = direction, ["person"] = person, ["what"] = what, ["due"] = due, ["deadline"] = deadline,
        }, ct);
        return Offline.ServerIdOf(id) ?? id;
    }

    // ---- Contacts (read on the phone, stored by Delta) ---------------------

    /// <summary>Replaces Delta's copy of the contacts. Returns how many it stored.</summary>
    public async Task<int> UploadContactsAsync(IReadOnlyList<UploadContact> contacts, CancellationToken ct = default)
    {
        var array = new JsonArray();
        foreach (var c in contacts)
        {
            array.Add(new JsonObject
            {
                ["id"] = c.Id,
                ["name"] = c.Name,
                ["nicknames"] = Strings(c.Nicknames),
                ["birthday"] = c.Birthday,
                ["relations"] = new JsonArray(c.Relations.Select(r => (JsonNode)new JsonObject { ["name"] = r.Name, ["type"] = r.Type }).ToArray()),
                ["emails"] = Strings(c.Emails),
                ["phones"] = Strings(c.Phones),
                ["city"] = c.City,
                ["organization"] = c.Organization,
                ["notes"] = c.Notes,
                ["isMe"] = c.IsMe,
            });
        }
        var json = await SendAsync(HttpMethod.Post, "/api/contacts", new JsonObject { ["contacts"] = array }, ct);
        return (int?)json?["contacts"] ?? 0;

        static JsonArray Strings(IEnumerable<string> items) => new(items.Select(i => (JsonNode)i).ToArray());
    }

    // ---- Notebook ------------------------------------------------------------

    /// <summary>About you, the memories, and the facts about the house as Delta last heard them (its workspace; null without one).</summary>
    public async Task<(IReadOnlyList<NotebookFact> Profile, IReadOnlyList<NotebookMemory> Memories, string? House, IReadOnlyList<NotebookFact> HouseFacts)> GetNotebookAsync(
        string? query = null, CancellationToken ct = default)
    {
        var path = "/api/notebook" + (string.IsNullOrWhiteSpace(query) ? "" : "?q=" + Uri.EscapeDataString(query));
        var json = await SendAsync(HttpMethod.Get, path, null, ct);
        var profile = (json?["profile"] as JsonArray ?? []).Select(f => new NotebookFact(
            (long?)f?["id"] ?? 0, (string?)f?["text"] ?? "",
            DateTimeOffset.TryParse((string?)f?["created"], out var c) ? c : DateTimeOffset.MinValue,
            (bool?)f?["pinned"] ?? false, (long?)f?["topicId"], (long?)f?["suggestionId"], (string?)f?["sharedFrom"])).ToList();
        var memories = (json?["topics"] as JsonArray ?? []).Select(t => new NotebookMemory(
            (long?)t?["id"] ?? 0,
            DateTimeOffset.TryParse((string?)t?["started"], out var s) ? s : DateTimeOffset.MinValue,
            (string?)t?["title"] ?? "Untitled", (string?)t?["summary"] ?? "",
            Strings(t?["facts"]), Strings(t?["openItems"]), (string?)t?["category"])).ToList();
        var house = (string?)json?["house"]?["workspace"];
        return (profile, memories, house, house is null ? [] : HouseFacts(json?["house"], house));
    }

    private static List<NotebookFact> HouseFacts(JsonNode? json, string house) => [.. (json?["facts"] as JsonArray ?? []).Select(f => new NotebookFact(
        (long?)f?["id"] ?? 0, (string?)f?["text"] ?? "",
        DateTimeOffset.TryParse((string?)f?["created"], out var c) ? c : DateTimeOffset.MinValue, (bool?)f?["pinned"] ?? false, House: house))];

    // The house's own, changed where they're kept: for everyone at once, so only while it can be reached.

    /// <summary>The facts about the house as its workspace has them now.</summary>
    public async Task<IReadOnlyList<NotebookFact>> GetHouseFactsAsync(string house, CancellationToken ct = default) =>
        HouseFacts(await SendAsync(HttpMethod.Get, In("/api/house-facts", house), null, ct), house);

    public Task AddHouseFactAsync(string house, string text, bool pinned, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, In("/api/house-facts", house), new JsonObject { ["text"] = text, ["pinned"] = pinned }, ct);

    public Task UpdateHouseFactAsync(NotebookFact fact, string text, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, In($"/api/house-facts/{fact.Id}", fact.House), new JsonObject { ["text"] = text }, ct);

    public Task PinHouseFactAsync(NotebookFact fact, bool pinned, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, In($"/api/house-facts/{fact.Id}/pin", fact.House), new JsonObject { ["pinned"] = pinned }, ct);

    public Task DeleteHouseFactAsync(NotebookFact fact, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, In($"/api/house-facts/{fact.Id}", fact.House), null, ct);

    /// <summary>Makes a fact about the user the house's. Throws with why when it couldn't be.</summary>
    public async Task MoveFactToHouseAsync(long id, CancellationToken ct = default)
    {
        // One added offline has only this phone's id until Delta has it.
        var server = id > 0 ? id : Offline.ServerIdOf(id) ?? throw new InvalidOperationException("Delta doesn't have this one yet. Try again in a moment.");
        var moved = await SendAsync(HttpMethod.Post, "/api/delta/house-facts/move", new JsonObject { ["ids"] = new JsonArray(server) }, ct);
        if ((string?)moved?["error"] is { } error)
        {
            throw new InvalidOperationException(error);
        }
    }

    /// <summary>Adds an "About you" fact; returns its id.</summary>
    /// <param name="topicId">The memory it's kept from, if it is.</param>
    public async Task<long?> AddFactAsync(string text, long? topicId = null, CancellationToken ct = default)
    {
        var (id, reference) = Offline.NewLocalId();
        await ChangeAsync("fact.add", new JsonObject { ["ref"] = reference, ["text"] = text, ["topicId"] = topicId }, ct);
        return Offline.ServerIdOf(id) ?? id;
    }

    public Task UpdateFactAsync(long id, string text, CancellationToken ct = default) =>
        ChangeAsync("fact.edit", new JsonObject
        {
            ["id"] = Offline.IdForSync(id), ["text"] = text, ["base"] = new JsonObject { ["text"] = (string?)ShownFact(id)?["text"] },
        }, ct);

    /// <summary>Pinned facts are always in Delta's context; unpinned ones are pulled in when relevant.</summary>
    public Task SetPinnedAsync(long id, bool pinned, CancellationToken ct = default) =>
        ChangeAsync("fact.pin", new JsonObject
        {
            ["id"] = Offline.IdForSync(id), ["pinned"] = pinned, ["base"] = new JsonObject { ["pinned"] = (bool?)ShownFact(id)?["pinned"] },
        }, ct);

    public Task DeleteFactAsync(long id, CancellationToken ct = default) =>
        ChangeAsync("fact.delete", new JsonObject { ["id"] = Offline.IdForSync(id) }, ct);

    public Task UpdateMemoryAsync(NotebookMemory memory, CancellationToken ct = default)
    {
        var shown = ShownMemory(memory.Id);
        return ChangeAsync("memory.edit", new JsonObject
        {
            ["id"] = Offline.IdForSync(memory.Id),
            ["title"] = memory.Title,
            ["summary"] = memory.Summary,
            ["facts"] = new JsonArray(memory.Facts.Select(f => (JsonNode)f).ToArray()),
            ["openItems"] = new JsonArray(memory.OpenItems.Select(f => (JsonNode)f).ToArray()),
            ["base"] = shown is null ? null : new JsonObject
            {
                ["title"] = shown["title"]?.DeepClone(), ["summary"] = shown["summary"]?.DeepClone(),
                ["facts"] = shown["facts"]?.DeepClone(), ["openItems"] = shown["openItems"]?.DeepClone(),
            },
        }, ct);
    }

    /// <summary>Forgets a memory and the messages it was made from.</summary>
    public Task DeleteMemoryAsync(long id, CancellationToken ct = default) =>
        ChangeAsync("memory.delete", new JsonObject { ["id"] = Offline.IdForSync(id) }, ct);

    private static List<string> Strings(JsonNode? node) =>
        (node as JsonArray ?? []).Select(n => (string?)n ?? "").Where(s => s.Length > 0).ToList();

    /// <summary>Closes the current topic (Delta packages it into a memory).</summary>
    /// <remarks>Through the journal like other changes, so it works offline (Delta applies it when the phone syncs).</remarks>
    public Task NewTopicAsync(CancellationToken ct = default) => ChangeAsync("topic.new", new JsonObject(), ct);

    // ---- pairing ----------------------------------------------------------------------------

    /// <summary>
    /// Pairs this phone with Delta using a one-time code from Delta's website (Settings → Pair a new
    /// device) and keeps the device token Delta returns.
    /// </summary>
    public async Task PairAsync(string code, string name, CancellationToken ct = default)
    {
        var json = await SendLiveAsync(HttpMethod.Post, "/api/pair", new JsonObject { ["code"] = code.Trim(), ["name"] = name, ["kind"] = "phone" }, ct);
        var token = (string?)json?["token"];
        var id = (long?)json?["device"]?["id"];
        if (string.IsNullOrEmpty(token) || id is null)
        {
            throw new InvalidOperationException("Delta didn't send a device token back.");
        }
        await _settings.SetPairingAsync(token, id.Value, (string?)json?["device"]?["name"] ?? name);
        PhoneUpdates.Forget();  // this Delta's update key, remembered at the next check
        NetworkChanged();  // try Delta again right away, now with a token
    }

    /// <summary>How Delta knows this phone (throws <see cref="NotPairedException"/> if it doesn't any more).</summary>
    public async Task<DeltaDevice> GetMeAsync(CancellationToken ct = default)
    {
        var d = (await SendLiveAsync(HttpMethod.Get, "/api/me", null, ct))?["device"];
        return new DeltaDevice((long?)d?["id"] ?? 0, (string?)d?["name"] ?? "", (string?)d?["kind"] ?? "",
            (DateTimeOffset?)d?["paired"] ?? DateTimeOffset.MinValue);
    }

    /// <summary>Unpairs this phone on Delta and forgets its token (the website manages every other device).</summary>
    public async Task UnpairAsync(long id, CancellationToken ct = default)
    {
        await SendLiveAsync(HttpMethod.Delete, $"/api/devices/{id}", null, ct);
        if (id == _settings.DeviceId)
        {
            _settings.ClearPairing();
        }
    }

    // The address that worked last (the internet address, or the LAN one at home), tried first next time.
    private string? _lastGood;

    /// <summary>
    /// Sends to Delta at its internet address (https://delta.example.com) or its LAN address,
    /// whichever answers (last good one first). Only connection failures fall through to the other.
    /// </summary>
    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        if (method != HttpMethod.Get || path.StartsWith("/api/events", StringComparison.Ordinal))
        {
            return await SendLiveAsync(method, path, body, ct);
        }
        // Reads: the answer is saved, so the screen can show it while Delta can't be reached, and
        // changes not synced yet are shown on top either way.
        JsonNode? live;
        var key = SavedKey(path);
        try
        {
            live = await SendLiveAsync(method, path, body, ct);
            Offline.SaveResponse(key, live);
        }
        catch (Exception ex) when (IsUnreachable(ex, ct) && Offline.LoadResponse(key) is { } saved)
        {
            LastSavedAt = saved.Saved;
            return WithPending(path, saved.Body);
        }
        LastSavedAt = null;
        return live is null ? null : WithPending(path, live);
    }

    private async Task<JsonNode?> SendLiveAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        if (ForceOffline)
        {
            MarkReachable(false);
            throw new HttpRequestException("Offline (test mode in Settings).");
        }
        // Health and pairing are the only calls Delta answers without a device token.
        var token = path is "/api/health" or "/api/pair" ? null : await RequireTokenAsync();
        var bases = Bases();
        HttpRequestException? lastError = null;
        foreach (var baseUrl in bases)
        {
            try
            {
                var result = await SendToAsync(baseUrl, method, path, body, token, ct);
                _lastGood = baseUrl;
                MarkReachable(true);
                return result;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null)  // couldn't connect: try the other address
            {
                lastError = ex;
            }
        }
        MarkReachable(false);
        throw lastError!;
    }

    // ---- updates (docs/updates.md) ----------------------------------------------------------------

    /// <summary>Delta's update key (base64), or null when it has none.</summary>
    public async Task<string?> GetUpdateKeyAsync(CancellationToken ct = default) =>
        (string?)(await SendLiveAsync(HttpMethod.Get, "/api/updates/key", null, ct))?["key"];

    /// <summary>The newest build of <paramref name="component"/> as Delta signed it, or null when there's none.</summary>
    public async Task<(string Manifest, string Signature)?> GetUpdateAsync(string component, CancellationToken ct = default)
    {
        try
        {
            var got = await SendLiveAsync(HttpMethod.Get, $"/api/updates/{component}", null, ct);
            return ((string?)got?["manifest"] ?? "", (string?)got?["signature"] ?? "");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DownloadUpdateAsync(string component, string file, CancellationToken ct = default)
    {
        using var response = await SendRawAsync(baseUrl => new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/updates/{component}/file"), ct);
        await using var to = File.Create(file);
        await response.Content.CopyToAsync(to, ct);
    }

    // ---- "hey Delta" retraining (Delta's WakeWordTrainer) ---------------------------------------

    /// <summary>The recordings Delta already has: {"voice": ["session/take.wav", …], "room": ["file.wav", …]}.</summary>
    public async Task<JsonObject> GetWakeRecordingsAsync(CancellationToken ct = default) =>
        (JsonObject)(await SendLiveAsync(HttpMethod.Get, "/api/wakeword/recordings", null, ct))!;

    /// <summary>Uploads one recording ("voice" takes or the listener's "room" recordings).</summary>
    public async Task UploadWakeRecordingAsync(string kind, string name, byte[] wav, CancellationToken ct = default)
    {
        var path = $"/api/wakeword/recordings/{kind}/" + string.Join('/', name.Split('/').Select(Uri.EscapeDataString));
        using var response = await SendRawAsync(baseUrl => new HttpRequestMessage(HttpMethod.Put, baseUrl + path)
        {
            Content = new ByteArrayContent(wav) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } },
        }, ct);
    }

    /// <summary>Starts a retrain on Delta (about an hour); its status comes back.</summary>
    public async Task<JsonObject> StartWakeRetrainAsync(CancellationToken ct = default) =>
        (JsonObject)(await SendLiveAsync(HttpMethod.Post, "/api/wakeword/retrain", null, ct))!;

    /// <summary>The retrain's state, and the model the phone should run ("model": {"Version": n, …}).</summary>
    public async Task<JsonObject> GetWakeStatusAsync(CancellationToken ct = default) =>
        (JsonObject)(await SendLiveAsync(HttpMethod.Get, "/api/wakeword/status", null, ct))!;

    /// <summary>Downloads the model the phone should run, with its version.</summary>
    public async Task<(int Version, byte[] Model)> DownloadWakeModelAsync(CancellationToken ct = default)
    {
        using var response = await SendRawAsync(baseUrl => new HttpRequestMessage(HttpMethod.Get, baseUrl + "/api/wakeword/model"), ct);
        var version = response.Headers.TryGetValues("X-Model-Version", out var values)
            && int.TryParse(values.FirstOrDefault(), out var v) ? v : 0;
        return (version, await response.Content.ReadAsByteArrayAsync(ct));
    }

    /// <summary>
    /// Like <see cref="SendLiveAsync"/> (internet address or LAN address, whichever answers), for
    /// requests that aren't JSON. Same device token. The caller disposes the response.
    /// </summary>
    private async Task<HttpResponseMessage> SendRawAsync(Func<string, HttpRequestMessage> build, CancellationToken ct)
    {
        if (ForceOffline)
        {
            throw new HttpRequestException("Offline (test mode in Settings).");
        }
        var token = await RequireTokenAsync();
        var bases = Bases();
        HttpRequestException? lastError = null;
        foreach (var baseUrl in bases)
        {
            using var request = build(baseUrl.TrimEnd('/'));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage response;
            try
            {
                response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null)  // couldn't connect: try the other address
            {
                lastError = ex;
                continue;
            }
            _lastGood = baseUrl;
            MarkReachable(true);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                throw NotRecognised();
            }
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(ct);
                response.Dispose();
                string? message = null;
                try
                {
                    message = (string?)JsonNode.Parse(detail)?["error"];
                }
                catch (System.Text.Json.JsonException)
                {
                }
                throw new HttpRequestException(message ?? $"Delta: HTTP {(int)response.StatusCode}", null, response.StatusCode);
            }
            return response;
        }
        MarkReachable(false);
        throw lastError!;
    }

    private List<string> Bases()
    {
        // A room's device is at home: straight to Delta there, which is also how Delta knows it's in the house.
        var bases = (_settings.IsRoom ? new[] { _settings.DeltaUrl, _settings.DeltaRemoteUrl } : [_lastGood, _settings.DeltaRemoteUrl, _settings.DeltaUrl])
            .Where(HomeNetwork.MayUse).Distinct().Cast<string>().ToList();
        return bases.Count > 0 ? bases : throw new InvalidOperationException("Set Delta's address in Settings → Connection.");
    }

    private async Task<string> RequireTokenAsync() => await _settings.GetTokenAsync() is { Length: > 0 } token
        ? token
        : throw new NotPairedException("This phone isn't paired with Delta yet: Settings → Connection → Pair with Delta.");

    /// <summary>Delta turned the token down: this phone was unpaired. (An address locked out after failures gets a 429, with why.)</summary>
    private static NotPairedException NotRecognised() =>
        new("Delta doesn't recognise this phone any more. Pair it again: Settings → Connection → Pair with Delta.");

    private async Task<JsonNode?> SendToAsync(string baseUrl, HttpMethod method, string path, JsonObject? body, string? token,
        CancellationToken ct, HttpClient? through = null)
    {
        using var request = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        }
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        using var response = await (through ?? Http).SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && token is not null)
        {
            throw NotRecognised();
        }
        if (!response.IsSuccessStatusCode)
        {
            // Delta returns {"error": "..."} for bad requests; show that instead of a bare status code.
            var detail = await response.Content.ReadAsStringAsync(ct);
            JsonObject? answer = null;
            try
            {
                answer = JsonNode.Parse(detail) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
            }
            throw new DeltaRefusedException((string?)answer?["error"] ?? $"Delta: HTTP {(int)response.StatusCode}", response.StatusCode, answer ?? []);
        }
        // JsonNode parsing avoids reflection-based serialization (safe under trimming).
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
    }
}
