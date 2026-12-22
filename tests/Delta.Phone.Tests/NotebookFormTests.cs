using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>The Notebook's desks and people screens: which desks show, a brief's change word by word, and what an edit sends.</summary>
public class NotebookFormTests
{
    private static readonly Placed[] Places =
    [
        At("", """{"desks":[{"name":"review","title":"Daily review","time":"20:30","on":true}]}"""),
        At("personal", """
            {"desks":[{"name":"travel","title":"Travel desk","time":"07:40","on":true},
                      {"name":"finance","title":"Finance desk","time":"07:20","on":true,"proposal":{"id":4}},
                      {"name":"people","title":"People desk","time":"08:00","on":false}]}
            """),
        At("hgc", """{"desks":[{"name":"finance","title":"Finance desk","time":"07:20","on":false},{"name":"people","title":"People desk","time":"08:00","on":false}]}"""),
    ];

    private static Placed At(string place, string json) => new(place, (JsonObject)JsonNode.Parse(json)!);

    [Fact]
    public void DesksAreShownWhereTheyRun()
    {
        Assert.Equal([("", "review"), ("personal", "finance"), ("personal", "travel")], NotebookForm.On(Places).Select(d => (d.Place, (string)d.Item["name"]!)));
        Assert.Equal(["People desk: off in Personal, HGC", "Finance desk: off in HGC"], NotebookForm.Off(Places));
        Assert.Equal(1, NotebookForm.Waiting(Places));
        Assert.StartsWith("Delta itself · every day at 8:30", NotebookForm.Says(NotebookForm.On(Places)[0]));
        Assert.EndsWith("hasn't looked yet", NotebookForm.Says(NotebookForm.On(Places)[0]));
    }

    [Fact]
    public void LinesWrappedByHandFlowAndListsStay()
    {
        Assert.Equal("One two three.\n\nLook for:\n- a rate\n- a fee that ends\n1. first",
            NotebookForm.Flowing("One two\r\nthree.\r\n\r\nLook for:\n- a rate\n- a fee\n  that ends\n1. first\n"));
    }

    [Fact]
    public void AChangeShowsWhatsGoneAndWhatsNew()
    {
        // Wrapped differently, the same words are no change.
        Assert.Equal([(Kept.Same, "one two three ")], NotebookForm.Changes("one two\nthree", "one\ntwo three"));
        Assert.Equal([(Kept.Same, "Say the "), (Kept.Gone, "amount. "), (Kept.Added, "amount and date. ")], NotebookForm.Changes("Say the amount.", "Say the amount and date."));

        var before = string.Join(' ', Enumerable.Range(1, 60));
        var cut = NotebookForm.Changes(before, before + " end");
        Assert.Equal((Kept.Same, "… 49 50 51 52 53 54 55 56 57 58 59 60 "), cut[0]);
        Assert.Equal(before + " ", NotebookForm.Changes(before, before + " end", whole: true)[0].Text);
    }

    [Fact]
    public void AnEditSendsOnlyWhatChanged()
    {
        Assert.Null(NotebookForm.StyleEdit("warmth", "Dry", " Dry "));
        Assert.Equal("""{"warmth":""}""", NotebookForm.StyleEdit("warmth", "Dry", "")!.ToJsonString());
        Assert.Equal("""{"release":["warmth"]}""", NotebookForm.Release("warmth").ToJsonString());
    }

    [Fact]
    public void ALookSaysWhatItCameTo()
    {
        Assert.Equal("Nothing to go on yet.", NotebookForm.Report(new JsonArray("Specialist brief (finance): nothing to go on yet")));
        Assert.Equal("", NotebookForm.Report(null));
    }

    [Fact]
    public void RelationsThatWaitAreApart()
    {
        var (asked, kept) = NotebookForm.RelationsOf((JsonObject)JsonNode.Parse("""{"relations":[{"id":1,"status":"pending"},{"id":2,"status":"kept"}]}""")!);
        Assert.Equal((1L, 2L), ((long)Assert.Single(asked)["id"]!, (long)Assert.Single(kept)["id"]!));
        Assert.Empty(NotebookForm.RelationsOf([]).Kept);  // an older Delta doesn't say
    }
}
