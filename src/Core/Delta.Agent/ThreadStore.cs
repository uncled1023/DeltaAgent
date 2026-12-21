using System.Text.RegularExpressions;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <param name="Tools">The tools used for a reply (or what made it: "brief", "nudge"); empty for the user's.</param>
/// <param name="Cards">The cards shown under a reply (a JSON array of {kind, data}: packages, drafts), "" if none.</param>
/// <param name="Label">What it was made from (<see cref="Withholding"/>), as kept; null for one kept before labels were.</param>
public sealed record ThreadMessage(long Id, DateTimeOffset Time, long TopicId, MessageRole Role, string Text, IReadOnlyList<string> Tools,
    string Source, string Cards = "", string? Label = null);

/// <summary>
/// An "About you" fact. Pinned facts are always in Delta's (cached) context; the rest are retrieved when relevant. Where it
/// came from: the memory it was kept from (<paramref name="TopicId"/>), the suggestion the user kept
/// (<paramref name="SuggestionId"/>) or the workspace that shared it (<paramref name="SharedFrom"/>); none, the user added it.
/// </summary>
public sealed record ProfileFact(long Id, string Text, DateTimeOffset Created, bool Pinned, long? TopicId = null, long? SuggestionId = null,
    string? SharedFrom = null, bool Active = true, DateTimeOffset? ValidFrom = null, DateTimeOffset? ValidUntil = null, long? SupersededById = null);

/// <param name="Category">What it was about, for the Notebook's icon.</param>
/// <param name="Label">What it was made from (its messages, <see cref="Withholding"/>), as kept; null before it's packaged.</param>
public sealed record Topic(long Id, DateTimeOffset Started, DateTimeOffset? Ended, string? Title, string? Summary,
    IReadOnlyList<string> Facts, IReadOnlyList<string> OpenItems, TopicCategory? Category = null, string? Label = null);

/// <summary>
/// The one continuous conversation with Delta, split into topics. The open
/// topic's messages are the model's working context; closed topics are
/// packaged (title, summary, facts, open items) and full-text indexed so they
/// can be brought back when relevant (<see cref="TopicSearch"/>).
/// </summary>
public sealed partial class ThreadStore(DeltaOptions options)
{
    /// <summary>The conversation the app, the website and the watch share. Others run beside it, each with its own open topic.</summary>
    public const string Main = "main";

    private readonly Lock _gate = new();

    /// <summary>
    /// Keeps what's stored to what Delta's model may see now (<see cref="Compartments.Withholding"/>): set at Delta's start.
    /// Without it (a workspace's own engine, tests), items are kept as they come and nothing is withheld.
    /// </summary>
    public Withholding? Withholding { get; set; }

    /// <summary>The clearance the last sweep was for (<see cref="Withhold"/>): until it changes, there's nothing new to withhold.</summary>
    private string? _sweptFor;

    private LocalDb Db() => LocalDb.Open(options);

