using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What of the log to read: every part that's given must match.</summary>
/// <param name="Item">An item's id, with <paramref name="Kind"/>: its own changes and those of its parts (a goal's milestones).</param>
public sealed record ChangeQuery(string? Kind = null, string? Item = null, ChangeBy? By = null, DateTimeOffset? From = null, DateTimeOffset? Before = null,
    string? Text = null, int Take = 40);

/// <summary>One field of a change, as the page shows it. <c>Type</c>: text, time, date, yesNo, list, number.</summary>
public sealed record ChangedField(string Field, string Type, JsonNode? Before, JsonNode? After);

/// <summary>A change, for the page. <c>Fixed</c>: why it can't be put back; <c>Undone</c>: it was, and still is.</summary>
public sealed record ChangeView(long Id, DateTimeOffset At, string Kind, string Title, string ItemId, string Name, ChangeAction Action,
    IReadOnlyList<ChangedField> Fields, bool Undone, long? Undoes, string? Fixed, string? Note, bool Erasable);

/// <summary>Everything one request, chat turn or pass changed. <c>More</c>: how many changes aren't in the list.</summary>
public sealed record ChangeGroup(string Group, DateTimeOffset At, ChangeBy By, string Via, string Device, string Why, IReadOnlyList<ChangeView> Changes, int More);

/// <summary>How putting something back went.</summary>
/// <param name="Conflicts">What has changed since: nothing was done, and it may be asked for again, knowing that.</param>
/// <param name="Left">What couldn't be put back, and why; the rest was.</param>
public sealed record RevertResult(bool Ok, string? Error = null, IReadOnlyList<string>? Conflicts = null, int Done = 0, IReadOnlyList<string>? Left = null, bool Missing = false);

/// <summary>Something logged that isn't a plain row: a settings file, or a setting its row only tells of.</summary>
public interface IChangeReverter
{
    string Kind { get; }

    /// <summary>What it's called for the reader.</summary>
    string Title { get; }

    /// <summary>What has changed since, in words; null when it's as the change left it.</summary>
    string? Conflict(StoredChange change);

    /// <summary>Puts it back. Null when that's done, else why not.</summary>
    string? Revert(StoredChange change);
}

/// <summary>Says when a logged row's change mustn't be put back, because the row isn't only the user's any more.</summary>
public interface IChangeGuard
{
    string Kind { get; }

    /// <summary>Why it can't be put back now; null when it can.</summary>
    string? Blocked(StoredChange change);
}

/// <summary>
/// The change log (docs/data.md, "The change log"): reads what the triggers wrote (<see cref="ChangeTriggers"/>), puts a change
/// back, and erases an item with its history. Putting back is itself logged, as a new change by the user: the log is never rewritten.
/// </summary>
public sealed class ChangeLog(DeltaOptions options, Feedback feedback, ILogger<ChangeLog> log, IServiceProvider? services = null)
{
    /// <summary>The most changes of one group a list carries.</summary>
    public const int MaxInGroup = 60;

    private const int MaxShown = 2000;

    private readonly Lock _gate = new();

    private IReadOnlyList<LoggedTable>? _tables;

    private IReadOnlyList<LoggedTable> Tables(LocalDb db) => _tables ??= ChangeTriggers.Tables(db);

    private IChangeReverter? Special(string kind) => services?.GetServices<IChangeReverter>().FirstOrDefault(r => r.Kind == kind);

    // ---- reading --------------------------------------------------------------

