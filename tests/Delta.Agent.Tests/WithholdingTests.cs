using System.Text;
using Delta.Agent;
using Delta.Agent.Compartments;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// What Delta kept of its conversations and findings while a workspace was Open is withheld once it's Sealed: never read back
/// for a prompt, and not left in the clear on Delta's disk (docs/orchestrator.md, "Enforcement").
/// </summary>
public sealed class WithholdingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-withholding-" + Guid.NewGuid().ToString("N"));

    public WithholdingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>The board workspace, Open until the test seals it.</summary>
    private sealed class Board : ICompartmentDirectory
    {
        public bool Open { get; set; } = true;

        public IEnumerable<LinkedCompartment> Linked() => [new("board", Open), new("work", false)];
    }

    private const string Canary = "storage unit gate code 4826";

    [Fact]
    public void WhatWasMadeWhileAWorkspaceWasOpenIsWithheldOnceItsSealed()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var board = new Board();
        var gate = new ModelGate(options, new Owners(options), [board], NullLogger<ModelGate>.Instance);
        var thread = new ThreadStore(options);
        var insights = new Insights(options, new Feedback(options, NullLogger<Feedback>.Instance));

        // Kept before labels were: given the label of everything Delta's model may see when it's first swept.
        var topic = thread.OpenTopicId();
        thread.AddMessage(topic, MessageRole.User, "what's the code for the storage unit?", [], "app");
        // The picture holds the board's content while it's Open: everything Delta's model may see includes it.
        var everything = Label.Delta | Label.Of(new Owners(options).Held);
        var withholding = new Withholding(() => gate.Model, () => everything | (board.Open ? Label.Of("board") : Label.None));
        thread.Withholding = withholding;
        insights.Withholding = withholding;
        Assert.Contains("board", Withholding.Parse(Assert.Single(thread.TopicMessages(topic)).Label)!.Parts);

        // A turn made with the board's content, one made of Delta's own only, and one with work's cleaned answer.
        thread.AddMessage(topic, MessageRole.Assistant, $"The {Canary}.", ["searchMemory"], "app", label: Label.Delta | Label.Of("board"));
        thread.AddMessage(topic, MessageRole.User, "thanks, and what's on today?", [], "app", label: Label.Delta);
        thread.AddMessage(topic, MessageRole.Assistant, "A review at 2 (work) and nothing else.", [], "app", label: Label.Delta | Label.Released("work", Label.Cleaned));
        thread.AddSideMessage("notice:1", MessageRole.Assistant, $"About the {Canary}.", [], label: Label.Delta | Label.Of("board"));
        // Packaged: made from its messages, so the board's too; a fact taken from it, and one the user typed.
        Assert.Equal(topic, thread.CloseOpenTopic());
        thread.SavePackage(topic, "Storage unit", $"The {Canary}.", [$"The {Canary}"], []);
        Assert.Contains("board", Withholding.Parse(Assert.Single(thread.TopicsByIds([topic])).Label)!.Parts);
        thread.AddProfileFact($"The {Canary}", topicId: topic);
        thread.AddProfileFact("I like my coffee black");
        insights.Report([InsightKind.Review], [new Insight("review:1", InsightKind.Review, InsightSeverity.Fyi, "Storage unit", $"The {Canary}.")]);
        insights.Report([InsightKind.Money], [new Insight("money:1", InsightKind.Money, InsightSeverity.Fyi, "Rent", "Rent is due Friday.")], Label.Delta);
        Assert.Single(thread.SearchTopics("storage", 5));
        // Each is in the change log too, by its own label; and one that's been deleted since stays there.
        var changes = new ChangeLog(options, new Feedback(options, NullLogger<Feedback>.Instance), NullLogger<ChangeLog>.Instance);
        var gone = thread.AddProfileFact($"Also the {Canary}", topicId: topic);
        Assert.True(thread.DeleteProfileFact(gone.Id));
        Assert.NotEmpty(changes.List(new ChangeQuery("memory", $"{topic}")));
        Assert.Equal(2, changes.List(new ChangeQuery("fact", $"{gone.Id}")).Sum(g => g.Changes.Count));

        // The board is Sealed now.
        board.Open = false;
        var messages = thread.TopicMessages(topic);
        Assert.Equal(4, messages.Count);
        Assert.Equal(Withholding.Words, messages[0].Text);  // kept before labels: everything then, the board included
        Assert.Equal(Withholding.Words, messages[1].Text);
        Assert.Empty(messages[1].Tools);
        Assert.Equal("thanks, and what's on today?", messages[2].Text);  // Delta's own stays
        Assert.Equal("A review at 2 (work) and nothing else.", messages[3].Text);  // work's cleaned answer may still be seen
        Assert.Equal(Withholding.Words, Assert.Single(thread.SideMessages("notice:1")).Text);
        var withheld = Assert.Single(thread.TopicsByIds([topic]));
        Assert.Equal(Withholding.Words, withheld.Summary);
        Assert.Empty(withheld.Facts);
        Assert.Empty(thread.SearchTopics("storage", 5));
        Assert.Equal(["I like my coffee black"], thread.ProfileFacts().Select(f => f.Text));  // the fact taken from it is gone
        Assert.Equal(Withholding.Words, insights.Get(insights.Active().Single(i => i.Insight.Key == "review:1").Id)!.Insight.Detail);
        Assert.Equal("Rent is due Friday.", insights.Active().Single(i => i.Insight.Key == "money:1").Insight.Detail);

        // The change log keeps what isn't the board's, and nothing that is (not even that it was withheld: that would be a copy).
        Assert.Equal("I like my coffee black", Assert.Single(changes.List(new ChangeQuery("fact")).SelectMany(g => g.Changes)).Name);
        // That the conversation began is all that's left of it, with nothing in it yet.
        var began = Assert.Single(changes.List(new ChangeQuery("memory", $"{topic}")).SelectMany(g => g.Changes));
        Assert.Equal((ChangeAction.Created, "Conversation=main"), (began.Action, string.Join(", ", began.Fields.Select(f => $"{f.Field}={f.After}"))));

        // Nothing of it is left on Delta's disk in the clear: overwritten where it was, and gone from the search index.
        SqliteConnection.ClearAllPools();
        Assert.Equal(-1, File.ReadAllBytes(options.DataPath("delta.db")).AsSpan().IndexOf(Encoding.UTF8.GetBytes("4826")));

        // Made after: kept as it comes; nothing new is withheld until what Delta's model may see changes again.
        var next = thread.OpenTopicId();
        thread.AddMessage(next, MessageRole.User, "and the gym code?", [], "app");
        Assert.Equal(0, thread.Withhold());
        Assert.Equal("and the gym code?", Assert.Single(thread.TopicMessages(next)).Text);
    }
}