    /// <summary>
    /// Withholds what Delta's model may no longer see (a workspace it was made from is Sealed now): messages and topics keep
    /// their place with fixed words instead of their text (and no cards, search entry or embedding), facts taken from them
    /// are deleted. What was kept before labels were is given the label of everything Delta's model may see now, the first
    /// time. Runs before anything is read back, and does nothing until what Delta's model may see changes. Returns how many
    /// it withheld.
    /// </summary>
    public int Withhold()
    {
        if (Withholding is not { } w)
        {
            return 0;
        }
        var clearance = w.Clearance();
        var key = Compartments.Withholding.Key(clearance);
        if (key == _sweptFor)
        {
            return 0;
        }
        var everything = Compartments.Withholding.Store(w.Everything());
        bool Refused(string? label) => label is not null && !clearance.Allows(Compartments.Withholding.Parse(label)!);
        var withheld = 0;
        lock (_gate)
        {
            using var db = Db();
            using (ChangeScope.Unlogged())  // a copy in the change log would keep what's withheld
            using (var tx = db.Database.BeginTransaction())
            {
                db.Messages.Where(m => m.Label == null).ExecuteUpdate(s => s.SetProperty(m => m.Label, everything));
                db.SideMessages.Where(m => m.Label == null).ExecuteUpdate(s => s.SetProperty(m => m.Label, everything));
                db.Topics.Where(t => t.Label == null).ExecuteUpdate(s => s.SetProperty(t => t.Label, everything));
                db.ProfileFacts.Where(f => f.Label == null).ExecuteUpdate(s => s.SetProperty(f => f.Label, everything));
                db.Turns.Where(t => t.Label == null).ExecuteUpdate(s => s.SetProperty(t => t.Label, everything));

                var topics = Refusing(db.Topics.Select(t => t.Label).Distinct().ToList());
                foreach (var topic in db.Topics.Where(t => topics.Contains(t.Label)))
                {
                    // Its search entry goes with its words (TopicSearch's triggers).
                    (topic.Title, topic.Summary, topic.Facts, topic.OpenItems, topic.Embedding, topic.Label) =
                        (TopicSearch.WithheldTitle, Compartments.Withholding.Words, [], [], null, Label.DeltaPart);
                    withheld++;
                }
                var messages = Refusing(db.Messages.Select(m => m.Label).Distinct().ToList());
                foreach (var message in db.Messages.Where(m => messages.Contains(m.Label)))
                {
                    (message.Text, message.Tools, message.Cards, message.Label) = (Compartments.Withholding.Words, [], null, Label.DeltaPart);
                    withheld++;
                }
                var side = Refusing(db.SideMessages.Select(m => m.Label).Distinct().ToList());
                foreach (var message in db.SideMessages.Where(m => side.Contains(m.Label)))
                {
                    (message.Text, message.Tools, message.Cards, message.Label) = (Compartments.Withholding.Words, [], null, Label.DeltaPart);
                    withheld++;
                }
                var turns = Refusing(db.Turns.Select(t => t.Label).Distinct().ToList());
                foreach (var turn in db.Turns.Where(t => turns.Contains(t.Label)))
                {
                    (turn.Text, turn.Label) = (Compartments.Withholding.Words, Label.DeltaPart);
                    withheld++;
                }
                // A fact taken from a withheld topic is nothing but it.
                var facts = Refusing(db.ProfileFacts.Select(f => f.Label).Distinct().ToList());
                withheld += db.ProfileFacts.Where(f => facts.Contains(f.Label)).ExecuteDelete();
                // Nor is what the change log kept of them, whether or not they're still there. One that never said is everyone's.
                var logged = Refusing(db.Changes.Where(c => c.Label != null).Select(c => c.Label).Distinct().ToList());
                var unsaid = Refused(everything);
                withheld += db.Changes.Where(c => c.Action != ChangeAction.Erased && (logged.Contains(c.Label)
                    || (unsaid && c.Label == null && (c.Kind == "memory" || c.Kind == "fact")))).ExecuteDelete();
                db.SaveChanges();
                tx.Commit();
            }
            if (withheld > 0)
            {
                TopicSearch.Purge(db);
            }
            _sweptFor = key;
        }
        return withheld;

        List<string> Refusing(List<string?> labels) => [.. labels.Where(Refused).Select(l => l!)];
    }

    /// <summary>
    /// The reply a chat turn's changes came with, so the change log can show what was asked (<see cref="ChangeReason"/>). Kept
    /// whether or not the turn changed anything: what it changed may be in a workspace's database.
    /// </summary>
    public void Because(string group, long messageId)
    {
        if (options.Engine)
        {
            return;  // an engine answers no chat of its own
        }
        using var db = DeltaDb.Open(options);
        db.ChangeReasons.Add(new ChangeReason { Group = group, MessageId = messageId });
        db.SaveChanges();
    }