    /// <summary>Newest first, by group.</summary>
    public IReadOnlyList<ChangeGroup> List(ChangeQuery q)
    {
        using var db = LocalDb.Open(options);
        // What others hid from whoever asks isn't in it, nor is what tells of it.
        var hidden = HiddenSet.Of(options);
        var rows = db.Changes.AsNoTracking();
        foreach (var (kind, ids) in hidden.Logged())
        {
            rows = rows.Where(c => !(c.Kind == kind && ids.Contains(c.ItemId)) && !(c.ParentKind == kind && c.ParentId != null && ids.Contains(c.ParentId)));
        }
        if (q.Kind is { Length: > 0 } only)
        {
            rows = q.Item is { Length: > 0 } item
                ? rows.Where(c => (c.Kind == only && c.ItemId == item) || (c.ParentKind == only && c.ParentId == item))
                : rows.Where(c => c.Kind == only);
        }
        if (q.By is { } by)
        {
            rows = rows.Where(c => c.By == by);
        }
        if (q.From is { } from)
        {
            rows = rows.Where(c => c.At >= from);
        }
        if (q.Before is { } before)
        {
            rows = rows.Where(c => c.At < before);
        }
        if (q.Text?.Trim() is { Length: > 0 } text)
        {
            rows = rows.Where(c => EF.Functions.Like(c.Name, "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%", "\\"));
        }
        var groups = rows.GroupBy(c => c.Group).Select(g => new { g.Key, Last = g.Max(c => c.Id), Count = g.Count() })
            .OrderByDescending(g => g.Last).Take(Math.Clamp(q.Take, 1, 100)).ToList();
        var answer = new List<ChangeGroup>();
        foreach (var g in groups)
        {
            var changes = rows.Where(c => c.Group == g.Key).OrderByDescending(c => c.Id).Take(MaxInGroup).ToList();
            var more = g.Count - changes.Count;
            changes.RemoveAll(c => hidden.Tells(c.Name));
            if (changes.Count == 0)
            {
                continue;
            }
            var ids = changes.Select(c => c.Id).ToList();
            var undone = Undone(db, ids);
            var first = changes[0];
            answer.Add(new ChangeGroup(g.Key, first.At, first.By, first.Via, first.Device, first.Why,
                [.. changes.Select(c => View(db, c, undone.Contains(c.Id)))], more));
        }
        return answer;
    }

    /// <summary>The kinds that are logged here, for the page's filter.</summary>
    public IReadOnlyList<(string Kind, string Title)> Kinds()
    {
        using var db = LocalDb.Open(options);
        return [.. Tables(db).Select(t => (t.Logged.Kind, t.Logged.Title))
            .Concat(services?.GetServices<IChangeReverter>().Select(r => (r.Kind, r.Title)) ?? []).DistinctBy(k => k.Item1).OrderBy(k => k.Item2, StringComparer.Ordinal)];
    }

    /// <summary>Those put back by a change that wasn't itself put back.</summary>
    private static HashSet<long> Undone(LocalDb db, List<long> ids)
    {
        var by = db.Changes.Where(u => u.Undoes != null && ids.Contains(u.Undoes.Value)).Select(u => new { u.Id, Of = u.Undoes!.Value }).ToList();
        if (by.Count == 0)
        {
            return [];
        }
        var again = Undone(db, [.. by.Select(u => u.Id)]);
        // The latest says how it stands: put back, put back again (redone), put back once more.
        return [.. by.GroupBy(u => u.Of).Where(g => !again.Contains(g.Max(u => u.Id))).Select(g => g.Key)];
    }

    private ChangeView View(LocalDb db, StoredChange c, bool undone)
    {
        var table = Tables(db).FirstOrDefault(t => t.Logged.Kind == c.Kind);
        var special = Special(c.Kind);
        var fields = new List<ChangedField>();
        var (before, after) = (Parse(c.Before), Parse(c.After));
        foreach (var name in before.Select(p => p.Key).Union(after.Select(p => p.Key)))
        {
            var column = table?.Columns.FirstOrDefault(x => x.Name == name);
            if (name.StartsWith('_') || column?.Quiet == true || (table is not null && column is null) || table?.Keys.Any(k => k.Name == name) == true)
            {
                continue;
            }
            var (type, was) = Shown(column?.Type, before[name]);
            var (_, now) = Shown(column?.Type, after[name]);
            // A new item's empty fields say nothing.
            if (c.Action != ChangeAction.Changed && Empty(was) && Empty(now))
            {
                continue;
            }
            fields.Add(new ChangedField(Words(name), type, was, now));
        }
        return new ChangeView(c.Id, c.At, c.Kind, table?.Logged.Title ?? special?.Title ?? Words(c.Kind), c.ItemId, c.Name, c.Action, fields, undone, c.Undoes,
            Why(c, table, special), c.Action == ChangeAction.Deleted ? table?.Logged.NotRestored : null, table?.Logged.Erasable == true && c.Action != ChangeAction.Erased);
    }

