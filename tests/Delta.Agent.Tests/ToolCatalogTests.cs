using System.Text.Json;
using Anthropic.Models.Messages;
using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Which tools the model sees up front: core ones always, the rest searched for (Claude) or picked by words (local).</summary>
public class ToolCatalogTests
{
    private static ToolUnion T(string name) => new(new Tool
    {
        Name = name, Description = name, InputSchema = new() { Properties = new Dictionary<string, JsonElement>(), Required = [] },
    });

    private static readonly List<ToolUnion> All = [T("setAlarm"), T("homeControl"), T("packages"), T("cashPlan"), T("trips"), T("brandNewTool")];

    private static List<string> Names(IEnumerable<ToolUnion> tools) =>
        [.. tools.Select(t => t.TryPickTool(out var tool) ? tool.Name : "(search)")];

    [Fact]
    public void OnClaudeEverythingIsSentButOnlyCoreToolsLoadUpFront()
    {
        var tools = ToolCatalog.Searchable(All);

        Assert.Equal(["(search)", "setAlarm", "homeControl", "packages", "cashPlan", "trips", "brandNewTool"], Names(tools));
        var deferred = tools.Where(t => t.TryPickTool(out var tool) && tool.DeferLoading == true).Select(t => t.TryPickTool(out var tool) ? tool.Name : "").ToList();
        Assert.Equal(["packages", "cashPlan", "trips"], deferred);  // a tool in no group stays up front, so it's never hidden by mistake
        Assert.Equal(Names(tools), Names(ToolCatalog.Searchable(All)));  // the same every request: the cache holds
    }

    [Fact]
    public void OnClaudeTheGroupsTheQuestionCallsForLoadUpFrontToo()
    {
        static List<string> Deferred(List<ToolUnion> tools) =>
            [.. tools.Where(t => t.TryPickTool(out var tool) && tool.DeferLoading == true).Select(t => t.TryPickTool(out var tool) ? tool.Name : "")];

        // Without cashPlan loaded, Delta once answered from an earlier topic's numbers.
        Assert.Equal(["packages", "trips"], Deferred(ToolCatalog.Searchable(All, "how much of my next paycheck can go to the cc?")));
        Assert.Equal(["packages", "cashPlan"], Deferred(ToolCatalog.Searchable(All, "and after that?", ["trips"])));  // the topic's tools stay
        // The same question and topic, the same list: the cache holds through a conversation.
        Assert.Equal(Deferred(ToolCatalog.Searchable(All, "what's in checking?")), Deferred(ToolCatalog.Searchable(All, "what's in checking?")));
    }

    [Fact]
    public void LocallyTheRequestsWordsAndTheTopicPickTheGroups()
    {
        Assert.Equal(["setAlarm", "homeControl", "brandNewTool"], Names(ToolCatalog.Chosen(All, "turn off the porch light", [])));
        Assert.Equal(["setAlarm", "homeControl", "packages", "brandNewTool"], Names(ToolCatalog.Chosen(All, "Where's my Chewy order?", [])));
        Assert.Equal(["setAlarm", "homeControl", "cashPlan", "trips", "brandNewTool"],
            Names(ToolCatalog.Chosen(All, "what about after that?", ["trips", "cashPlan"])));  // a follow-up keeps the topic's tools
    }

    [Fact]
    public void ThePromptSaysWhatCanBeSearchedFor()
    {
        var hint = ToolCatalog.SearchHint(All);

        Assert.Contains("tool_search_tool_bm25", hint);
        Assert.Contains("packages and deliveries", hint);
        Assert.Contains("trips, flights and reservations", hint);
        Assert.DoesNotContain("email and texts", hint);  // no such tools here
    }

    [Fact]
    public void HomeAssistantsToolsAreTheHomeGroup()
    {
        List<ToolUnion> all = [T("setAlarm"), T("homeTurnOff"), T("homeMediaPause"), T("packages")];

        var deferred = ToolCatalog.Searchable(all).Where(t => t.TryPickTool(out var tool) && tool.DeferLoading == true)
            .Select(t => t.TryPickTool(out var tool) ? tool.Name : "").ToList();
        Assert.Equal(["homeMediaPause", "packages"], deferred);  // turning things off loads up front; media is searched for
        Assert.Equal(["setAlarm", "homeTurnOff", "homeMediaPause"], Names(ToolCatalog.Chosen(all, "pause the tv", [])));
        Assert.Equal(["setAlarm", "homeTurnOff"], Names(ToolCatalog.Chosen(all, "wake me at 6", [])));
        Assert.Contains("the house", ToolCatalog.SearchHint(all));
    }

    /// <summary>"What's on my todos?" once read the reminders list in Home Assistant, while the To-dos page had plenty.</summary>
    [Theory]
    [InlineData("what's on my todos?")]
    [InlineData("anything on my to-do list?")]
    [InlineData("hello")]
    public void TheToDosToolsAreAlwaysThere(string ask)
    {
        var wanted = ToolCatalog.Wanted(ask, []);

        Assert.All(["openLoops", "trackLoop", "closeLoop"], tool => Assert.True(wanted(tool), tool));
    }
}