    /// <summary>What was asked in the turns these groups of changes came from, for those whose conversation is still kept.</summary>
    public Dictionary<string, string> Asked(IReadOnlyCollection<string> groups)
    {
        var asked = new Dictionary<string, string>(StringComparer.Ordinal);
        if (options.Engine)
        {
            return asked;
        }
        Withhold();
        using var db = DeltaDb.Open(options);
        foreach (var reason in db.ChangeReasons.AsNoTracking().Where(r => groups.Contains(r.Group)).ToList())
        {
            var reply = db.Messages.AsNoTracking().FirstOrDefault(m => m.Id == reason.MessageId);
            var question = reply is null ? null : db.Messages.AsNoTracking()
                .Where(m => m.Id < reply.Id && m.Role == MessageRole.User && db.Topics.Any(t => t.Id == m.TopicId
                    && t.Conversation == db.Topics.First(r => r.Id == reply.TopicId).Conversation))
                .OrderByDescending(m => m.Id).FirstOrDefault();
            if (question is not null)
            {
                asked[reason.Group] = Quarantine.Clip(question.Text, 300);
            }
        }
        return asked;
    }

    /// <summary>
    /// The label an item is kept with: the one given, else everything Delta's model may see now (an item from a writer that
    /// doesn't know better is taken as made from all of it). One Delta's model may not see (what it may see changed while
    /// the item was being made) has the next read sweep again.
    /// </summary>
    private string? Kept(Label? given)
    {
        if ((given ?? Withholding?.Everything()) is not { } label)
        {
            return null;
        }
        if (Withholding is { } w && !w.Clearance().Allows(label))
        {
            _sweptFor = null;
        }
        return Compartments.Withholding.Store(label);
    }

    // ---- topics -------------------------------------------------------------

    /// <summary>The conversation's open topic, created if there is none.</summary>
    public long OpenTopicId(string conversation = Main)
    {
        lock (_gate)
        {
            using var db = Db();
            return OpenTopic(db, conversation) ?? NewTopic(db, conversation);
        }
    }

    private static long? OpenTopic(LocalDb db, string conversation) =>
        db.Topics.Where(t => t.Ended == null && t.Conversation == conversation).OrderByDescending(t => t.Id).Select(t => (long?)t.Id).FirstOrDefault();

    private static long NewTopic(LocalDb db, string conversation)
    {
        var topic = new StoredTopic { Started = DateTimeOffset.Now, Conversation = conversation };
        db.Topics.Add(topic);
        db.SaveChanges();
        return topic.Id;
    }

    /// <summary>Closes the conversation's open topic (if it has any messages) and returns its id, or null.</summary>
    public long? CloseOpenTopic(string conversation = Main)
    {
        lock (_gate)
        {
            using var db = Db();
            if (OpenTopic(db, conversation) is not { } id)
            {
                return null;
            }
            if (!db.Messages.Any(m => m.TopicId == id))
            {
                return null;  // nothing to package; keep it open
            }
            db.Topics.Where(t => t.Id == id).ExecuteUpdate(s => s.SetProperty(t => t.Ended, DateTimeOffset.Now));
            return id;
        }
    }

    /// <summary>
    /// Moves the last <paramref name="count"/> messages of the conversation's open topic into a
    /// new topic (a topic shift was detected) and closes the old one. Returns
    /// the closed topic's id.
    /// </summary>
    public long? SplitOffLatest(int count, string conversation = Main)
    {
        lock (_gate)
        {
            using var db = Db();
            if (OpenTopic(db, conversation) is not { } oldId)
            {
                return null;
            }
            using var tx = db.Database.BeginTransaction();
            db.Topics.Where(t => t.Id == oldId).ExecuteUpdate(s => s.SetProperty(t => t.Ended, DateTimeOffset.Now));
            var newId = NewTopic(db, conversation);
            var moved = db.Messages.Where(m => m.TopicId == oldId).OrderByDescending(m => m.Id).Take(count).Select(m => m.Id).ToList();
            db.Messages.Where(m => moved.Contains(m.Id)).ExecuteUpdate(s => s.SetProperty(m => m.TopicId, newId));
            tx.Commit();
            return oldId;
        }
    }