    /// <summary>Why a change can't be put back, whatever has happened since; null when it can.</summary>
    private static string? Why(StoredChange c, LoggedTable? table, IChangeReverter? special) =>
        c.Action == ChangeAction.Erased ? "It was erased for good."
        : special is not null ? null
        : table is null ? "Delta doesn't keep this kind of item any more."
        : table.Logged.Fixed ?? (c.Action == ChangeAction.Deleted ? table.Logged.DeletedForGood : null);

    private static bool Empty(JsonNode? value) => value is null || value.ToJsonString() is "\"\"" or "[]";

    /// <summary>A stored value as the page shows it: kinds in words, a flag as true or false, a list as a list.</summary>
    private static (string Type, JsonNode? Value) Shown(Type? type, JsonNode? stored)
    {
        var text = stored is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (type == typeof(bool))
        {
            return ("yesNo", stored is null ? null : JsonValue.Create(stored.ToJsonString() is "1" or "true"));
        }
        if (type?.IsEnum == true)
        {
            return ("text", text is null ? null : JsonValue.Create(Words(text)));
        }
        if (type == typeof(DateTimeOffset) || type == typeof(WallTime))
        {
            return ("time", stored?.DeepClone());
        }
        if (type == typeof(DateOnly))
        {
            return ("date", stored?.DeepClone());
        }
        if (text is { Length: > 1 } && text[0] is '[' or '{' && type != typeof(string))
        {
            try
            {
                return ("list", JsonNode.Parse(text!));
            }
            catch (JsonException)
            {
                // text that only looks like it
            }
        }
        return (text is null && stored is not null ? "number" : "text", text is { Length: > MaxShown } ? JsonValue.Create(Quarantine.Clip(text, MaxShown)) : stored?.DeepClone());
    }

    /// <summary>"TargetDate" and "Address_Street" as words: "Target date", "Street".</summary>
    private static string Words(string name)
    {
        name = name[(name.LastIndexOf('_') + 1)..];
        var words = new System.Text.StringBuilder();
        foreach (var c in name)
        {
            words.Append(words.Length == 0 ? char.ToUpperInvariant(c) : char.IsUpper(c) ? $" {char.ToLowerInvariant(c)}" : c.ToString());
        }
        return words.ToString();
    }

    private static JsonObject Parse(string? json) => json is null ? [] : JsonNode.Parse(json) as JsonObject ?? [];

    // ---- putting back ---------------------------------------------------------

    /// <summary>Puts one change back. <paramref name="force"/>: even though it changed since.</summary>
    public RevertResult Revert(long id, bool force = false) => Revert(c => c.Id == id, force);

    /// <summary>Puts back everything a request, chat turn or pass changed here.</summary>
    public RevertResult RevertGroup(string group, bool force = false) => Revert(c => c.Group == group, force);

