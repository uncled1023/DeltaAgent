using Delta.Installing;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Replacing a program's folder just after its service stopped, when Windows may not have let go of it yet.</summary>
public sealed class FolderSwapTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-swap-").FullName;

    private (string Live, string Next, string Old) Folders()
    {
        var (live, next, old) = (Path.Combine(_dir, "app"), Path.Combine(_dir, "next"), Path.Combine(_dir, "app.old"));
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(next);
        File.WriteAllText(Path.Combine(live, "version.txt"), "1");
        File.WriteAllText(Path.Combine(next, "version.txt"), "2");
        return (live, next, old);
    }

    [Fact]
    public async Task ItWaitsForAFileThatsStillOpen()
    {
        var (live, next, old) = Folders();
        var held = File.Open(Path.Combine(live, "version.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.ThrowsAny<Exception>(() => Directory.Move(live, old));  // as the updater met it

        var swap = FolderSwap.SwapAsync(live, next, old);
        await Task.Delay(600);
        Assert.False(swap.IsCompleted);
        held.Dispose();
        await swap;

        Assert.Equal("2", File.ReadAllText(Path.Combine(live, "version.txt")));
        Assert.Equal("1", File.ReadAllText(Path.Combine(old, "version.txt")));
    }

    [Fact]
    public async Task WhenItCantTheVersionThereStays()
    {
        var (live, next, old) = Folders();
        using (File.Open(Path.Combine(live, "version.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => FolderSwap.SwapAsync(live, next, old, TimeSpan.FromMilliseconds(500)));
        }
        Assert.Equal("1", File.ReadAllText(Path.Combine(live, "version.txt")));

        // The new one is what can't be moved: the old one is put back.
        using (File.Open(Path.Combine(next, "version.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => FolderSwap.SwapAsync(live, next, old, TimeSpan.FromMilliseconds(500)));
        }
        Assert.Equal("1", File.ReadAllText(Path.Combine(live, "version.txt")));
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public async Task CopyingOverWaitsForAFileInUse()
    {
        var (live, next, _) = Folders();
        var held = File.Open(Path.Combine(live, "version.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var copy = FolderSwap.CopyOverAsync(next, live);
        await Task.Delay(600);
        Assert.False(copy.IsCompleted);
        held.Dispose();
        await copy;
        Assert.Equal("2", File.ReadAllText(Path.Combine(live, "version.txt")));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