    public void SavePackage(long topicId, string title, string summary, IReadOnlyList<string> facts, IReadOnlyList<string> openItems)
    {
        lock (_gate)
        {
            using var db = Db();
            if (db.Topics.Find(topicId) is not { } topic)
            {
                return;
            }
            // Made from its messages: their labels, and its own (none yet: from before labels, given one at the next sweep).
            var made = db.Messages.Where(m => m.TopicId == topicId && m.Label != null).Select(m => m.Label!).Distinct().ToList();
            if (topic.Label is { } own)
            {
                made.Add(own);
            }
            (topic.Title, topic.Summary, topic.Facts, topic.OpenItems, topic.Packaged, topic.Embedding) = (title, summary, [.. facts], [.. openItems], true, null);
            if (made.Count > 0)
            {
                topic.Label = Compartments.Withholding.Store(Label.Union(made.Select(l => Compartments.Withholding.Parse(l)!)));
            }
            db.SaveChanges();  // and into the topic search (TopicSearch's triggers)
        }
    }

    /// <summary>Closed topics that haven't been packaged yet (e.g. after a restart).</summary>
    public List<long> UnpackagedClosedTopics()
    {
        using var db = Db();
        return [.. db.Topics.Where(t => t.Ended != null && !t.Packaged).OrderBy(t => t.Id).Select(t => t.Id)];
    }

    /// <summary>The most recently closed, packaged topics, newest first.</summary>
    public List<Topic> RecentTopics(int count) => Topics(q => q.Where(t => t.Packaged).OrderByDescending(t => t.Id).Take(count));

    /// <summary>Full-text search over packaged topics (title, summary, facts, open items).</summary>
    public List<Topic> SearchTopics(string query, int count)
    {
        var terms = WordRegex().Matches(query.ToLowerInvariant())
            .Select(m => m.Value)
            .Where(w => w.Length >= 3 && !StopWords.Contains(w))
            .Distinct()
            .Take(12)
            .ToList();
        Withhold();
        using var db = Db();
        return [.. TopicSearch.Find(db, terms, count).Select(t => t.ToTopic())];
    }

    public List<Topic> TopicsByIds(IEnumerable<long> ids)
    {
        var list = ids.Distinct().ToList();
        return list.Count == 0 ? [] : Topics(q => q.Where(t => list.Contains(t.Id)));
    }

    /// <summary>Sets what a topic was about (for the Notebook's icon).</summary>
    public void SetTopicCategory(long topicId, TopicCategory category)
    {
        using var db = Db();
        db.Topics.Where(t => t.Id == topicId).ExecuteUpdate(s => s.SetProperty(t => t.Category, category));
    }

    /// <summary>Packaged topics without a category yet, newest first.</summary>
    public List<Topic> UncategorizedTopics(int count) =>
        Topics(q => q.Where(t => t.Packaged && t.Category == null).OrderByDescending(t => t.Id).Take(count));

    /// <summary>Edits a packaged topic (from the Notebook) and re-indexes it.</summary>
    public bool UpdateTopic(long topicId, string title, string summary, IReadOnlyList<string> facts, IReadOnlyList<string> openItems)
    {
        if (TopicsByIds([topicId]) is not [{ Summary: not null }])
        {
            return false;  // unknown or not yet packaged (the open topic)
        }
        SavePackage(topicId, title, summary, facts, openItems);
        return true;
    }

    /// <summary>Forgets a closed topic entirely: its memory and its messages.</summary>
    public bool DeleteTopic(long topicId)
    {
        lock (_gate)
        {
            using var db = Db();
            // Its messages go with it, and its search entry (TopicSearch's triggers); the open topic stays.
            return db.Topics.Where(t => t.Id == topicId && t.Ended != null).ExecuteDelete() == 1;
        }
    }

    private List<Topic> Topics(Func<IQueryable<StoredTopic>, IQueryable<StoredTopic>> query)
    {
        Withhold();
        using var db = Db();
        return [.. query(db.Topics.AsNoTracking()).AsEnumerable().Select(t => t.ToTopic())];
    }

    // ---- profile ("About you": always in context) ---------------------------

    public List<ProfileFact> ProfileFacts(bool includeInactive = false)
    {
        Withhold();
        using var db = Db();
        return [.. db.ProfileFacts.AsNoTracking().Where(f => includeInactive || f.Active)
            .OrderByDescending(f => f.Pinned).ThenBy(f => f.Id).AsEnumerable().Select(f => f.ToFact())];
    }