    private RevertResult Revert(System.Linq.Expressions.Expression<Func<StoredChange, bool>> which, bool force)
    {
        // The user's, even from a background flow; each change put back says which it undoes.
        using var scope = ChangeScope.Current is null or { By: ChangeBy.Delta } ? ChangeScope.Begin(ChangeBy.You, "") : null;
        var current = ChangeScope.Current!;
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        var put = new List<StoredChange>();
        var (conflicts, left) = (new List<string>(), new List<string>());
        lock (_gate)
        {
            using var db = LocalDb.Open(options);
            var changes = db.Changes.AsNoTracking().Where(which).OrderByDescending(c => c.Id).ToList();
            var hidden = HiddenSet.Of(options);
            var kept = hidden.Logged().ToDictionary(k => k.Kind, k => k.Ids);
            changes.RemoveAll(c => kept.GetValueOrDefault(c.Kind)?.Contains(c.ItemId) == true || c.ParentId is { } parent && kept.GetValueOrDefault(c.ParentKind ?? "")?.Contains(parent) == true
                || hidden.Tells(c.Name));  // hidden from whoever asks: it isn't there
            if (changes.Count == 0)
            {
                return new RevertResult(false, "There's no such change any more.", Missing: true);
            }
            var undone = Undone(db, [.. changes.Select(c => c.Id)]);
            var plain = new List<(StoredChange Change, LoggedTable Table)>();
            var special = new List<(StoredChange Change, IChangeReverter By)>();
            foreach (var c in changes.Where(c => !undone.Contains(c.Id)))
            {
                var table = Tables(db).FirstOrDefault(t => t.Logged.Kind == c.Kind);
                var by = Special(c.Kind);
                if ((Why(c, table, by) ?? services?.GetServices<IChangeGuard>().FirstOrDefault(g => g.Kind == c.Kind)?.Blocked(c)) is { } why)
                {
                    left.Add($"{Called(c, table)}: {why}");
                }
                else if (by is not null)
                {
                    special.Add((c, by));
                    if (by.Conflict(c) is { } since)
                    {
                        conflicts.Add(since);
                    }
                }
                else
                {
                    plain.Add((c, table!));
                }
            }
            if (plain.Count + special.Count == 0)
            {
                return new RevertResult(false, left.Count > 0 ? left[0] : "It was put back already.");
            }
            try
            {
                using var transaction = db.Database.BeginTransaction();
                db.Database.ExecuteSqlRaw("PRAGMA defer_foreign_keys = ON");  // a goal and its milestones come back in either order
                var connection = (SqliteConnection)db.Database.GetDbConnection();
                var ids = changes.Select(c => c.Id).ToHashSet();
                foreach (var (c, table) in plain)
                {
                    current.Undoes = c.Id;
                    if (Put(db, connection, c, table, ids, conflicts, left))
                    {
                        put.Add(c);
                    }
                }
                if (conflicts.Count > 0 && !force)
                {
                    return new RevertResult(false, "It has changed since.", [.. conflicts.Distinct().Take(12)]);
                }
                transaction.Commit();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                log.LogInformation("A change couldn't be put back: {Message}", ex.Message);
                return new RevertResult(false, ex.Message.Contains("FOREIGN KEY", StringComparison.Ordinal)
                    ? "What it belongs to is gone. Bring that back first."
                    : "There's another one like it now, so it can't come back beside it.");
            }
            finally
            {
                current.Undoes = null;
            }
            foreach (var (c, by) in special)
            {
                current.Undoes = c.Id;
                try
                {
                    if (by.Revert(c) is { } why)
                    {
                        left.Add(why);
                    }
                    else
                    {
                        put.Add(c);
                    }
                }
                finally
                {
                    current.Undoes = null;
                }
            }
        }
        foreach (var c in put.Where(c => c.By != ChangeBy.You && c.Undoes is null))
        {
            // What Delta did and the user undid is what it learns from. An item that can be withheld is told of without its words.
            feedback.Record(FeedbackKind.Change, $"{c.Kind}:{c.ItemId}", FeedbackSignal.Undo,
                $"{(c.Via.Length > 0 ? c.Via : "Delta")} {c.Action.Words()} {c.Kind}{(c.Label is null ? $" \"{c.Name}\"" : "")}", current.Via);
        }
        kinds.UnionWith(put.Select(c => c.Kind));
        Refresh(kinds);
        return put.Count > 0 ? new RevertResult(true, Done: put.Count, Left: left)
            : new RevertResult(false, left.Count > 0 ? left[0] : "It's already as it was.");
    }

    private static string Called(StoredChange c, LoggedTable? table) =>
        c.Name.Length > 0 && c.Name != c.ItemId ? $"“{Quarantine.Clip(c.Name, 80)}”" : table?.Logged.Title ?? Words(c.Kind);

    /// <summary>Puts one row back as it was. False when there was nothing to do, or it couldn't be (then it's in <paramref name="left"/>).</summary>
    private bool Put(LocalDb db, SqliteConnection connection, StoredChange c, LoggedTable table, HashSet<long> together, List<string> conflicts, List<string> left)
    {
        var name = Called(c, table);
        var row = Row(connection, c.ItemId, table);
        switch (c.Action)
        {
            case ChangeAction.Created:
                if (row is null)
                {
                    return false;
                }
                if (db.Changes.Any(x => x.Id > c.Id && !together.Contains(x.Id)
                    && ((x.Kind == c.Kind && x.ItemId == c.ItemId) || (x.ParentKind == c.Kind && x.ParentId == c.ItemId))
                    && x.Group != ChangeScope.Current!.Group))
                {
                    conflicts.Add($"{name} has been changed since it was made. Undoing this deletes it.");
                }
                return Run(connection, $"DELETE FROM \"{table.Table}\" WHERE {table.KeySql($"\"{table.Table}\"")} = $key", c.ItemId, []) > 0;

            case ChangeAction.Deleted:
                if (row is not null)
                {
                    return false;
                }
                var was = Columns(Parse(c.Before), table);
                return Run(connection, $"INSERT INTO \"{table.Table}\" ({string.Join(", ", was.Select(p => $"\"{p.Key}\""))}) "
                    + $"VALUES ({string.Join(", ", was.Select((_, i) => $"$v{i}"))})", c.ItemId, [.. was.Select(p => p.Value)]) > 0;

            default:
                if (row is null)
                {
                    left.Add($"{name} was deleted since.");
                    return false;
                }
                var (before, after) = (Columns(Parse(c.Before), table), Parse(c.After));
                if (before.All(p => Same(row[p.Key], p.Value)))
                {
                    return false;
                }
                foreach (var column in table.Columns.Where(x => !x.Quiet && before.ContainsKey(x.Name) && !Same(row[x.Name], after[x.Name])))
                {
                    var now = Shown(column.Type, row[column.Name]).Value;
                    conflicts.Add($"{name}: {Words(column.Name).ToLowerInvariant()} is {(Empty(now) ? "empty" : $"“{Quarantine.Clip(Text(now!), 80)}”")} now.");
                }
                return Run(connection, $"UPDATE \"{table.Table}\" SET {string.Join(", ", before.Select((p, i) => $"\"{p.Key}\" = $v{i}"))} "
                    + $"WHERE {table.KeySql($"\"{table.Table}\"")} = $key", c.ItemId, [.. before.Select(p => p.Value)]) > 0;
        }
    }

    private static string Text(JsonNode value) => value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();

    /// <summary>What was kept of a row, less any column the table no longer has.</summary>
    private static Dictionary<string, JsonNode?> Columns(JsonObject kept, LoggedTable table) =>
        kept.Where(p => table.Columns.Any(c => c.Name == p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    private static bool Same(JsonNode? a, JsonNode? b) => (a?.ToJsonString() ?? "null") == (b?.ToJsonString() ?? "null");

    private static JsonObject? Row(SqliteConnection connection, string key, LoggedTable table)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {table.AllSql($"\"{table.Table}\"")} FROM \"{table.Table}\" WHERE {table.KeySql($"\"{table.Table}\"")} = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() is string json ? Parse(json) : null;
    }

    private static bool Exists(SqliteConnection connection, LoggedTable table, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT EXISTS (SELECT 1 FROM \"{table.Table}\" WHERE {table.KeySql($"\"{table.Table}\"")} = $key)";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() is 1L;
    }

    private static int Run(SqliteConnection connection, string sql, string key, IReadOnlyList<JsonNode?> values)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        if (sql.Contains("$key", StringComparison.Ordinal))
        {
            cmd.Parameters.AddWithValue("$key", key);
        }
        for (var i = 0; i < values.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$v{i}", Stored(values[i]));
        }
        return cmd.ExecuteNonQuery();
    }

    /// <summary>A kept value as SQLite had it: text, a whole number or a fraction.</summary>
    private static object Stored(JsonNode? value) => value switch
    {
        null => DBNull.Value,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ when long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
        _ => double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture),
    };

    /// <summary>What reads a table once and keeps it reads it again; what goes to Delta's picture goes now.</summary>
    private void Refresh(IReadOnlySet<string> kinds)
    {
        if (kinds.Count == 0 || services is null)
        {
            return;
        }
        if (kinds.Contains("toolPhrase"))
        {
            services.GetService<ToolVocabulary>()?.InvalidateCache();
        }
        if (kinds.Contains("modelRoute"))
        {
            services.GetService<ComputeRouter>()?.InvalidateCache();
        }
        if (kinds.Overlaps(["you", "address", "postOffice", "yourEmail"]) && services.GetService<YouStore>() is { } you)
        {
            options.You = you.Load();
        }
        services.GetService<Delta.Agent.Picture.Publisher>()?.Poke();
    }

    // ---- erasing --------------------------------------------------------------

    /// <summary>
    /// Erases an item's history for good, and (<paramref name="item"/>) the item: overwritten in the file, not left in free
    /// pages. The log keeps that something of its kind was erased and when, not what. Null when done, else why not. Copies made
    /// before a migration (<see cref="DataContext.BackupFolder"/>) aren't touched.
    /// </summary>
    public string? Erase(string kind, string itemId, bool item)
    {
        lock (_gate)
        {
            using var db = LocalDb.Open(options);
            if (Tables(db).FirstOrDefault(t => t.Logged.Kind == kind) is not { } table)
            {
                return "There's nothing of that kind to erase.";
            }
            if (!table.Logged.Erasable)
            {
                return "That can't be erased: it's part of the record of what happened.";
            }
            bool erased;
            using (ChangeScope.Unlogged())
            {
                using var transaction = db.Database.BeginTransaction();
                var connection = (SqliteConnection)db.Database.GetDbConnection();
                var its = db.Changes.Where(c => (c.Kind == kind && c.ItemId == itemId) || (c.ParentKind == kind && c.ParentId == itemId));
                var groups = its.Select(c => c.Group).Distinct().ToList();
                var parts = its.Where(c => c.Kind != kind).Select(c => new { c.Kind, c.ItemId }).Distinct().AsEnumerable().Select(p => $"{p.Kind}:{p.ItemId}").ToList();
                var gone = its.Where(c => c.Action != ChangeAction.Erased).ExecuteDelete();
                if (item)
                {
                    gone += Run(connection, $"DELETE FROM \"{table.Table}\" WHERE {table.KeySql($"\"{table.Table}\"")} = $key", itemId, []);
                }
                // Also one deleted before, whose history is what's left of it.
                if (long.TryParse(itemId, System.Globalization.CultureInfo.InvariantCulture, out var number) && (item || !Exists(connection, table, itemId)))
                {
                    Curation.Forget(db, kind, number);
                }
                erased = gone > 0;
                // What a job said about its pass may name it.
                db.Changes.Where(c => groups.Contains(c.Group) && c.Why != "").ExecuteUpdate(s => s.SetProperty(c => c.Why, ""));
                var subjects = parts.Append($"{kind}:{itemId}").ToList();
                db.Feedback.Where(f => f.Kind == FeedbackKind.Change && subjects.Contains(f.Subject)).ExecuteDelete();
                transaction.Commit();
            }
            if (!erased)
            {
                return "There's nothing of it left to erase.";
            }
            using (ChangeScope.Current is null ? ChangeScope.Begin(ChangeBy.You, "") : null)
            {
                var by = ChangeScope.Current!;
                db.Changes.Add(new StoredChange
                {
                    At = DateTimeOffset.UtcNow, Group = by.Group, By = by.By, Via = by.Via, Device = by.Device, Kind = kind, ItemId = itemId, Action = ChangeAction.Erased,
                });
                db.SaveChanges();
            }
            if (kind == "memory")
            {
                TopicSearch.Purge(db);
            }
            db.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE)");  // overwritten where it was (secure_delete), the write-ahead log too
        }
        Refresh(new HashSet<string> { kind });
        return null;
    }

    // ---- what isn't a row -----------------------------------------------------

    /// <summary>A change to something kept outside the database (a settings file), for the log.</summary>
    public static void Record(DeltaOptions options, string kind, string itemId, string name, JsonObject before, JsonObject after)
    {
        var changed = before.Select(p => p.Key).Union(after.Select(p => p.Key)).Where(k => !Same(before[k], after[k])).ToList();
        if (changed.Count == 0)
        {
            return;
        }
        JsonObject Of(JsonObject all) => new(changed.Select(k => KeyValuePair.Create(k, all[k]?.DeepClone())));
        using var alone = ChangeScope.Current is null ? ChangeScope.Begin(ChangeBy.Delta, "") : null;
        var by = ChangeScope.Current!;
        using var db = LocalDb.Open(options);
        db.Changes.Add(new StoredChange
        {
            At = DateTimeOffset.UtcNow, Group = by.Group, By = by.By, Via = by.Via, Device = by.Device, Why = by.Why, Undoes = by.Undoes, Kind = kind, ItemId = itemId,
            Name = name, Action = ChangeAction.Changed, Before = Of(before).ToJsonString(), After = Of(after).ToJsonString(),
        });
        db.SaveChanges();
    }

    /// <summary>The kept values of <paramref name="json"/>, for a reverter.</summary>
    public static JsonObject Values(string? json) => Parse(json);
}
