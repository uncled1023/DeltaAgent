using System.Text;
using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Reading MCP's Streamable HTTP answers (Monarch.cs).</summary>
public class MonarchTests
{
    [Fact]
    public async Task TheAnswerIsFoundAmongServerSentEvents()
    {
        // A progress notification first, then the answer, split over two data lines.
        const string events = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n" +
            "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":7,\ndata: \"result\":{\"tools\":[]}}\n\n";

        var answer = await Monarch.FromEventsAsync(new MemoryStream(Encoding.UTF8.GetBytes(events)), "7", CancellationToken.None);

        Assert.NotNull(answer?["result"]?["tools"]);
    }

    [Fact]
    public async Task AnAnswerWithoutATrailingBlankLineStillCounts()
    {
        var answer = await Monarch.FromEventsAsync(new MemoryStream(Encoding.UTF8.GetBytes("data: {\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{}}")), "3",
            CancellationToken.None);

        Assert.NotNull(answer?["result"]);
    }
}