    /// <summary>Marks a contradicted fact inactive and links the newer fact that replaced it (reversible).</summary>
    public bool SupersedeProfileFact(long oldId, long? replacedById = null, DateTimeOffset? validUntil = null)
    {
        lock (_gate)
        {
            using var db = Db();
            return db.ProfileFacts.Where(f => f.Id == oldId && f.Active)
                .ExecuteUpdate(s => s.SetProperty(f => f.Active, false)
                    .SetProperty(f => f.ValidUntil, validUntil ?? DateTimeOffset.Now)
                    .SetProperty(f => f.SupersededById, replacedById)
                    .SetProperty(f => f.Embedding, (byte[]?)null)) == 1;
        }
    }

    /// <summary>Restores a previously superseded fact back into active memory (clears its embedding so it re-indexes).</summary>
    public bool RestoreProfileFact(long id)
    {
        lock (_gate)
        {
            using var db = Db();
            return db.ProfileFacts.Where(f => f.Id == id && !f.Active)
                .ExecuteUpdate(s => s.SetProperty(f => f.Active, true)
                    .SetProperty(f => f.ValidUntil, (DateTimeOffset?)null)
                    .SetProperty(f => f.SupersededById, (long?)null)
                    .SetProperty(f => f.Embedding, (byte[]?)null)) == 1;
        }
    }

    /// <param name="topicId">The memory it's kept from.</param>
    /// <param name="suggestionId">The suggestion the user kept.</param>
    /// <param name="sharedFrom">The workspace that shared it (its global id), in the user's own words.</param>
    /// <param name="label">
    /// What it was made from: by default, Delta's own for what the user typed or kept from a workspace in their own words,
    /// the topic's for one taken from a topic, else everything Delta's model may see now (one suggested from what Delta saw).
    /// </param>
    public ProfileFact AddProfileFact(string text, long? topicId = null, long? suggestionId = null, string? sharedFrom = null, Label? label = null)
    {
        if (label is null && topicId is { } topic)
        {
            label = TopicsByIds([topic]).FirstOrDefault() is { Label: { } topicLabel } ? Compartments.Withholding.Parse(topicLabel) : null;
        }
        var kept = Kept(label ?? (suggestionId is null && topicId is null ? Label.Delta : null));
        lock (_gate)
        {
            using var db = Db();
            var fact = new StoredProfileFact
            {
                Text = text, Created = DateTimeOffset.Now, TopicId = topicId, SuggestionId = suggestionId, SharedFrom = sharedFrom, Label = kept,
            };
            db.ProfileFacts.Add(fact);
            db.SaveChanges();
            return fact.ToFact();
        }
    }

    public bool UpdateProfileFact(long id, string text)
    {
        using var db = Db();
        return db.ProfileFacts.Where(f => f.Id == id).ExecuteUpdate(s => s.SetProperty(f => f.Text, text).SetProperty(f => f.Embedding, (byte[]?)null)) == 1;
    }

    public bool DeleteProfileFact(long id)
    {
        using var db = Db();
        return db.ProfileFacts.Where(f => f.Id == id).ExecuteDelete() == 1;
    }

    public bool SetFactPinned(long id, bool pinned)
    {
        using var db = Db();
        return db.ProfileFacts.Where(f => f.Id == id).ExecuteUpdate(s => s.SetProperty(f => f.Pinned, pinned)) == 1;
    }

    // ---- embeddings (semantic retrieval; see MemoryIndex) --------------------

    /// <summary>Facts and packaged topics that don't have an embedding yet, with the text to embed.</summary>
    public List<(MemoryKind Kind, long Id, string Text)> MissingEmbeddings()
    {
        Withhold();
        using var db = Db();
        var facts = db.ProfileFacts.Where(f => f.Active && f.Embedding == null).Select(f => new { f.Id, f.Text }).AsEnumerable()
            .Select(f => (MemoryKind.Fact, f.Id, f.Text));
        var topics = db.Topics.Where(t => t.Packaged && t.Embedding == null).AsNoTracking().AsEnumerable()
            .Select(t => (MemoryKind.Topic, t.Id, $"{t.Title}. {t.Summary} {string.Join(" ", t.Facts)} {string.Join(" ", t.OpenItems)}"));
        return [.. facts, .. topics];
    }

