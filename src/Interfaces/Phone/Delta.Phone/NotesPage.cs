using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Delta.Phone.Sealing;

namespace Delta.Phone;

/// <summary>
/// Notes: what you've given Delta to keep (meetings, conversations, notes, documents, photos and recordings), newest first,
/// with search by meaning ("what did Talia say about the budget"). Add: type a note, record one (or a conversation), take a
/// photo, or choose files (a Zoom transcript, a PDF, a recording). Delta reads each one: what you owe goes to Loops.
/// </summary>
public sealed class NotesPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };
    private readonly Entry _search = new() { Placeholder = "Search what was said or written", ReturnType = ReturnType.Search, ClearButtonVisibility = ClearButtonVisibility.WhileEditing };
    private CancellationTokenSource? _poll;

    public NotesPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Notes";
        this.Styled();
        ToolbarItems.Add(new ToolbarItem
        {
            Text = "Add",
            IconImageSource = DeltaTheme.IconSource(Icons.Add, 24, DeltaTheme.TextSecondary),
            Command = new Command(ShowAdd),
        });
        _search.Completed += async (_, _) => await LoadAsync();
        _search.TextChanged += async (_, e) =>
        {
            if (string.IsNullOrEmpty(e.NewTextValue) && !string.IsNullOrEmpty(e.OldTextValue))
            {
                await LoadAsync();
            }
        };
        // Each workspace keeps its own notes: the chosen one's.
        var top = new VerticalStackLayout
        {
            Padding = new Thickness(16, 8, 16, 0),
            Children = { new WorkspacePicker(delta, () => _ = LoadAsync(), "lists"), DeltaTheme.Field(_search) },
        };
        _content.Children.Add(new LoadingView());
        var refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        var grid = new Grid { RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)] };
        grid.Add(top, 0, 0);
        grid.Add(refresh, 0, 1);
        Content = grid;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        NoteRecorder.Changed += OnRecorder;
        await LoadAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        NoteRecorder.Changed -= OnRecorder;
        _poll?.Cancel();
    }

    private void OnRecorder(string what, string? _) =>
        MainThread.BeginInvokeOnMainThread(async () => { if (what is "sent" or "failed") await LoadAsync(); });

    private async Task LoadAsync()
    {
        _poll?.Cancel();
        var query = _search.Text?.Trim() ?? "";
        try
        {
            if (query.Length > 0)
            {
                ShowHits(await _delta.SearchNotesAsync(query), query);
                return;
            }
            var list = await _delta.GetNotesAsync();
            ShowList(list);
            if (list.OfType<JsonObject>().Any(NoteUi.Busy))
            {
                var poll = _poll = new CancellationTokenSource();
                _ = Task.Delay(5000, poll.Token).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(async () => await LoadAsync()),
                    poll.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
        }
    }

    private void ShowList(JsonArray list)
    {
        _content.Children.Clear();
        if (NoteRecorder.IsRecording)
        {
            _content.Children.Add(DeltaTheme.Card(DeltaTheme.Row(Icons.Mic, "Recording…", "Tap to see it or stop", onTap: OpenRecorderAsync)));
        }
        if (list.Count == 0)
        {
            _content.Children.Add(TripUi.Note("Nothing saved yet. Tap + to type a note, record one, take a photo or add a file (a Zoom transcript, " +
                "a PDF, a recording), or share one to Delta from another app. You can also tell Delta \"take a note: …\" in Chat."));
            return;
        }
        foreach (var c in list.OfType<JsonObject>())
        {
            _content.Children.Add(NoteUi.Card(c, () => Navigation.PushAsync(new NotePage(_delta, (long)c["id"]!, (string?)c["workspace"]))));
        }
    }

    private void ShowHits(JsonArray hits, string query)
    {
        _content.Children.Clear();
        if (hits.Count == 0)
        {
            _content.Children.Add(TripUi.Note($"Nothing matching “{query}”."));
            return;
        }
        foreach (var x in hits.OfType<JsonObject>())
        {
            var text = (string?)x["text"] ?? "";
            var head = string.Join(" · ", new[] { (string?)x["title"], NoteUi.When((string?)x["at"]),
                x["start"] is { } s ? NoteUi.Clock((double)s) : null, Workspaces.SharedWith((string?)x["workspace"], "lists", x["hidden"]) }.Where(t => !string.IsNullOrEmpty(t)));
            var body = new VerticalStackLayout
            {
                Spacing = 6,
                Children = { DeltaTheme.Eyebrow(NoteUi.KindIcon((string?)x["kind"]), head), DeltaTheme.Body(text.Length > 500 ? text[..500] + "…" : text, 14) },
            };
            _content.Children.Add(DeltaTheme.Card(body, () => Navigation.PushAsync(new NotePage(_delta, (long)x["captureId"]!, (string?)x["workspace"]))));
        }
    }

    private void ShowAdd() => DeltaSheet.Show("Add to Notes",
    [
        new(Icons.Edit, DeltaTheme.Blue, "Type or paste", "A note, or a transcript copied from Zoom", TypeAsync),
        new(Icons.Mic, DeltaTheme.Pink, NoteRecorder.IsRecording ? "Recording…" : "Record", "A voice note, or a conversation or meeting", OpenRecorderAsync),
        new(Icons.Camera, DeltaTheme.Teal, "Take a photo", "A whiteboard, a receipt, a letter", PhotoAsync),
        new(Icons.Notebook, DeltaTheme.Purple, "Choose files", "Zoom transcript (.vtt), PDF, Word, recordings, pictures", FilesAsync),
    ]);

    private Task OpenRecorderAsync() => Navigation.PushAsync(new RecordPage(_delta.ChosenWorkspace));

    private async Task TypeAsync()
    {
        var editor = new Editor { Placeholder = "What to keep", AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 140, MaximumHeightRequest = 360 };
        editor.Themed(Editor.TextColorProperty, DeltaTheme.Text).Themed(Editor.PlaceholderColorProperty, DeltaTheme.TextMuted);
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaTheme.Heading("Add a note", 20),
                DeltaTheme.Field(editor),
                DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
                {
                    if (string.IsNullOrWhiteSpace(editor.Text))
                    {
                        return;
                    }
                    close();
                    var (go, workspace) = await ChooseTargetAsync(this);
                    if (!go)
                    {
                        return;
                    }
                    var text = editor.Text;
                    await (workspace is null ? SaveAsync(() => _delta.AddNoteTextAsync(text))
                        : SendAsync(workspace, () => Sealed.SendNoteAsync(workspace, NoteUi.Sent(text: text))));
                }),
            },
        });
        await Task.Delay(300);
        editor.Focus();
    }

    private async Task PhotoAsync()
    {
        AskAttachment? photo;
        try
        {
            photo = await Attachments.TakePhotoAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't take a photo", ex.Message, "OK");
            return;
        }
        if (photo?.Data is { } data && await ChooseTargetAsync(this) is (true, var workspace))
        {
            var bytes = Convert.FromBase64String(data);
            var name = $"Photo {DateTime.Now:yyyy-MM-dd HHmm}.jpg";
            await (workspace is null ? SaveAsync(() => _delta.AddNoteFileAsync(new MemoryStream(bytes), bytes.Length, name, "image/jpeg"))
                : SendAsync(workspace, () => Sealed.SendNoteAsync(workspace, NoteUi.Sent(fileName: name, mediaType: "image/jpeg"), bytes)));
        }
    }

    private async Task FilesAsync()
    {
        IEnumerable<FileResult>? files;
        try
        {
            files = (await FilePicker.Default.PickMultipleAsync(new PickOptions { PickerTitle = "Add to Notes" }))?.OfType<FileResult>();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Couldn't open the files", ex.Message, "OK");
            return;
        }
        var list = files?.ToList() ?? [];
        if (list.Count == 0 || await ChooseTargetAsync(this) is not (true, var workspace))
        {
            return;
        }
        foreach (var file in list)
        {
            await (workspace is null ? SaveAsync(() => NoteUi.SendAsync(_delta, file))
                : SendAsync(workspace, () => NoteUi.SendToWorkspaceAsync(workspace, file)));
        }
    }

    /// <summary>
    /// Where a new note goes: Delta (null), or one of the workspaces this phone can send to (sealed here for it: Delta's model
    /// never reads it). Asked only when there's a workspace to choose; Go is false when the person cancelled.
    /// </summary>
    public static async Task<(bool Go, string? Workspace)> ChooseTargetAsync(Page page)
    {
        var targets = await Sealed.NoteTargetsAsync();
        if (targets.Count == 0)
        {
            return (true, null);
        }
        var options = targets.Select(t => $"The {t} workspace").Prepend("Delta").ToArray();
        var choice = await page.DisplayActionSheet("Save to", "Cancel", null, options);
        var index = choice is null ? -1 : Array.IndexOf(options, choice);
        return index < 0 ? (false, null) : (true, index == 0 ? null : targets[index - 1]);
    }

    /// <summary>A note sealed for a workspace: it isn't in Delta's notes, so there's nothing to open here afterwards.</summary>
    private async Task SendAsync(string workspace, Func<Task> send)
    {
        _content.Children.Insert(0, TripUi.Note($"Encrypting it for the {workspace} workspace and sending…"));
        try
        {
            await send();
            await LoadAsync();
            await DisplayAlertAsync($"Sent to the {workspace} workspace",
                "It's encrypted for that workspace: Delta only passed it on. The workspace reads it there; ask Delta about it any time.", "OK");
        }
        catch (Exception ex)
        {
            await LoadAsync();
            await DisplayAlertAsync("Couldn't send it", ex.Message, "OK");
        }
    }

    private async Task SaveAsync(Func<Task<JsonObject>> save)
    {
        _content.Children.Insert(0, TripUi.Note("Sending to Delta…"));
        try
        {
            var saved = await save();
            await LoadAsync();
            if (saved["id"] is { } id)
            {
                await Navigation.PushAsync(new NotePage(_delta, (long)id, _delta.ChosenWorkspace));
            }
        }
        catch (Exception ex)
        {
            await LoadAsync();
            await DisplayAlertAsync("Couldn't save it", ex.Message, "OK");
        }
    }
}

