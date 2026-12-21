using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Delta.Agent.Data;

/// <summary>
/// What every one of Delta's databases has in common (docs/data.md): SQLite in one file, the connection settings
/// (<see cref="SqlitePragmas"/>), and the conventions for how values are stored, so every context stores a time, a date or a
/// kind the same way. Each context's <see cref="DbSet{TEntity}"/>s say what it has; the tables every process keeps its own
/// rows of are on <see cref="LocalDb"/>, which Delta's and an engine's databases both are.
/// </summary>
public abstract class DataContext(string path) : DbContext
{
    /// <summary>The database's file.</summary>
    public string Path { get; } = path;

    /// <summary>How long a command waits for another connection's write to finish before it gives up, in seconds.</summary>
    public const int BusySeconds = 30;

    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseSqlite(ConnectionString(Path)).AddInterceptors(SqlitePragmas.Instance);

    /// <summary>The connection string every context and the conversion use for a file.</summary>
    public static string ConnectionString(string path) =>
        new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = BusySeconds, Pooling = true }.ToString();

    protected override void ConfigureConventions(ModelConfigurationBuilder conventions)
    {
        // An instant is stored in UTC, ISO 8601 with seven decimals ("2026-12-14T06:11:16.0000000+00:00"): one width and
        // one offset, so comparing the text compares the times.
        conventions.Properties<DateTimeOffset>().HaveConversion<UtcInstant>();
        // A time as booked, on the venue's clock: its text ("2026-12-01T10:00", "2026-12-01").
        conventions.Properties<WallTime>().HaveConversion<WallTimeText>();
        // A list of values with no identity of their own: JSON in one column.
        conventions.Properties<List<TripNote>>().HaveConversion<JsonColumn<List<TripNote>>, JsonColumnComparer<List<TripNote>>>();
        conventions.Properties<LoopLabel>().HaveConversion<JsonColumn<LoopLabel>, JsonColumnComparer<LoopLabel>>();
        conventions.Properties<List<ContactRelation>>().HaveConversion<JsonColumn<List<ContactRelation>>, JsonColumnComparer<List<ContactRelation>>>();
        conventions.Properties<List<NoticeItem>>().HaveConversion<JsonColumn<List<NoticeItem>>, JsonColumnComparer<List<NoticeItem>>>();
        conventions.Properties<List<NoticeAction>>().HaveConversion<JsonColumn<List<NoticeAction>>, JsonColumnComparer<List<NoticeAction>>>();
        conventions.Properties<PatternParams>().HaveConversion<JsonColumn<PatternParams>, JsonColumnComparer<PatternParams>>();
        conventions.Properties<DetailProposal>().HaveConversion<JsonColumn<DetailProposal>, JsonColumnComparer<DetailProposal>>();
        conventions.Properties<List<PlaceKind>>().HaveConversion<JsonColumn<List<PlaceKind>>, JsonColumnComparer<List<PlaceKind>>>();
        conventions.Properties<List<BriefItem>>().HaveConversion<JsonColumn<List<BriefItem>>, JsonColumnComparer<List<BriefItem>>>();
        conventions.Properties<List<BriefPart>>().HaveConversion<JsonColumn<List<BriefPart>>, JsonColumnComparer<List<BriefPart>>>();
        // A picture record's structure and content, and a command, as the workspace sent them: JSON whose shape is theirs.
        conventions.Properties<System.Text.Json.Nodes.JsonObject>().HaveConversion<JsonColumn<System.Text.Json.Nodes.JsonObject>,
            JsonColumnComparer<System.Text.Json.Nodes.JsonObject>>();
        conventions.Properties<Delta.Agent.Picture.ItemCommand>().HaveConversion<JsonColumn<Delta.Agent.Picture.ItemCommand>,
            JsonColumnComparer<Delta.Agent.Picture.ItemCommand>>();
        // A workspace's answer waiting to be delivered, as it goes (signed: kept exactly).
        conventions.Properties<Delta.Workspaces.SpokeAnswer>().HaveConversion<JsonColumn<Delta.Workspaces.SpokeAnswer>,
            JsonColumnComparer<Delta.Workspaces.SpokeAnswer>>();
        // Whose something is: its compartments, a JSON list in order (one label, one text, so equal labels compare equal).
        conventions.Properties<Delta.Agent.Compartments.Label>().HaveConversion<LabelText>();
        // A kind or status is stored by its C# name ("BillDue").
        conventions.Properties<Enum>().HaveConversion<string>();
        // Values with no identity of their own, stored in the columns of whatever holds them (Point_Lat, Point_Lon).
        conventions.ComplexProperties<GeoPoint>();
        conventions.ComplexProperties<Route>();
        conventions.ComplexProperties<FlightState>();
        conventions.ComplexProperties<PostalAddress>();
        // A signature over a sealing key or a workspace, kept exactly as it was made (its time is text: it was signed).
        conventions.ComplexProperties<Delta.Sealing.KeySignature>();
    }

    /// <summary>A <see cref="DateTimeOffset"/> as its UTC text, read back in this machine's time zone (what the code shows).</summary>
    private sealed class UtcInstant() : ValueConverter<DateTimeOffset, string>(
        t => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime());

    /// <summary>A value as its JSON (camelCase, kinds by name).</summary>
    private sealed class JsonColumn<T>() : ValueConverter<T, string>(
        v => System.Text.Json.JsonSerializer.Serialize(v, System.Text.Json.JsonSerializerOptions.Web),
        s => System.Text.Json.JsonSerializer.Deserialize<T>(s, System.Text.Json.JsonSerializerOptions.Web)!);

    /// <summary>Compares (and snapshots) such a value by its JSON, so a change inside it is saved.</summary>
    private sealed class JsonColumnComparer<T>() : Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<T>(
        (a, b) => System.Text.Json.JsonSerializer.Serialize(a, System.Text.Json.JsonSerializerOptions.Web)
            == System.Text.Json.JsonSerializer.Serialize(b, System.Text.Json.JsonSerializerOptions.Web),
        v => System.Text.Json.JsonSerializer.Serialize(v, System.Text.Json.JsonSerializerOptions.Web).GetHashCode(StringComparison.Ordinal),
        v => System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(v, System.Text.Json.JsonSerializerOptions.Web),
            System.Text.Json.JsonSerializerOptions.Web)!);

    private sealed class LabelText() : ValueConverter<Delta.Agent.Compartments.Label, string>(
        l => LabelJson(l),
        s => Delta.Agent.Compartments.Label.Of(System.Text.Json.JsonSerializer.Deserialize<string[]>(s, System.Text.Json.JsonSerializerOptions.Web)!));

    private static string LabelJson(Delta.Agent.Compartments.Label label) =>
        System.Text.Json.JsonSerializer.Serialize(label.Parts.Order(StringComparer.Ordinal).ToArray(), System.Text.Json.JsonSerializerOptions.Web);

    private sealed class WallTimeText() : ValueConverter<WallTime, string>(
        t => t.ToString(),
        s => WallTime.Parse(s)!.Value);

    private static readonly ConcurrentDictionary<string, Lazy<bool>> Migrated = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Brings the file up to this context's latest migration, once per file in this process: on start (each process
    /// migrates its own databases before anything runs) and, as a guard, on first use.
    /// </summary>
    protected static T Ready<T>(T db) where T : DataContext
    {
        var path = System.IO.Path.GetFullPath(db.Path);
        _ = Migrated.GetOrAdd($"{typeof(T).Name}|{path}", _ => new Lazy<bool>(() =>
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            BackUpBeforeMigrating(db, path);
            if (db is LocalDb && File.Exists(path) && db.Database.GetPendingMigrations().Any())
            {
                ChangeTriggers.Remove(db);
            }
            db.Database.Migrate();
            if (db is LocalDb)
            {
                ChangeTriggers.Install(db);
            }
            return true;
        })).Value;
        return db;
    }

    /// <summary>
    /// Where a process keeps copies of its own databases (before the conversion, before a migration), beside them. Not
    /// <c>backups\</c>: in Delta's folder that one is Delta Host's (Delta's database before a move into a workspace, which
    /// Delta mustn't read), so Delta can't write in it.
    /// </summary>
    public const string BackupFolder = "database-backups";

    /// <summary>
    /// A database that has data, about to take a migration, is copied whole into <see cref="BackupFolder"/> beside it first
    /// (<c>delta.db.before-20270101000000_Name</c>): a migration that goes wrong, or changes data in a way that turns out
    /// wrong, can be undone. A new file (no migrations yet) has nothing to keep.
    /// </summary>
    private static void BackUpBeforeMigrating(DataContext db, string path)
    {
        if (!File.Exists(path) || !db.Database.GetAppliedMigrations().Any() || db.Database.GetPendingMigrations().FirstOrDefault() is not { } next)
        {
            return;
        }
        var backups = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, BackupFolder);
        Directory.CreateDirectory(backups);
        var stamp = System.IO.Path.Combine(backups, $"{System.IO.Path.GetFileName(path)}.before-{next}");
        var backup = stamp;
        for (var n = 2; File.Exists(backup); n++)
        {
            backup = $"{stamp}-{n}";  // never over an earlier one
        }
        db.Database.ExecuteSql($"VACUUM INTO {backup}");  // one consistent file, whatever is in the WAL
    }

    /// <summary>Forgets which files were migrated (a test that deletes its folder and starts again with the same path).</summary>
    public static void ForgetMigrated() => Migrated.Clear();
}