    public void SetEmbedding(MemoryKind kind, long id, float[] vector)
    {
        var bytes = MemoryIndex.ToBytes(vector);
        using var db = Db();
        _ = kind == MemoryKind.Fact
            ? db.ProfileFacts.Where(f => f.Id == id).ExecuteUpdate(s => s.SetProperty(f => f.Embedding, bytes))
            : db.Topics.Where(t => t.Id == id).ExecuteUpdate(s => s.SetProperty(t => t.Embedding, bytes));
    }

    /// <summary>All embedded facts (pinned ones too) or packaged topics, as (id, vector).</summary>
    public List<(long Id, float[] Vector)> Embeddings(MemoryKind kind)
    {
        Withhold();
        using var db = Db();
        var rows = kind == MemoryKind.Fact
            ? db.ProfileFacts.Where(f => f.Active && f.Embedding != null).Select(f => new { f.Id, f.Embedding }).ToList()
            : db.Topics.Where(t => t.Packaged && t.Embedding != null).Select(t => new { t.Id, t.Embedding }).ToList();
        return [.. rows.Select(r => (r.Id, MemoryIndex.FromBytes(r.Embedding!)))];
    }

    // ---- messages -----------------------------------------------------------

    /// <param name="time">When it was said, if not now (an exchange the phone had offline, added when it syncs).</param>
    /// <param name="cards">The cards shown under a reply, as a JSON array (see <see cref="ThreadMessage.Cards"/>).</param>
    /// <param name="label">What it was made from (the turn's prompt and what it was given); by default everything Delta's model may see now.</param>
    public long AddMessage(long topicId, MessageRole role, string text, IReadOnlyList<string> tools, string source, DateTimeOffset? time = null,
        string? cards = null, Label? label = null)
    {
        var kept = Kept(label);
        lock (_gate)
        {
            using var db = Db();
            return Insert(db, topicId, role, text, tools, source, time, cards, kept);
        }
    }

    /// <summary>
    /// A question and its answer, kept together: the answer's id is always the question's plus one (what reads the pair back
    /// counts on that), also while another conversation is being answered. Returns the answer's id.
    /// </summary>
    public long AddExchange(long topicId, string question, string answer, IReadOnlyList<string> tools, string source, DateTimeOffset? time = null,
        string? cards = null, Label? label = null)
    {
        var kept = Kept(label);
        lock (_gate)
        {
            using var db = Db();
            using var tx = db.Database.BeginTransaction();
            Insert(db, topicId, MessageRole.User, question, [], source, time, null, kept);
            var id = Insert(db, topicId, MessageRole.Assistant, answer, tools, source, time, cards, kept);
            tx.Commit();
            return id;
        }
    }

    private static long Insert(LocalDb db, long topicId, MessageRole role, string text, IReadOnlyList<string> tools, string source,
        DateTimeOffset? time, string? cards, string? label)
    {
        var message = new StoredMessage
        {
            Time = time ?? DateTimeOffset.Now, TopicId = topicId, Role = role, Text = text, Tools = [.. tools], Source = source,
            Cards = string.IsNullOrEmpty(cards) ? null : cards, Label = label,
        };
        db.Messages.Add(message);
        db.SaveChanges();
        return message.Id;
    }

    /// <summary>One message by its id (in a side thread: <paramref name="side"/>), or null.</summary>
    public ThreadMessage? Message(long id, bool side = false)
    {
        Withhold();
        using var db = Db();
        return side ? db.SideMessages.AsNoTracking().FirstOrDefault(m => m.Id == id)?.ToMessage()
            : db.Messages.AsNoTracking().FirstOrDefault(m => m.Id == id)?.ToMessage();
    }

