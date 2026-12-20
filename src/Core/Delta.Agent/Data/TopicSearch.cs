using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Delta.Agent.Data;

/// <summary>
/// Full-text search over packaged topics (title, summary, facts, open items), ranked by bm25: an FTS5 table EF Core
/// doesn't model (docs/data.md, "What EF Core doesn't model"). It's created in each context's migration together with the
/// triggers that keep it in step with <c>Topics</c>, so every change to a topic is reflected, a bulk update too; a topic
/// is in it while it's packaged and not withheld. Its facts and open items are indexed as their words, not as JSON.
/// </summary>
public static class TopicSearch
{
    /// <summary>A topic withheld from Delta's model keeps its place under this title, and leaves the search.</summary>
    public const string WithheldTitle = "(withheld)";

    private const string Row = """
        SELECT NEW.Id, NEW.Title, NEW.Summary,
            (SELECT group_concat(value, char(10)) FROM json_each(NEW.Facts)),
            (SELECT group_concat(value, char(10)) FROM json_each(NEW.OpenItems))
        WHERE NEW.Packaged AND NEW.Title IS NOT '
        """ + WithheldTitle + "'";

    /// <summary>Creates the search and its triggers (after <c>Topics</c>), filled from what's there.</summary>
    public static void Create(MigrationBuilder migration)
    {
        migration.Sql("CREATE VIRTUAL TABLE TopicSearch USING fts5(Title, Summary, Facts, OpenItems, tokenize = 'porter');");
        migration.Sql($"""
            CREATE TRIGGER TopicSearchInsert AFTER INSERT ON Topics
            BEGIN
                INSERT INTO TopicSearch (rowid, Title, Summary, Facts, OpenItems) {Row};
            END;
            """);
        migration.Sql($"""
            CREATE TRIGGER TopicSearchUpdate AFTER UPDATE OF Title, Summary, Facts, OpenItems, Packaged ON Topics
            BEGIN
                DELETE FROM TopicSearch WHERE rowid = OLD.Id;
                INSERT INTO TopicSearch (rowid, Title, Summary, Facts, OpenItems) {Row};
            END;
            """);
        migration.Sql("""
            CREATE TRIGGER TopicSearchDelete AFTER DELETE ON Topics
            BEGIN
                DELETE FROM TopicSearch WHERE rowid = OLD.Id;
            END;
            """);
    }

    public static void Drop(MigrationBuilder migration)
    {
        migration.Sql("DROP TRIGGER IF EXISTS TopicSearchInsert;");
        migration.Sql("DROP TRIGGER IF EXISTS TopicSearchUpdate;");
        migration.Sql("DROP TRIGGER IF EXISTS TopicSearchDelete;");
        migration.Sql("DROP TABLE IF EXISTS TopicSearch;");
    }

    /// <summary>The packaged topics that match any of <paramref name="terms"/>, best first.</summary>
    public static List<StoredTopic> Find(LocalDb db, IReadOnlyCollection<string> terms, int count)
    {
        if (terms.Count == 0)
        {
            return [];
        }
        // Each term quoted: FTS5 reads it as a word, never as query syntax.
        var match = string.Join(" OR ", terms.Select(t => $"\"{t.Replace("\"", "\"\"", StringComparison.Ordinal)}\""));
        return [.. db.Topics.FromSql($"""
            SELECT t.* FROM TopicSearch s JOIN Topics t ON t.Id = s.rowid
            WHERE TopicSearch MATCH {match} ORDER BY bm25(TopicSearch) LIMIT {count}
            """).AsNoTracking().AsEnumerable()];
    }

    /// <summary>
    /// After withholding: the search's deleted entries are merged away (FTS5 keeps a deleted entry's words until its
    /// segments are merged), and the log written back, so what was withheld is gone from the file.
    /// </summary>
    public static void Purge(LocalDb db)
    {
        db.Database.ExecuteSql($"INSERT INTO TopicSearch(TopicSearch) VALUES('optimize')");
        db.Database.ExecuteSql($"PRAGMA wal_checkpoint(TRUNCATE)");
    }
}
