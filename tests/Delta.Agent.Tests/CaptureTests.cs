using System.IO.Compression;
using System.Text;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// What the user saves (Captures, CaptureText): Zoom transcripts and copied ones with who said what, picking the user out
/// among the speakers, passages for search, Word files, the calendar event a meeting was, and the store (uploads in pieces,
/// the same thing sent twice, deleting).
/// </summary>
public sealed class CaptureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-captures-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // a temp folder
        }
    }

    // ---- transcripts ------------------------------------------------------------------------------------------------

    private const string ZoomVtt = """
        WEBVTT

        1
        00:00:01.120 --> 00:00:04.560
        Jordan Ellis: Okay, let's get started with the budget.

        2
        00:00:04.900 --> 00:00:07.010
        Jordan Ellis: Talia, where are we?

        3
        00:00:07.500 --> 00:00:12.000
        Talia Lee: I'll have the updated numbers to you by Friday.

        4
        00:00:12.300 --> 00:00:15.000
        Caleb Park: And I can check the hall for projectors.
        """;

    [Fact]
    public void ZoomVttKeepsWhoSaidWhatAndJoinsTheirLines()
    {
        var (text, segments) = CaptureText.FromText(ZoomVtt, ".vtt");
        Assert.NotNull(segments);
        Assert.Equal(3, segments.Count);
        Assert.Equal("Jordan Ellis", segments[0].Speaker);
        Assert.Equal("Okay, let's get started with the budget. Talia, where are we?", segments[0].Text);
        Assert.Equal(1.1, segments[0].Start);
        Assert.Equal("Talia Lee", segments[1].Speaker);
        Assert.StartsWith("[0:00:01] Jordan Ellis: Okay", text);
        Assert.Contains("[0:00:07] Talia Lee: I'll have the updated numbers", text);
    }

    [Fact]
    public void VoiceTagsInVttAreSpeakers()
    {
        var vtt = "WEBVTT\n\n00:00:01.000 --> 00:00:02.000\n<v Robin>Hi there.</v>\n\n00:00:02.500 --> 00:00:04.000\n<v Jordan>Hey.</v>\n\n00:00:05.000 --> 00:00:06.000\n<v Robin>Dinner at six?</v>";
        var (_, segments) = CaptureText.FromText(vtt);
        Assert.Equal(["Robin", "Jordan", "Robin"], segments!.Select(s => s.Speaker!));
        Assert.Equal("Dinner at six?", segments[2].Text);
    }

    [Fact]
    public void ZoomWebTranscriptCopiedWithNameAndTimeLines()
    {
        // Zoom's recording page: the name and time over each turn.
        var copied = """
            Jordan Ellis  00:00:01
            Okay, let's get started.
            Talia Lee  00:00:07
            I'll have the numbers by Friday.
            They should be close to final.
            Jordan Ellis  00:00:15
            Great, thanks.
            """;
        var segments = CaptureText.Transcript(copied);
        Assert.NotNull(segments);
        Assert.Equal(3, segments.Count);
        Assert.Equal("Talia Lee", segments[1].Speaker);
        Assert.Equal("I'll have the numbers by Friday. They should be close to final.", segments[1].Text);
        Assert.Equal(7, segments[1].Start);
    }

    [Fact]
    public void TranscriptPanelWithTheTimeOnItsOwnLine()
    {
        var copied = "Jordan Ellis\n00:01\nWelcome everyone.\nTalia Lee\n00:05\nThanks Jordan.\nJordan Ellis\n00:09\nFirst item is the budget.";
        var segments = CaptureText.Transcript(copied);
        Assert.NotNull(segments);
        Assert.Equal(["Jordan Ellis", "Talia Lee", "Jordan Ellis"], segments.Select(s => s.Speaker!));
        Assert.Equal(5, segments[1].Start);
    }

    [Fact]
    public void NameColonLines()
    {
        var copied = "[00:00:03] Jordan: Can you send the agenda?\n[00:00:06] Caleb: Sure, by tonight.\n[00:00:09] Jordan: Thanks.";
        var segments = CaptureText.Transcript(copied);
        Assert.Equal(["Jordan", "Caleb", "Jordan"], segments!.Select(s => s.Speaker!));
        Assert.Equal(6, segments[1].Start);
    }

    [Fact]
    public void AnOrdinaryNoteIsNotATranscript()
    {
        var note = "Note: the gate code is 4826.\nAction items: call the venue about the deposit.\nAgenda: budget, fundraiser, hall.\nThe plan is to meet at 6.";
        var (text, segments) = CaptureText.FromText(note);
        Assert.Null(segments);
        Assert.Equal(note, text);
    }

    [Fact]
    public void StoredTranscriptReadsBackTheSame()
    {
        var (text, segments) = CaptureText.FromText(ZoomVtt, ".vtt");
        var again = CaptureText.Parse(text);
        Assert.Equal(segments!.Select(s => (s.Speaker, s.Text)), again.Select(s => (s.Speaker, s.Text)));
        Assert.Equal(segments.Select(s => Math.Floor(s.Start!.Value)), again.Select(s => s.Start!.Value));
    }

    [Theory]
    [InlineData(new[] { "Talia Lee", "Jordan Ellis", "Caleb Park" }, "Jordan Ellis")]
    [InlineData(new[] { "Talia Lee", "Jordan E", "Caleb Park" }, "Jordan E")]
    [InlineData(new[] { "Talia Lee", "Jordan Ellis (HGC)" }, "Jordan Ellis (HGC)")]
    [InlineData(new[] { "Jordan Martin", "Jordan Lee" }, null)]  // two Jordans, neither the full name: can't tell
    [InlineData(new[] { "Talia Lee", "Caleb Park" }, null)]
    public void TheUserAmongTheSpeakers(string[] speakers, string? expected) =>
        Assert.Equal(expected, CaptureText.Me(speakers, "Jordan", "Jordan Ellis"));

    [Fact]
    public void PassagesKeepWholeTurnsUnderTheSize()
    {
        var segments = Enumerable.Range(0, 30).Select(i => new Segment(i % 2 == 0 ? "Jordan" : "Talia", i * 10,
            $"Turn {i}: " + string.Join(" ", Enumerable.Repeat("words here.", 12)))).ToList();
        var passages = CaptureText.Passages(CaptureText.Render(segments), segments, 600);
        Assert.True(passages.Count > 3);
        Assert.All(passages, p => Assert.True(p.Text.Length <= 700, $"{p.Text.Length}"));
        Assert.Equal(segments.Count, passages.Sum(p => p.Text.Split('\n').Length));  // nothing lost or split mid-turn
        Assert.Equal("Jordan, Talia", passages[0].Speakers);
        Assert.Equal(0, passages[0].Start);
    }

    [Fact]
    public void ALongTurnIsCutAtSentences()
    {
        var turn = string.Join(" ", Enumerable.Range(0, 80).Select(i => $"Sentence number {i} is here."));
        var passages = CaptureText.Passages(turn, [new Segment("Jordan", 0, turn)], 500);
        Assert.True(passages.Count > 2);
        Assert.All(passages, p => Assert.EndsWith(".", p.Text));
    }

    [Fact]
    public void PlainTextPassagesFollowParagraphs()
    {
        var text = string.Join("\n\n", Enumerable.Range(0, 10).Select(i => $"Paragraph {i}. " + new string('x', 200)));
        var passages = CaptureText.Passages(text, null, 500);
        Assert.Equal(5, passages.Count);
        Assert.StartsWith("Paragraph 0.", passages[0].Text);
    }

    [Fact]
    public void WordDocumentText()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "minutes.docx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open(), Encoding.UTF8);
            writer.Write("""
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                <w:p><w:r><w:t>Board minutes</w:t></w:r></w:p>
                <w:p><w:r><w:t xml:space="preserve">Motion to move the </w:t></w:r><w:r><w:t>fundraiser</w:t></w:r></w:p>
                <w:p><w:r><w:t>Treasurer</w:t><w:tab/><w:t>Jordan</w:t></w:r></w:p>
                </w:body></w:document>
                """);
        }
        Assert.Equal("Board minutes\nMotion to move the fundraiser\nTreasurer\tJordan", CaptureText.Docx(path));
        Assert.Equal("Board minutes\nMotion to move the fundraiser\nTreasurer\tJordan", CaptureText.FromFile(path, "minutes.docx", null)!.Value.Text);
    }

    [Fact]
    public void WhatKindItIs()
    {
        Assert.Equal(CaptureKind.Meeting, Captures.GuessKind(null, null, CaptureText.FromText(ZoomVtt, ".vtt").Segments));
        Assert.Equal(CaptureKind.Note, Captures.GuessKind(null, null, null));
        Assert.Equal(CaptureKind.Photo, Captures.GuessKind("IMG_2001.jpg", "image/jpeg", null));
        Assert.Equal(CaptureKind.Note, Captures.GuessKind("Recording 12.m4a", "audio/mp4", null));
        Assert.Equal(CaptureKind.Document, Captures.GuessKind("agenda.pdf", "application/pdf", null));
    }

    // ---- the calendar event ----------------------------------------------------------------------------------------

    private static readonly DateTime Day = new(2026, 12, 1);
    private static CalendarEvent Event(string title, int startHour, int endHour) =>
        new(title, Day.AddHours(startHour), Day.AddHours(endHour), false, "", "");

    [Fact]
    public void TheMeetingGoingOnOrJustOver()
    {
        var events = new[] { Event("Standup", 9, 10), Event("HGC board", 18, 20) };
        Assert.Equal("HGC board", Captures.PickEvent(events, Day.AddHours(20.25), null)?.Title);  // uploaded just after
        Assert.Equal("HGC board", Captures.PickEvent(events, Day.AddHours(19), null)?.Title);     // during
        Assert.Null(Captures.PickEvent(events, Day.AddHours(23.5), null));                          // too long after
    }

    [Fact]
    public void ARecordingsMiddleFindsItsMeeting()
    {
        // Uploaded at 8:30 pm, 90 minutes long: its middle was 7:45, in the board meeting, not the later call.
        var events = new[] { Event("HGC board", 18, 20), Event("Call with Mom", 20, 21) };
        Assert.Equal("HGC board", Captures.PickEvent(events, Day.AddHours(20.5), 90 * 60)?.Title);
    }

    // ---- the store ---------------------------------------------------------------------------------------------------

    private (Captures Captures, Loops Loops) Store()
    {
        Directory.CreateDirectory(_dir);
        var options = new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan", FullName = "Jordan Ellis" } };
        var loops = new Loops(options, NullLogger<Loops>.Instance);
        // Reading needs the model, the calendar and the rest: these tests stop at what's saved.
        var contacts = new Contacts(options, NullLogger<Contacts>.Instance);
        var people = new People(options, contacts, null!, null!, loops, NullLogger<People>.Instance);
        var captures = new Captures(options, null!, null!, null!, loops, people, null!, null!, null!, contacts, null!, null!, null!,
            NullLogger<Captures>.Instance);
        return (captures, loops);
    }

    [Fact]
    public async Task ATranscriptIsSavedWithItsSpeakersAndTheUserPickedOut()
    {
        var (captures, _) = Store();
        var c = await captures.AddAsync(new CaptureInput(Text: ZoomVtt, Source: "web"), CancellationToken.None);
        Assert.Equal(CaptureKind.Meeting, c.Kind);
        Assert.Equal(CaptureStatus.Pending, c.Status);
        Assert.Equal(["Jordan Ellis", "Talia Lee", "Caleb Park"], c.Speakers);
        Assert.Equal("Jordan Ellis", c.Me);
        Assert.Null(c.EventTitle);  // none chosen: the calendar is looked at when it's read
        Assert.Null(c.Note);
        Assert.Contains("Talia Lee: I'll have", captures.TextOf(c.Id));
    }

    [Fact]
    public async Task TheSameThingTwiceIsSavedOnce()
    {
        var (captures, _) = Store();
        var a = await captures.AddAsync(new CaptureInput(Text: "The gate code is 4826."), CancellationToken.None);
        var b = await captures.AddAsync(new CaptureInput(Text: "The gate code is 4826."), CancellationToken.None);
        Assert.Equal(a.Id, b.Id);
        Assert.Single(captures.List());
    }

    [Fact]
    public async Task AFileInPiecesIncludingOneSentTwice()
    {
        var (captures, _) = Store();
        var bytes = Encoding.UTF8.GetBytes(ZoomVtt);
        var id = captures.StartUpload();
        Assert.Equal(100, await captures.AppendUploadAsync(id, 0, new MemoryStream(bytes[..100]), CancellationToken.None));
        Assert.Equal(100, await captures.AppendUploadAsync(id, 0, new MemoryStream(bytes[..100]), CancellationToken.None));  // a retry
        Assert.Equal(bytes.Length, await captures.AppendUploadAsync(id, 100, new MemoryStream(bytes[100..]), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => captures.AppendUploadAsync(id, bytes.Length + 5, new MemoryStream([1]), CancellationToken.None));
        Assert.Null(await captures.AppendUploadAsync(Guid.NewGuid().ToString("N"), 0, new MemoryStream([1]), CancellationToken.None));

        var c = await captures.AddAsync(new CaptureInput(Upload: id, FileName: "GMT20261201-board.vtt", Source: "web"), CancellationToken.None);
        Assert.Equal(CaptureKind.Meeting, c.Kind);
        Assert.Equal("GMT20261201-board.vtt", c.FileName);
        Assert.Equal(bytes.Length, c.FileSize);
        Assert.NotNull(captures.FilePath(c.Id));
        Assert.Equal(3, c.Speakers.Count);
    }

    [Fact]
    public async Task AFileWithoutAnExtensionGetsOneFromItsType()
    {
        var (captures, _) = Store();
        var c = await captures.AddAsync(new CaptureInput(Data: Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]), FileName: "photo",
            MediaType: "image/jpeg", Note: "the receipt for the hall deposit"), CancellationToken.None);
        Assert.Equal(CaptureKind.Photo, c.Kind);
        Assert.Equal("photo.jpg", c.FileName);
        Assert.Equal("the receipt for the hall deposit", c.Note);
        Assert.EndsWith(".jpg", captures.FilePath(c.Id));
    }

    [Fact]
    public async Task ChangingWhoYouAreReadsItAgain()
    {
        var (captures, _) = Store();
        var c = await captures.AddAsync(new CaptureInput(Text: ZoomVtt), CancellationToken.None);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_dir, "delta.db")}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"UPDATE captures SET status = 'done' WHERE id = {c.Id}";
            cmd.ExecuteNonQuery();
        }
        var edited = captures.Edit(c.Id, new CaptureEdit(Me: "Talia Lee"))!;
        Assert.Equal("Talia Lee", edited.Me);
        Assert.Equal(CaptureStatus.Pending, edited.Status);
        var renamed = captures.Edit(c.Id, new CaptureEdit(Title: "Budget check-in"))!;
        Assert.Equal("Budget check-in", renamed.Title);
    }

    [Fact]
    public async Task DeletingTakesItsOpenLoopsButNotTheOnesActedOn()
    {
        var (captures, loops) = Store();
        var c = await captures.AddAsync(new CaptureInput(Text: ZoomVtt), CancellationToken.None);
        var sourceRef = Captures.SourceRef(c.Id);
        var open = loops.Add(Loops.Theirs, LoopSource.Meeting, "", "Talia Lee", null, "Send the updated budget", null, DateTimeOffset.Now, sourceRef)!.Value;
        var done = loops.Add(Loops.Mine, LoopSource.Meeting, "", "Caleb Park", null, "Book the hall", null, DateTimeOffset.Now, sourceRef)!.Value;
        loops.SetStatus(done, LoopStatus.Done);
        Assert.Equal(2, captures.LoopsOf(c.Id).Count);

        Assert.True(captures.Delete(c.Id));
        Assert.Null(captures.Get(c.Id));
        var left = loops.FromSource(sourceRef);
        Assert.DoesNotContain(left, l => l.Id == open);
        Assert.Contains(left, l => l.Id == done);
    }

    [Fact]
    public void LoopsLinkBackToTheirNote()
    {
        Assert.Equal(12, Captures.IdOf("capture:12"));
        Assert.Null(Captures.IdOf("<abc@mail>"));
        Assert.Null(Captures.IdOf(null));
    }

    // ---- names: who a name is, and who owes whom ---------------------------------------------------------------------

    private Contacts BoardContacts()
    {
        Directory.CreateDirectory(_dir);
        var contacts = new Contacts(new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan", FullName = "Jordan Ellis", Nicknames = ["Jay"] } },
            NullLogger<Contacts>.Instance);
        UploadedContact C(string id, string name, List<string>? nicknames = null, bool me = false) =>
            new(id, name, nicknames, null, null, null, null, null, null, null, me);
        // Pairs that share a last name, where the wrong person was once picked.
        contacts.Upload([C("0", "Jordan Ellis", me: true), C("1", "Leah Stone"), C("2", "Owen Stone"), C("3", "Jordan Mercer"), C("4", "Ray Mercer"),
            C("5", "Neil Fisher"), C("6", "Neil Lockhart"), C("7", "Ivy Barrett"), C("8", "Caleb Barrett", ["Caleb"]), C("9", "Wes Sutton"), C("10", "Keira Fisher")]);
        return contacts;
    }

    [Theory]
    [InlineData("Owen Stone", "Owen Stone")]
    [InlineData("Ray Mercer", "Ray Mercer")]
    [InlineData("Neil Lockhart", "Neil Lockhart")]
    [InlineData("Wesley Sutton", "Wes Sutton")]  // a short form of the first name, same last name
    [InlineData("Caleb", "Caleb Barrett")]            // a nickname
    [InlineData("caleb barrett", "Caleb Barrett")]
    [InlineData("Ray", "Ray Mercer")]              // the only Ray
    [InlineData("Grant Barrett", null)]               // a Barrett, but not one in the contacts
    [InlineData("Neil", null)]                     // two Neils: can't tell
    [InlineData("Stone", null)]
    [InlineData("", null)]
    public void ANameIsOnlyTheContactItPlainlyIs(string name, string? expected)
    {
        var contacts = BoardContacts();
        Assert.Equal(expected, contacts.Resolve(name)?.Name);
        Assert.Equal(expected ?? name.Trim(), contacts.NameFor(name));
    }

    [Fact]
    public void TheUsersOwnNames()
    {
        var names = BoardContacts().MyNames();
        Assert.Contains("Jordan", names);
        Assert.Contains("Jordan Ellis", names);
        Assert.Contains("Jay", names);
    }

    private static readonly string[] Me = ["Jordan", "Jordan Ellis", "Jay"];
    private static readonly string[] Board = ["Jordan Ellis", "Wesley Sutton", "Grant Barrett", "Neil Lockhart"];

    [Theory]
    [InlineData("Jordan Ellis", "Wesley Sutton", "mine")]   // the user does it
    [InlineData("Jay", "", "mine")]                           // by the name people call him
    [InlineData("Wesley Sutton", "Jay", "theirs")]          // "I still owe you that schedule, Jay": Wes owes the user
    [InlineData("Caleb", "Bob", null)]                           // Caleb contacting Bob isn't the user's
    [InlineData("Grant Barrett", "", null)]
    [InlineData("everyone", "", "mine")]
    [InlineData("", "Jordan", null)]                             // nobody said who
    public void WhoOwesWhom(string doer, string forWhom, string? expected) =>
        Assert.Equal(EnumText.Parse<LoopDirection>(expected), Captures.Direction(doer.Length > 0 ? doer : null, forWhom.Length > 0 ? forWhom : null, Me, "Jordan Ellis", Board));

    [Fact]
    public void AFirstNameIsTheUserOnlyWhenNoOtherSpeakerHasIt()
    {
        Assert.True(Captures.IsUser("Jordan", Me, "Jordan Ellis", Board));
        Assert.False(Captures.IsUser("Jordan", Me, "Jordan Ellis", [.. Board, "Jordan Mercer"]));
        Assert.True(Captures.IsUser("jordan ellis", Me, null, []));
    }

    [Fact]
    public void AQuoteCountsOnlyWhenItsReallyThere()
    {
        const string text = "[0:18:25] Wesley Sutton: The committee lists are all posted now. I know I still owe you that schedule, Jay.";
        Assert.Equal("I know I still owe you that schedule, Jay.", Captures.Verbatim("\"I know  I still owe you that schedule, Jay.\"", text));
        Assert.Null(Captures.Verbatim("Jordan will send Wes the write-ups.", text));
        Assert.Null(Captures.Verbatim("short", text));
    }
}
