using System.Text;
using Delta.Agent;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Delta.Tests;

/// <summary>
/// Where Delta's folder is on the server comes from one place, the app's appsettings.json (Delta:DataDirectory): what runs
/// before a host reads its configuration (a workspace finding its folder) reads it there too.
/// </summary>
public sealed class DataDirectoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-datadir-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Settings(string text, bool bom = false)
    {
        var path = Path.Combine(_dir, $"appsettings-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, text, new UTF8Encoding(bom));
        return path;
    }

    [Fact]
    public void TheAppsSettingsNameDeltasFolder()
    {
        Assert.Equal(@"X:\Elsewhere", DeltaOptions.ServerDataDirectory(Settings("""
            {
              // as an install writes it, a BOM and all
              "Logging": { "LogLevel": { "Default": "Information" } },
              "Delta": { "Urls": "http://0.0.0.0:5180", "DataDirectory": "X:\\Elsewhere", },
            }
            """, bom: true)));
    }

    [Fact]
    public void WithoutOneItsProgramData()
    {
        Assert.Equal(DeltaOptions.DefaultDataDirectory, DeltaOptions.ServerDataDirectory(Path.Combine(_dir, "missing.json")));
        Assert.Equal(DeltaOptions.DefaultDataDirectory, DeltaOptions.ServerDataDirectory(Settings("""{ "Delta": { "Urls": "x" } }""")));
        Assert.Equal(DeltaOptions.DefaultDataDirectory, DeltaOptions.ServerDataDirectory(Settings("""{ "Delta": { "DataDirectory": "" } }""")));
        Assert.Equal(DeltaOptions.DefaultDataDirectory, DeltaOptions.ServerDataDirectory(Settings("""{ "Delta": { "DataDirectory": 3 } }""")));
        Assert.Equal(DeltaOptions.DefaultDataDirectory, DeltaOptions.ServerDataDirectory(Settings("{ not json")));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Delta"), DeltaOptions.DefaultDataDirectory);
        Assert.Equal(DeltaOptions.DefaultDataDirectory, new DeltaOptions().DataDirectory);
    }

    [Fact]
    public void TheSetupInDeltasFolderIsReadOverTheAppsSettings()
    {
        var data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        File.WriteAllText(DeltaOptions.SetupPath(data), """{ "Delta": { "HomeAssistantUrl": "http://ha.example:8123", "OllamaUrl": "http://gpu:11434" } }""");
        var appsettings = Settings($$"""{ "Delta": { "DataDirectory": {{System.Text.Json.JsonSerializer.Serialize(data)}}, "OllamaUrl": "http://localhost:11434", "Model": "m" } }""");
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddJsonFile(appsettings)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Delta:HomeAssistantUrl"] = "http://from-the-command-line:8123" });
        DeltaOptions.AddSetup(config, data);
        var options = Microsoft.Extensions.Configuration.ConfigurationBinder.Get<DeltaOptions>(config.Build().GetSection("Delta"))!;

        Assert.Equal(("http://gpu:11434", "m"), (options.OllamaUrl, options.Model));
        Assert.Equal("http://from-the-command-line:8123", options.HomeAssistantUrl);  // what comes after the files still wins
        Assert.Equal(data, options.DataDirectory);

        // None there: the app's settings, as they are.
        var none = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddJsonFile(appsettings);
        DeltaOptions.AddSetup(none, Path.Combine(_dir, "nowhere"));
        Assert.Equal("http://localhost:11434", Microsoft.Extensions.Configuration.ConfigurationBinder.Get<DeltaOptions>(none.Build().GetSection("Delta"))!.OllamaUrl);
    }

    [Fact]
    public void TheExampleSetupIsOneDeltaReads()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "setup.example.json")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        var data = Directory.CreateDirectory(Path.Combine(_dir, "example")).FullName;
        File.Copy(Path.Combine(dir.FullName, "setup.example.json"), DeltaOptions.SetupPath(data));
        var config = new ConfigurationBuilder();
        DeltaOptions.AddSetup(config, data);
        var options = config.Build().GetSection("Delta").Get<DeltaOptions>()!;
        Assert.Equal("http://192.168.1.50:8123", options.HomeAssistantUrl);
        Assert.Equal("jordan@example.com", Assert.Single(options.MailAccounts).Address);
        // Who the user is isn't setup: Delta keeps it in its database, and it's set in the website (YouStore).
        var keys = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(DeltaOptions.SetupPath(data)),
            documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!["Delta"]!.AsObject();
        foreach (var fact in new[] { "PayInFullCards", "UserName", "UserFullName", "UserAliases", "TimeZone", "OwnAddresses", "PostOffice", "PostOfficeAddress", "PoBox",
                     "PoBoxAcceptsCarriers", "ShippingAddress" })
        {
            Assert.False(keys.ContainsKey(fact), fact);
        }
        Assert.Equal(["calendar.robin_example_com"], options.SharedCalendars["Robin"]);
    }

    [Fact]
    public void TheShippedSettingsCarryNoSetup()
    {
        // Delta.Agent's own, as install-service.ps1 publishes it (found from the tests' folder up to the repository's).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Delta.Agent", "appsettings.json")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        var shipped = Path.Combine(dir.FullName, "Delta.Agent", "appsettings.json");
        // Where Delta's folder is comes from the install (install-service.ps1 writes it), and who you are, your mail,
        // calendars, addresses and time zone from setup.json in that folder: none of it in what's built and published.
        Assert.Equal(DeltaOptions.DefaultDataDirectory, DeltaOptions.ServerDataDirectory(shipped));
        var delta = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(shipped))!["Delta"]!.AsObject();
        foreach (var setup in new[] { "DataDirectory", "UserName", "UserFullName", "UserAliases", "MailAccounts", "OwnAddresses", "Calendars",
            "SharedCalendars", "TimeZone", "PostOffice", "PoBox", "ShippingAddress", "PayInFullCards", "WakeWordWork", "WakeWordScripts" })
        {
            Assert.False(delta.ContainsKey(setup), setup);
        }
        Assert.False(File.Exists(Path.Combine(dir.FullName, "Delta.Agent", "appsettings.Local.json")));
    }
}