/// <summary>Recording a voice note or a conversation: the time, a level meter, Stop and save, or Discard.</summary>
public sealed class RecordPage : ContentPage
{
    private readonly Label _time = new() { FontSize = 56, FontAttributes = FontAttributes.Bold, HorizontalTextAlignment = TextAlignment.Center };
    private readonly ProgressBar _level = new() { HeightRequest = 8 };
    private readonly Label _status = DeltaTheme.Secondary("", 14);
    private readonly Entry _note = new() { Placeholder = "What is it? (optional: “Book club meeting”)" };
    private readonly Picker _target = new() { Title = "Save to", IsVisible = false };
    private IReadOnlyList<string> _targets = [];
    private readonly View _start;
    private readonly View _stop;
    private readonly View _discard;
    private IDispatcherTimer? _timer;

    /// <summary>Whose notes it goes to, as chosen on the notes page.</summary>
    private readonly string? _into;

    public RecordPage(string? into = null)
    {
        _into = into;
        Title = "Record";
        this.Styled();
        _time.Themed(Label.TextColorProperty, DeltaTheme.Text);
        _level.Themed(ProgressBar.ProgressColorProperty, DeltaTheme.Accent);
        _status.HorizontalTextAlignment = TextAlignment.Center;
        _start = DeltaTheme.SheetButton(Icons.Mic, "Start recording", true, StartAsync);
        _stop = DeltaTheme.SheetButton(Icons.Stop, "Stop and save", true, () => { NoteRecorder.Stop(); return Task.CompletedTask; });
        _discard = DeltaTheme.SheetButton(Icons.Delete, "Discard", false, async () =>
        {
            if (await DeltaSheet.ConfirmAsync("Discard the recording?", "It's deleted, not sent to Delta.", "Discard", Icons.Delete))
            {
                NoteRecorder.Stop(discard: true);
            }
        });
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(20, 32, 20, 28),
                Spacing = 18,
                Children =
                {
                    _time, _level, _status,
                    DeltaTheme.Field(_note),
                    _target,
                    _start, _stop, _discard,
                    DeltaTheme.Secondary("It keeps recording with the screen off. When you stop, it goes to Delta, which transcribes it on its own " +
                        "machine and reads it: what you owe goes to Loops. Let people know you're recording." + (Workspaces.SharedWith(into, "lists") is { } shared ? $" {shared}." : ""), 13),
                },
            },
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        NoteRecorder.Changed += OnChanged;
        if (!NoteRecorder.IsRecording && _targets.Count == 0)
        {
            _targets = await Sealed.NoteTargetsAsync();
            if (_targets.Count > 0)
            {
                _target.ItemsSource = _targets.Select(t => $"Save to the {t} workspace (encrypted for it)").Prepend("Save to Delta").ToList();
                _target.SelectedIndex = 0;
                _target.IsVisible = true;
            }
        }
        _timer = Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += (_, _) => Update();
        _timer.Start();
        Update();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        NoteRecorder.Changed -= OnChanged;
        _timer?.Stop();
    }

    private void OnChanged(string what, string? detail) => MainThread.BeginInvokeOnMainThread(async () =>
    {
        _status.Text = what switch
        {
            "sending" => "Sending to Delta…",
            "sent" => "Sent. Delta is transcribing it.",
            "failed" => $"Couldn't send it ({detail}). It's kept and sent the next time Delta opens.",
            _ => _status.Text,
        };
        Update();
        if (what == "sent")
        {
            await Task.Delay(1200);
            if (Navigation.NavigationStack.LastOrDefault() == this)
            {
                await Navigation.PopAsync();
            }
        }
    });

    private async Task StartAsync()
    {
        try
        {
            await NoteRecorder.StartAsync(string.IsNullOrWhiteSpace(_note.Text) ? null : _note.Text.Trim(),
                _target.SelectedIndex > 0 ? _targets[_target.SelectedIndex - 1] : null, _into);
            _status.Text = "Recording";
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't record: {ex.Message}";
        }
        Update();
    }

    private void Update()
    {
        var on = NoteRecorder.IsRecording;
        var t = NoteRecorder.Elapsed;
        _time.Text = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
        _level.Progress = NoteRecorder.Level;
        _start.IsVisible = !on;
        _stop.IsVisible = on;
        _discard.IsVisible = on;
        _note.IsEnabled = !on;
        _target.IsEnabled = !on;
    }
}
