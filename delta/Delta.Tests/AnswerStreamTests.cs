using System.Diagnostics;
using Xunit;

namespace Delta.Tests;

/// <summary>
/// The website's own logic, run under Node: its side of a turn (wwwroot/js/answer.js) and when you've stopped talking
/// (mic.js). Delta.Tests/js/*.test.mjs say what they check.
/// </summary>
public sealed class AnswerStreamTests
{
    [Fact]
    public Task TheWebsiteComesBackToAnAnswer() => RunAsync("answer");

    [Fact]
    public Task TheMicrophoneStopsWhenYouDo() => RunAsync("mic");

    private static async Task RunAsync(string script)
    {
        var delta = new DirectoryInfo(AppContext.BaseDirectory);
        while (delta is not null && !Directory.Exists(Path.Combine(delta.FullName, "Delta.Agent", "wwwroot")))
        {
            delta = delta.Parent;
        }
        Assert.NotNull(delta);
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(delta.FullName, "Delta.Tests", "js", script + ".test.mjs"));
        start.ArgumentList.Add(Path.Combine(delta.FullName, "Delta.Agent", "wwwroot", "js", script + ".js"));
        Process node;
        try
        {
            node = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return;  // no Node here: nothing to run it with
        }
        using (node)
        {
            var output = node.StandardOutput.ReadToEndAsync();
            var errors = node.StandardError.ReadToEndAsync();
            await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(node.ExitCode == 0, await errors);
            Assert.Equal("ok", (await output).Trim());
        }
    }
}