    /// <summary>A message in a side thread (a conversation about one notice), never in the main thread.</summary>
    public long AddSideMessage(string sideThread, MessageRole role, string text, IReadOnlyList<string> tools, string? cards = null, Label? label = null)
    {
        var kept = Kept(label);
        lock (_gate)
        {
            using var db = Db();
            var message = new StoredSideMessage
            {
                Time = DateTimeOffset.Now, Thread = sideThread, Role = role, Text = text, Tools = [.. tools],
                Cards = string.IsNullOrEmpty(cards) ? null : cards, Label = kept,
            };
            db.SideMessages.Add(message);
            db.SaveChanges();
            return message.Id;
        }
    }

    /// <summary>A side thread's messages, oldest first (the last <paramref name="lastN"/>); TopicId is 0.</summary>
    public List<ThreadMessage> SideMessages(string sideThread, int lastN = 1000)
    {
        Withhold();
        using var db = Db();
        return [.. db.SideMessages.AsNoTracking().Where(m => m.Thread == sideThread).OrderByDescending(m => m.Id).Take(lastN)
            .AsEnumerable().Reverse().Select(m => m.ToMessage())];
    }

    /// <summary>The user's message saved first in the <paramref name="within"/> after <paramref name="at"/> (what was being asked then).</summary>
    public string? UserMessageAfter(DateTimeOffset at, TimeSpan within)
    {
        var until = at + within;
        return Messages(q => q.Where(m => m.Role == MessageRole.User && m.Time >= at && m.Time <= until).OrderBy(m => m.Time).Take(1))
            .FirstOrDefault()?.Text;
    }

    public List<ThreadMessage> TopicMessages(long topicId, int lastN = 1000) =>
        Oldest(Messages(q => q.Where(m => m.TopicId == topicId).OrderByDescending(m => m.Id).Take(lastN)));

    /// <summary>A page of a conversation, oldest first, for the app (messages before <paramref name="beforeId"/>).</summary>
    public List<ThreadMessage> Page(long? beforeId, int limit, string conversation = Main)
    {
        var before = beforeId ?? long.MaxValue;
        return Oldest(Messages((q, db) => q.Where(m => m.Id < before && db.Topics.Any(t => t.Id == m.TopicId && t.Conversation == conversation))
            .OrderByDescending(m => m.Id).Take(limit)));
    }

    /// <summary>The thread since <paramref name="since"/>, oldest first (the last <paramref name="max"/>).</summary>
    public List<ThreadMessage> MessagesSince(DateTimeOffset since, int max) =>
        Oldest(Messages(q => q.Where(m => m.Time >= since).OrderByDescending(m => m.Id).Take(max)));

    /// <summary>When something was last said in the conversation.</summary>
    public DateTimeOffset? LastMessageTime(string conversation = Main)
    {
        using var db = Db();
        return db.Messages.Where(m => db.Topics.Any(t => t.Id == m.TopicId && t.Conversation == conversation))
            .OrderByDescending(m => m.Id).Select(m => (DateTimeOffset?)m.Time).FirstOrDefault();
    }

    private List<ThreadMessage> Messages(Func<IQueryable<StoredMessage>, IQueryable<StoredMessage>> query) => Messages((q, _) => query(q));

    private List<ThreadMessage> Messages(Func<IQueryable<StoredMessage>, LocalDb, IQueryable<StoredMessage>> query)
    {
        Withhold();
        using var db = Db();
        return [.. query(db.Messages.AsNoTracking(), db).AsEnumerable().Select(m => m.ToMessage())];
    }

    private static List<ThreadMessage> Oldest(List<ThreadMessage> newestFirst)
    {
        newestFirst.Reverse();
        return newestFirst;
    }

    // ---- turns: questions, until they're answered (Turns) ---------------------

    /// <summary>A question as kept. Text is empty once it's answered: then it's in the conversation.</summary>
    public sealed record KeptTurn(long Id, string Conversation, TurnStatus Status, long? MessageId, long? TopicId, string? Error, bool Side);

    /// <summary>Questions are remembered this long (so one sent again is recognised), answered or not.</summary>
    private static readonly TimeSpan TurnsKept = TimeSpan.FromDays(7);

