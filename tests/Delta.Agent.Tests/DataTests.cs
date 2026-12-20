using System.Reflection;
using System.Text.Json.Serialization;
using Xunit;
using Delta.Agent;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Tests;

/// <summary>What every database has in common (docs/data.md): which process opens which, and how values are stored.</summary>
public sealed class DataTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-data-" + Guid.NewGuid().ToString("N"));

    public DataTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // still held by a pooled connection being closed; the temp folder is cleaned later
        }
    }

    [Theory]
    [InlineData("not_a_thing", "notAThing")]
    [InlineData("notAThing", "notAThing")]
    [InlineData("Money_Emails", "moneyEmails")]
    [InlineData("spending-by-month", "spendingByMonth")]
    [InlineData("done", "done")]
    public void ANameIsInCamelCaseHoweverItsWritten(string name, string camel) => Assert.Equal(camel, EnumText.Camel(name));

    [Theory]
    [InlineData("keep", true)]
    [InlineData("turnDown", false)]
    [InlineData("turn_down", false)]
    [InlineData("maybe", null)]
    public void ASuggestionsAnswerIsReadHoweverItsWritten(string answer, bool? keeps) =>
        Assert.Equal(keeps, new SuggestionAnswer(answer, null).Keeps);

    [Fact]
    public void EveryKindGoesOutByItsCamelCaseName()
    {
        var missing = typeof(DeltaOptions).Assembly.GetTypes()
            .Where(t => t.IsEnum && t.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType != typeof(CamelCaseEnum<>).MakeGenericType(t))
            .Select(t => t.FullName);

        Assert.Empty(missing);
    }

    [Fact]
    public void EachProcessOpensOnlyItsOwnDatabase()
    {
        var engine = new DeltaOptions { DataDirectory = Path.Combine(_dir, "workspace"), Engine = true };
        var delta = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false };

        using (EngineDb.Open(engine))
        using (DeltaDb.Open(delta))
        {
        }
        Assert.Throws<InvalidOperationException>(() => DeltaDb.Open(engine));
        Assert.Throws<InvalidOperationException>(() => EngineDb.Open(delta));
        using var local = LocalDb.Open(engine);
        Assert.IsType<EngineDb>(local);
    }

    [Fact]
    public void DeltasAndAnEnginesDatabasesShareOnlyTheTablesEveryProcessKeeps()
    {
        using var engineDb = new EngineDb(Path.Combine(_dir, "engine.db"));
        using var deltaDb = new DeltaDb(Path.Combine(_dir, "delta.db"));
        var local = typeof(LocalDb).GetProperties().Where(p => p.DeclaringType == typeof(LocalDb)).Select(p => p.PropertyType.GetGenericArguments()[0]);

        var both = engineDb.Model.GetEntityTypes().Select(e => e.ClrType).Intersect(deltaDb.Model.GetEntityTypes().Select(e => e.ClrType));
        Assert.Equal(local.OrderBy(t => t.FullName), both.OrderBy(t => t.FullName));
    }

    [Fact]
    public void EveryModelMatchesItsMigrations()
    {
        using var engineDb = new EngineDb(Path.Combine(_dir, "engine.db"));
        using var deltaDb = new DeltaDb(Path.Combine(_dir, "delta.db"));

        Assert.False(engineDb.Database.HasPendingModelChanges(), "EngineDb's model changed: add a migration.");
        Assert.False(deltaDb.Database.HasPendingModelChanges(), "DeltaDb's model changed: add a migration.");
    }

    [Fact]
    public void AnInstantIsStoredInUtcAndReadBackInLocalTime()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true };
        var created = new DateTimeOffset(2026, 12, 14, 22, 11, 16, TimeSpan.FromHours(-8));
        using (var db = EngineDb.Open(options))
        {
            db.Add(new Watch { What = "packages", Created = created, Until = created.AddDays(14), Since = created });
            db.SaveChanges();
        }

        Assert.Equal("2026-12-15T06:11:16.0000000+00:00", Column(options, "Created"));
        using var read = EngineDb.Open(options);
        var watch = read.Watches.Single();
        Assert.Equal(created, watch.Created);  // the same instant
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(created), watch.Created.Offset);  // in this machine's time zone
    }

    [Fact]
    public void AKindIsStoredByItsName()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true };
        using (var db = EngineDb.Open(options))
        {
            var now = DateTimeOffset.Now;
            db.Add(new Watch { What = "packages", Created = now, Until = now.AddDays(1), Since = now, Status = WatchStatus.Stopped });
            db.SaveChanges();
        }

        Assert.Equal("Stopped", Column(options, "Status"));
    }

    /// <summary>A watch's column as SQLite holds it, read past EF.</summary>
    private static string Column(DeltaOptions options, string column)
    {
        using var db = new SqliteConnection($"Data Source={options.DataPath("delta.db")}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT \"{column}\" FROM \"Watches\"";
        return (string)cmd.ExecuteScalar()!;
    }
}
