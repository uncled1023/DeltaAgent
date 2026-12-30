using System.Diagnostics;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// The website's own logic, run under Node: its side of a turn (src/Interfaces/Web/js/answer.js) and when you've stopped talking
/// (mic.js). tests/Delta.Agent.Tests/js/*.test.mjs say what they check.
/// </summary>
public sealed class AnswerStreamTests
{
    [Fact]
    public Task TheWebsiteComesBackToAnAnswer() => RunAsync("answer");

    [Fact]
    public Task TheMicrophoneStopsWhenYouDo() => RunAsync("mic");

    [Fact]
    public Task TheUsagePageAddsUpAndMovesThroughTime() => RunAsync("usage-numbers");

    [Fact]
    public Task ShoppingOpensTheHousesListAndOtherPagesTheUsersOwn() => RunAsync("ui");

    private static async Task RunAsync(string script)
    {
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(RepoPaths.Combine("tests", "Delta.Agent.Tests", "js", script + ".test.mjs"));
        start.ArgumentList.Add(RepoPaths.Combine("src", "Interfaces", "Web", "js", script + ".js"));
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