    /// <summary>Saves a question that's about to be answered, and returns its turn's id.</summary>
    /// <param name="who">Whose it is. A guest's words aren't kept, even while they're being answered.</param>
    public long AddTurn(string conversation, string source, string text, string? key, bool side, Who who = Who.Owner)
    {
        var kept = Kept(null);
        lock (_gate)
        {
            using var db = Db();
            var old = DateTimeOffset.UtcNow - TurnsKept;
            db.Turns.Where(t => t.Created < old && t.Status != TurnStatus.Running).ExecuteDelete();
            var turn = new StoredTurn
            {
                Created = DateTimeOffset.UtcNow, Conversation = conversation, Source = source, Text = who == Who.Owner ? text : "",
                Status = TurnStatus.Running, ClientKey = key, Side = side, Person = who, Label = kept,
            };
            db.Turns.Add(turn);
            db.SaveChanges();
            return turn.Id;
        }
    }

    /// <summary>The turn a client already started under this key, or null.</summary>
    public long? TurnByKey(string key)
    {
        using var db = Db();
        return db.Turns.Where(t => t.ClientKey == key).Select(t => (long?)t.Id).FirstOrDefault();
    }

    public KeptTurn? Turn(long id)
    {
        using var db = Db();
        return db.Turns.Where(t => t.Id == id).Select(t => new KeptTurn(t.Id, t.Conversation, t.Status, t.MessageId, t.TopicId, t.Error, t.Side))
            .FirstOrDefault();
    }

    /// <summary>How a turn ended. Answered, its words are in the conversation and no longer kept here.</summary>
    public void EndTurn(long id, TurnStatus status, long? messageId, long? topicId, string? error)
    {
        lock (_gate)
        {
            using var db = Db();
            if (db.Turns.Find(id) is not { } turn)
            {
                return;
            }
            (turn.Status, turn.MessageId, turn.TopicId, turn.Error, turn.Ended) = (status, messageId, topicId, error, DateTimeOffset.UtcNow);
            if (status is TurnStatus.Done or TurnStatus.Stopped)
            {
                turn.Text = "";
            }
            db.SaveChanges();
        }
    }

    /// <summary>At Delta's start: what was still being answered when it stopped was cut off. Returns how many.</summary>
    public int InterruptTurns()
    {
        using var db = Db();
        var now = DateTimeOffset.UtcNow;
        return db.Turns.Where(t => t.Status == TurnStatus.Running)
            .ExecuteUpdate(s => s.SetProperty(t => t.Status, TurnStatus.Interrupted).SetProperty(t => t.Ended, now));
    }

    /// <summary>
    /// The conversation's questions without an answer, oldest first: being answered now, or cut off since
    /// <paramref name="since"/> with nothing said after them.
    /// </summary>
    public List<OpenTurn> OpenTurns(DateTimeOffset since, string conversation = Main)
    {
        Withhold();
        using var db = Db();
        var lastDone = db.Turns.Where(t => t.Conversation == conversation && t.Status == TurnStatus.Done).Max(t => (long?)t.Id) ?? 0;
        return [.. db.Turns
            .Where(t => t.Conversation == conversation && (t.Status == TurnStatus.Running
                || ((t.Status == TurnStatus.Failed || t.Status == TurnStatus.Interrupted) && t.Created >= since && t.Id > lastDone)))
            .OrderBy(t => t.Id)
            .Select(t => new OpenTurn(t.Id, t.Created, t.Text, t.Status, t.Error))];
    }

    [GeneratedRegex(@"[a-z0-9']+")]
    private static partial Regex WordRegex();

    private static readonly HashSet<string> StopWords =
    [
        "the", "and", "for", "are", "but", "not", "you", "your", "all", "any", "can", "had", "her", "was", "one", "our",
        "out", "has", "have", "him", "his", "how", "its", "may", "new", "now", "see", "two", "who", "did", "get", "got",
        "let", "say", "she", "too", "use", "what", "when", "where", "which", "why", "with", "that", "this", "from",
        "they", "them", "then", "there", "these", "those", "about", "would", "could", "should", "will", "just", "like",
        "want", "need", "tell", "know", "please", "delta", "today", "tomorrow", "yesterday", "does", "doing", "into",
    ];
}
