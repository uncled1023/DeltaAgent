using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Delta.Phone.Sealing;

namespace Delta.Phone;

/// <summary>
/// One note: what it was, its summary, what was decided and left open, what it put in Loops, who you are among the speakers
/// and which calendar event it was (changing either reads it again), the photo, and the transcript or text.
/// </summary>
public sealed class NotePage : ContentPage
{
    private readonly DeltaClient _delta;
    private long _id;  // it and its workspace change when it's shared, or taken back

    /// <summary>The workspace the note is in: the one named (another workspace's item came from it), else the chosen one then.</summary>
    private string? _workspace;
    private bool _byMe;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 12 };
    private CancellationTokenSource? _poll;
    private bool _fullText;

    public NotePage(DeltaClient delta, long id, string? workspace = null)
    {
        _delta = delta;
        _id = id;
        _workspace = workspace ?? delta.ChosenWorkspace;
        Title = "Note";
        this.Styled();
        _content.Children.Add(new LoadingView());
        var refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _poll?.Cancel();
    }

    private async Task LoadAsync()
    {
        _poll?.Cancel();
        JsonObject? data;
        try
        {
            await _delta.GetPagePlacesAsync();
            _workspace ??= _delta.Places?.Default;
            if (Workspaces.DoersPlace is not null && Gid is { } gid)
            {
                (var now, _byMe) = await _delta.WhereAsync(gid);
                Take(now);
            }
            data = await _delta.GetNoteAsync(_id, _workspace);
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note(ex.Message.Contains("404", StringComparison.Ordinal) || ex.Message.Contains("gone", StringComparison.Ordinal)
                ? "This note isn't there any more." : $"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        if (data?["capture"] is not JsonObject c)
        {
            return;
        }
        Render(c, (string?)data["text"] ?? "", data["items"] as JsonArray ?? []);
        if (NoteUi.Busy(c))
        {
            var poll = _poll = new CancellationTokenSource();
            _ = Task.Delay(3000, poll.Token).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(async () => await LoadAsync()),
                poll.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
    }

    private string? Gid => _workspace is null ? null : $"{_workspace}:note:{_id}";

    /// <summary>It has another id once it's shared, or taken back.</summary>
    private void Take(string gid)
    {
        if (DeltaClient.Parts(gid) is { } at && long.TryParse(at.Local, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            (_workspace, _id) = (at.Owner, id);
        }
    }

    /// <summary>Shares it, or takes it back; a long recording is still on its way when this answers, and then the page closes.</summary>
    private async Task MoveAsync(Func<Task<string?>> move, string couldnt)
    {
        try
        {
            if (await move() is not { } now)
            {
                await DeltaSheet.NoticeAsync("It's on its way", "A long recording takes a while. You can carry on.");
                await Navigation.PopAsync();
                return;
            }
            Take(now);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync(couldnt, ex.Message, "OK");
        }
    }

    private void Render(JsonObject c, string text, JsonArray items)
    {
        _content.Children.Clear();
        var kind = (string?)c["kind"] ?? "note";
        var title = (string?)c["title"] is { Length: > 0 } t ? t : NoteUi.Busy(c) ? "Reading…" : "Untitled";
        Title = title;

        // What it is, and what came of it.
        var main = new VerticalStackLayout { Spacing = 8 };
        main.Children.Add(DeltaTheme.Eyebrow(NoteUi.KindIcon(kind), string.Join(" · ", new[]
        {
            NoteUi.KindName(kind), NoteUi.When((string?)c["at"]), c["duration"] is { } d && (double)d > 0 ? $"{Math.Round((double)d / 60)} min" : null,
            Workspaces.SharedWith(_workspace, "lists", c["hidden"]),
        }.Where(s => !string.IsNullOrEmpty(s)))));
        main.Children.Add(DeltaTheme.Heading(title, 22));
        if ((string?)c["eventTitle"] is { Length: > 0 } ev)
        {
            main.Children.Add(DeltaTheme.Secondary($"Calendar: {ev}", 13));
        }
        if ((string?)c["status"] == "failed")
        {
            main.Children.Add(TripUi.Note($"Delta couldn't read it: {(string?)c["error"]}"));
        }
        else if (NoteUi.Busy(c))
        {
            main.Children.Add(TripUi.Note((string?)c["progress"] ?? "Waiting to be read…"));
        }
        if ((string?)c["summary"] is { Length: > 0 } summary)
        {
            main.Children.Add(DeltaTheme.Body(summary, 15));
        }
        AddList(main, "Decided", c["decisions"] as JsonArray);
        AddList(main, "Left open", c["questions"] as JsonArray);
        _content.Children.Add(DeltaTheme.Card(main));

        // What it put in Loops.
        if (items.Count > 0)
        {
            var list = new VerticalStackLayout { Spacing = 2 };
            foreach (var i in items.OfType<JsonObject>())
            {
                var mine = (string?)i["direction"] == "mine";
                var status = (string?)i["status"] ?? "open";
                var sub = string.Join(" · ", new[] { mine ? "You owe" : $"Waiting on {(string?)i["person"]}", (string?)i["due"] is { } due ? NoteUi.Day(due) : null,
                    (string?)i["deadline"] is { } deadline ? $"deadline {NoteUi.Day(deadline)}" : null,
                    status == "open" ? null : status == "done" ? "done" : Words.Of(status) }.Where(s => s is not null));
                list.Children.Add(DeltaTheme.Row(mine ? Icons.Loops : Icons.Waiting, (string?)i["what"] ?? "", sub,
                    onTap: () => AppShell.GoToTabAsync("loops")));
            }
            _content.Children.Add(DeltaTheme.SectionLabel("Put in To-dos"));
            _content.Children.Add(DeltaTheme.Card(list));
        }

        // Who you are, which event, what kind: changing them reads it again.
        var details = new VerticalStackLayout { Spacing = 0 };
        var speakers = (c["speakers"] as JsonArray ?? []).Select(s => (string?)s).OfType<string>().ToList();
        if (speakers.Count > 0)
        {
            var me = (string?)c["me"];
            details.Children.Add(DeltaTheme.Row(Icons.Person, "You in this", me ?? "Not known: tap to pick yourself", onTap: () =>
            {
                DeltaSheet.Show("Which one is you?", [.. speakers.Select(s => new DeltaSheet.Item(Icons.Person, DeltaTheme.Blue, s, s == me ? "Now" : null,
                    () => EditAsync(new JsonObject { ["me"] = s }, "Got it. Reading it again."))),
                    new DeltaSheet.Item(Icons.Block, DeltaTheme.Gray, "None of them", null, () => EditAsync(new JsonObject { ["me"] = "" }, "Reading it again."))],
                    chevrons: false);
                return Task.CompletedTask;
            }));
        }
        details.Children.Add(DeltaTheme.Row(Icons.Event, "Calendar event", (string?)c["eventTitle"] ?? "None: tap to choose", onTap: () => PickEventAsync(c)));
        details.Children.Add(DeltaTheme.Row(NoteUi.KindIcon(kind), "What it is", NoteUi.KindName(kind), onTap: () =>
        {
            DeltaSheet.Show("What is it?", [.. NoteUi.Kinds.Select(k => new DeltaSheet.Item(NoteUi.KindIcon(k), DeltaTheme.Blue, NoteUi.KindName(k), k == kind ? "Now" : null,
                () => EditAsync(new JsonObject { ["kind"] = k }, "Changed. Reading it again.")))], chevrons: false);
            return Task.CompletedTask;
        }));
        details.Children.Add(DeltaTheme.Row(Icons.Edit, "Your note about it", (string?)c["note"] is { Length: > 0 } n ? n : "Anything Delta should know", onTap: async () =>
        {
            var answer = await DisplayPromptAsync("Your note about it", "What Delta should know (\"I'm the treasurer\", \"the club board\")",
                "Save", "Cancel", initialValue: (string?)c["note"] ?? "", maxLength: 500);
            if (answer is not null)
            {
                await EditAsync(new JsonObject { ["note"] = answer.Trim() }, "Saved. Reading it again.");
            }
        }));
        details.Children.Add(DeltaTheme.Row(Icons.Edit, "Rename", null, onTap: async () =>
        {
            var answer = await DisplayPromptAsync("Rename", null, "Save", "Cancel", initialValue: title, maxLength: 120);
            if (!string.IsNullOrWhiteSpace(answer))
            {
                await EditAsync(new JsonObject { ["title"] = answer.Trim() }, "Renamed.");
            }
        }));
        _content.Children.Add(DeltaTheme.SectionLabel("Details"));
        _content.Children.Add(DeltaTheme.Card(details));

        // The photo.
        if (((string?)c["mediaType"])?.StartsWith("image/", StringComparison.Ordinal) == true)
        {
            var image = new Image { Aspect = Aspect.AspectFit, HeightRequest = 320 };
            _content.Children.Add(DeltaTheme.Card(image));
            _ = LoadImageAsync(image);
        }

        // The words.
        if (text.Length > 0)
        {
            var transcript = speakers.Count > 0 || text.StartsWith("[", StringComparison.Ordinal);
            var shown = _fullText || text.Length <= 4000 ? text : text[..4000];
            var body = new VerticalStackLayout { Spacing = 6 };
            foreach (var line in shown.Split('\n').Where(l => l.Trim().Length > 0).Take(_fullText ? 3000 : 80))
            {
                body.Children.Add(NoteUi.Line(line, (string?)c["me"], transcript && speakers.Count > 0));
            }
            if (!_fullText && (text.Length > shown.Length || shown.Split('\n').Length > 80))
            {
                body.Children.Add(DeltaTheme.SheetButton(Icons.ExpandMore, "Show all", false, () => { _fullText = true; Render(c, text, items); return Task.CompletedTask; }));
            }
            _content.Children.Add(DeltaTheme.SectionLabel(transcript ? "Transcript" : "Text"));
            _content.Children.Add(DeltaTheme.Card(body));
        }

        _content.Children.Add(DeltaTheme.SheetButton(Icons.Refresh, "Read it again", false, async () =>
        {
            await _delta.RereadNoteAsync(_id, _workspace);
            await LoadAsync();
        }));
        if (_byMe && Gid is { } shared)
        {
            _content.Children.Add(DeltaTheme.SheetButton(Icons.Person, "Stop sharing", false, async () =>
            {
                if (await DeltaSheet.ConfirmAsync("Stop sharing it?", "It goes back to being only yours.", "Stop sharing", Icons.Person))
                {
                    await MoveAsync(() => _delta.StopSharingAsync(shared), "Couldn't stop sharing it");
                }
            }));
        }
        else if (!NoteUi.Busy(c) && Gid is { } own && Workspaces.CanShare(own))
        {
            _content.Children.Add(DeltaTheme.SheetButton(Icons.People, "Share", false, async () =>
            {
                if (Workspaces.People(Workspaces.DoersPlace, "lists") is { Count: > 1 } people)
                {
                    if (await PeoplePicker.AskAsync("Share this note?", "Whoever sees it can change it too. Its text and its file go with it. To-dos Delta found in it stay yours.",
                        people, all: true, "Share", Icons.People, "Pick someone to share it with.") is { } picked)
                    {
                        await MoveAsync(() => _delta.ShareAsync(own, without: [.. people.Select(p => p.Id).Except(picked)]), "Couldn't share it");
                    }
                }
                else if (await DeltaSheet.ConfirmAsync("Share this note?", $"{Workspaces.SharedWith(Workspaces.DoersPlace, "lists") ?? "Shared at home"}, who can change it too. " +
                    "Its text and its file go with it. To-dos Delta found in it stay yours.", "Share", Icons.People))
                {
                    await MoveAsync(() => _delta.ShareAsync(own), "Couldn't share it");
                }
            }));
        }
        if (!NoteUi.Busy(c) && Workspaces.DoersPlace is not null)
        {
            var hide = new VerticalStackLayout { Spacing = 8 };
            _content.Children.Add(hide);
            _ = HideUi.AddToAsync(hide, _delta, Gid, title, now => MoveAsync(() => Task.FromResult(now), "Couldn't open it"));
        }
        _content.Children.Add(DeltaTheme.SheetButton(Icons.Delete, "Delete", false, async () =>
        {
            if (await DeltaSheet.ConfirmAsync("Delete this note?", "Its text, its file and the open items it put in To-dos go too. Items you already acted on stay.",
                    "Delete", Icons.Delete))
            {
                await _delta.DeleteNoteAsync(_id, _workspace);
                await Navigation.PopAsync();
            }
        }));
    }

    private static void AddList(VerticalStackLayout into, string label, JsonArray? items)
    {
        var list = (items ?? []).Select(i => (string?)i).OfType<string>().ToList();
        if (list.Count == 0)
        {
            return;
        }
        into.Children.Add(DeltaTheme.SectionLabel(label));
        foreach (var item in list)
        {
            into.Children.Add(DeltaTheme.Body($"•  {item}", 14));
        }
    }

    private async Task LoadImageAsync(Image image)
    {
        try
        {
            var bytes = await _delta.GetNoteFileAsync(_id, _workspace);
            image.Source = ImageSource.FromStream(() => new MemoryStream(bytes));
        }
        catch (Exception)
        {
            image.IsVisible = false;
        }
    }

    private async Task PickEventAsync(JsonObject c)
    {
        JsonArray events;
        try
        {
            events = await _delta.NoteEventsAsync(DateTimeOffset.Parse((string?)c["at"] ?? DateTimeOffset.Now.ToString("o"), CultureInfo.InvariantCulture), _workspace);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't load the calendar", ex.Message, "OK");
            return;
        }
        var choices = events.OfType<JsonObject>().Select(e => new DeltaSheet.Item(Icons.Event, DeltaTheme.Blue, (string?)e["title"] ?? "", NoteUi.When((string?)e["start"]),
            () => EditAsync(new JsonObject
            {
                ["eventTitle"] = (string?)e["title"],
                ["eventStart"] = DateTimeOffset.Parse((string?)e["start"] ?? "", CultureInfo.InvariantCulture).ToString("o"),
            }, "Matched. Reading it again."))).ToList();
        choices.Add(new DeltaSheet.Item(Icons.Block, DeltaTheme.Gray, "None", null, () => EditAsync(new JsonObject { ["noEvent"] = true }, "Taken off the event.")));
        DeltaSheet.Show("Which event was it?", choices, chevrons: false);
    }

    private async Task EditAsync(JsonObject changes, string done)
    {
        try
        {
            await _delta.EditNoteAsync(_id, changes, _workspace);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't save that", ex.Message, "OK");
        }
    }
}

/// <summary>What the Notes screens share: a note's card, kinds and their icons, dates, a transcript line, sending a file.</summary>
public static class NoteUi
{
    public static readonly string[] Kinds = ["meeting", "conversation", "note", "document", "photo"];

    public static bool Busy(JsonObject c) => (string?)c["status"] is not ("done" or "failed");

    public static string KindName(string? kind) => kind switch
    {
        "meeting" => "Meeting",
        "conversation" => "Conversation",
        "document" => "Document",
        "photo" => "Photo",
        _ => "Note",
    };

    public static string KindIcon(string? kind) => kind switch
    {
        "meeting" => Icons.Groups,
        "conversation" => Icons.Forum,
        "document" => Icons.Notebook,
        "photo" => Icons.Camera,
        _ => Icons.Note,
    };

    private static DeltaTheme.Tone KindTone(string? kind) => kind switch
    {
        "meeting" => DeltaTheme.Blue,
        "conversation" => DeltaTheme.Teal,
        "document" => DeltaTheme.Purple,
        "photo" => DeltaTheme.Pink,
        _ => DeltaTheme.Amber,
    };

    /// <summary>A note in the list: its kind, title, when, the start of its summary, and whether it's still being read.</summary>
    public static View Card(JsonObject c, Func<Task> onTap)
    {
        var kind = (string?)c["kind"];
        var text = new VerticalStackLayout { Spacing = 3 };
        text.Children.Add(DeltaTheme.Body((string?)c["title"] is { Length: > 0 } t ? t : Busy(c) ? "Reading…" : "Untitled", 15)
            .Apply(l => l.FontAttributes = FontAttributes.Bold));
        text.Children.Add(DeltaTheme.Secondary(string.Join(" · ", new[] { KindName(kind), When((string?)c["at"]), (string?)c["eventTitle"], Workspaces.SharedWith((string?)c["workspace"], "lists", c["hidden"]) }
            .Where(s => !string.IsNullOrEmpty(s))), 12));
        if ((string?)c["summary"] is { Length: > 0 } summary)
        {
            text.Children.Add(DeltaTheme.Secondary(summary, 13).Apply(l => { l.MaxLines = 3; l.LineBreakMode = LineBreakMode.TailTruncation; }));
        }
        if ((string?)c["status"] == "failed")
        {
            text.Children.Add(DeltaTheme.Chip("Couldn't read it", DeltaTheme.DangerSoft, DeltaTheme.Danger).Apply(b => b.HorizontalOptions = LayoutOptions.Start));
        }
        else if (Busy(c))
        {
            text.Children.Add(DeltaTheme.Chip((string?)c["progress"] ?? "Waiting to be read", DeltaTheme.WarningSoft, DeltaTheme.Warning)
                .Apply(b => b.HorizontalOptions = LayoutOptions.Start));
        }
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        grid.Add(DeltaTheme.Badge(KindIcon(kind), KindTone(kind)), 0, 0);
        grid.Add(text, 1, 0);
        return DeltaTheme.Card(grid, onTap);
    }

    /// <summary>One line of the text: a transcript's "[0:01:23] Name: words" with the name in bold (yours in the accent).</summary>
    public static View Line(string line, string? me, bool named)
    {
        var m = System.Text.RegularExpressions.Regex.Match(line, @"^(?:\[(?<t>\d+:\d{2}:\d{2})\]\s)?(?:(?<n>[^:\[\]]{2,50}):\s)?(?<s>.*)$");
        var label = new Label { FontSize = 14, LineBreakMode = LineBreakMode.WordWrap };
        var spans = new FormattedString();
        if (m.Groups["t"].Success)
        {
            spans.Spans.Add(new Span { Text = Clock(TimeSpan.Parse(m.Groups["t"].Value, CultureInfo.InvariantCulture).TotalSeconds) + "  ", FontSize = 12 }.Themed(Span.TextColorProperty, DeltaTheme.TextMuted));
        }
        if (named && m.Groups["n"].Success)
        {
            var mine = m.Groups["n"].Value == me;
            spans.Spans.Add(new Span { Text = m.Groups["n"].Value + "  ", FontAttributes = FontAttributes.Bold }
                .Themed(Span.TextColorProperty, mine ? DeltaTheme.Accent : DeltaTheme.Text));
            spans.Spans.Add(new Span { Text = m.Groups["s"].Value }.Themed(Span.TextColorProperty, DeltaTheme.TextSecondary));
        }
        else
        {
            spans.Spans.Add(new Span { Text = m.Groups["t"].Success ? line[(m.Groups["t"].Length + 3)..] : line }.Themed(Span.TextColorProperty, DeltaTheme.TextSecondary));
        }
        label.FormattedText = spans;
        return label;
    }

    public static string When(string? iso) => DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
        ? at.ToLocalTime().ToString("ddd MMM d, h:mm tt", CultureInfo.CurrentCulture) : "";

    public static string Day(string ymd) => DateOnly.TryParse(ymd, CultureInfo.InvariantCulture, out var d) ? d.ToString("ddd MMM d", CultureInfo.CurrentCulture) : ymd;

    public static string Clock(double seconds) => TimeSpan.FromSeconds(Math.Floor(seconds)) is var t && t.TotalHours >= 1
        ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    /// <summary>A picked or shared file to Notes: pictures made upright and no bigger than Delta reads; the rest as they are.</summary>
    /// <summary>The same file, sealed here for a workspace instead (pictures made upright and sized the same way).</summary>
    public static async Task SendToWorkspaceAsync(string workspace, FileResult file, string? note = null)
    {
        var type = file.ContentType ?? "";
        if (type.StartsWith("image/", StringComparison.Ordinal) && await Attachments.FromImageAsync(file, file.FileName) is { Data: { } data })
        {
            await Sealed.SendNoteAsync(workspace, Sent(fileName: Path.ChangeExtension(file.FileName, ".jpg"), mediaType: "image/jpeg", note: note),
                Convert.FromBase64String(data));
            return;
        }
        await using var stream = await file.OpenReadAsync();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        await Sealed.SendNoteAsync(workspace, Sent(fileName: file.FileName, mediaType: type.Length > 0 ? type : null, note: note), copy.ToArray());
    }

    /// <summary>What a note sent to a workspace carries (its form's fields, as Delta's own notes take them).</summary>
    public static JsonObject Sent(string? text = null, string? fileName = null, string? mediaType = null, string? note = null, DateTimeOffset? at = null) => new()
    {
        ["text"] = text, ["fileName"] = fileName, ["mediaType"] = mediaType, ["note"] = note, ["source"] = "phone",
        ["at"] = (at ?? DateTimeOffset.Now).ToString("o"),
    };

    public static async Task<JsonObject> SendAsync(DeltaClient delta, FileResult file, string? note = null, string? workspace = null)
    {
        var type = file.ContentType ?? "";
        if (type.StartsWith("image/", StringComparison.Ordinal) && await Attachments.FromImageAsync(file, file.FileName) is { Data: { } data })
        {
            var bytes = Convert.FromBase64String(data);
            return await delta.AddNoteFileAsync(new MemoryStream(bytes), bytes.Length, Path.ChangeExtension(file.FileName, ".jpg"), "image/jpeg", note, workspace: workspace);
        }
        await using var stream = await file.OpenReadAsync();
        var length = stream.CanSeek ? stream.Length : 0;
        return await delta.AddNoteFileAsync(stream, length, file.FileName, type.Length > 0 ? type : null, note, workspace: workspace);
    }
}
