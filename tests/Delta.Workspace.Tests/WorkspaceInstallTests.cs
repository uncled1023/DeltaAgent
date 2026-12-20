using Delta.Workspace;
using Delta.Workspaces.Spoke;
using Xunit;

namespace Delta.Workspace.Tests;

/// <summary>The workspace on a laptop (src/Core/Delta.Workspace): what it takes, where it goes, and what it starts.</summary>
public sealed class WorkspaceInstallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "delta-ws-install-" + Guid.NewGuid().ToString("N"));
    private readonly Recorded _signIn = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Theory]
    [InlineData(" Work ", "work")]
    [InlineData("hgc-2", "hgc-2")]
    [InlineData("app", null)]  // the program's own folder
    [InlineData("-work", null)]
    [InlineData("work/../x", null)]
    [InlineData("", null)]
    public void TheNameIsDeltas(string typed, string? name) => Assert.Equal(name, Installation.NameFrom(typed));

    [Theory]
    [InlineData("delta.example.com", "https://delta.example.com")]
    [InlineData("https://delta.example.com/settings", "https://delta.example.com")]
    [InlineData("http://192.168.1.26:5180", "http://192.168.1.26:5180")]
    [InlineData("http://delta.example.com", null)]  // its token would cross the internet in the open
    [InlineData("ftp://delta.example.com", null)]
    public void DeltasAddress(string typed, string? hub) => Assert.Equal(hub, Installation.HubFrom(typed));

    [Fact]
    public void ItGoesInItsOwnFolderWithItsOwnSettings()
    {
        var installation = new Installation(_root, _signIn);
        var download = Path.Combine(_root, "Downloads", "DeltaWorkspace.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(download)!);
        File.WriteAllText(download, "version 1");
        Assert.False(installation.Outdated(download));  // nothing installed

        installation.PutProgram(download);
        Assert.Equal("version 1", File.ReadAllText(installation.Exe));
        Assert.True(File.Exists(Path.Combine(installation.App, "specialists", "finance.md")));
        // Its settings are its own, and say nothing of who you are (that comes from Delta): none of the household's
        // addresses, calendars or names.
        var settings = File.ReadAllText(Path.Combine(installation.App, "appsettings.json"));
        Assert.Contains("OllamaUrl", settings);
        Assert.DoesNotContain("Ridgeview", settings);
        Assert.DoesNotContain("UserName", settings);
        Assert.False(File.Exists(Path.Combine(installation.App, "appsettings.Local.json")));
        Assert.DoesNotContain("calendar.", settings);
        Assert.DoesNotContain("DataDirectory", settings);
        Assert.False(installation.Outdated(download));

        File.WriteAllText(download, "version 2");
        Assert.True(installation.Outdated(download));
        Assert.False(installation.Outdated(installation.Exe));  // opened from where it's installed
    }

    [Fact]
    public void OnlyPairedWorkspacesAreListed()
    {
        var installation = new Installation(_root, _signIn);
        installation.Open("work").Update(c => c with { Hub = "https://delta.example.com" });
        installation.Open("unpaired");
        Directory.CreateDirectory(installation.App);
        Assert.Equal(["work"], installation.Workspaces());
    }

    [Fact]
    public void RemovingOneTakesItsDataAndItsStartButLeavesTheOthers()
    {
        var installation = new Installation(_root, _signIn);
        foreach (var name in new[] { "work", "hgc" })
        {
            installation.Open(name).Update(c => c with { Hub = "https://delta.example.com" });
        }
        _signIn.Set("DeltaWorkspace-work", "x");
        _signIn.Set("DeltaWorkspace-hgc", "x");
        installation.Remove("hgc");
        Assert.False(Directory.Exists(installation.DataOf("hgc")));
        Assert.True(Directory.Exists(installation.DataOf("work")));
        Assert.Equal(["DeltaWorkspace-work"], _signIn.Names);
    }

    [Fact]
    public void ItsKeeperStartsItAgainAtOnceWhenAskedAndLessOftenWhenItKeepsFailing()
    {
        Assert.Equal(TimeSpan.Zero, Keeper.Wait(WorkspaceHost.RestartCode, 5));
        Assert.Equal(TimeSpan.FromSeconds(10), Keeper.Wait(1, 1));
        Assert.Equal(TimeSpan.FromSeconds(40), Keeper.Wait(1, 3));
        Assert.Equal(TimeSpan.FromMinutes(5), Keeper.Wait(1, 30));
    }

    private sealed class Recorded : IAtSignIn
    {
        private readonly Dictionary<string, string> _set = [];
        public IReadOnlyList<string> Names => [.. _set.Keys.Order()];
        public void Set(string name, string command) => _set[name] = command;
        public void Remove(string name) => _set.Remove(name);
    }
}
