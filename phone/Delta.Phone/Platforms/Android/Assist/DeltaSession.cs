using Android.App.Assist;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Service.Voice;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Microsoft.Maui.Graphics.Platform;
using Delta.Phone.Assistant;
using Delta.Phone.Voice;
using Delta.Phone.WatchLink;
using Color = Android.Graphics.Color;
using View = Android.Views.View;
using ScrollView = Android.Widget.ScrollView;
using Orientation = Android.Widget.Orientation;

namespace Delta.Phone.Assist;

/// <summary>
/// Delta's overlay: a panel at the bottom of the screen over whatever app is open, with the orb,
/// the answer, chips (ask about this screen, camera, photo, file) and an input bar. It listens as
/// soon as it opens. The screen's text and a screenshot arrive from Android with the session; they
/// go to Delta only when "Ask about this screen" is on. Each opening starts a fresh topic (it's
/// summoned); the conversation is the same one as the app's chat ("Open Delta" continues there).
/// Built from native views: the overlay window isn't a MAUI page.
/// </summary>
public sealed class DeltaSession(Context context) : VoiceInteractionSession(context)
{
    private readonly OrbRenderer _orb = new();
    private readonly List<AskAttachment> _attachments = [];
    private DeltaClient? _delta;
    private SpeechListener? _speech;
    private ReplySpeaker? _speaker;
    private AssistantSettings? _settings;
    private Typeface? _icons;
    private bool _dark;

    private PlatformGraphicsView? _orbView;
    private TextView? _status;
    private TextView? _answer;
    private ScrollView? _answerScroll;
    private EditText? _input;
    private TextView? _action;
    private LinearLayout? _chips;
    private LinearLayout? _tray;
    private TextView? _plus;
    private View? _screenChip;
    private bool _useScreen;
    private AskAttachment? _screenText;
    private AskAttachment? _screenshot;
    private string? _screenApp;
    private bool _busy;
    private string? _turn;  // what Delta is answering here: the button stops it
    private bool _listening;
    private bool _freshDone;
    private bool _visible;

    private static void Log(string message) => Android.Util.Log.Info("DeltaAssist", message);

    public override void OnCreate()
    {
        base.OnCreate();
        Log("session created");
        var services = IPlatformApplication.Current?.Services;
        _delta = services?.GetService<DeltaClient>();
        _speech = services?.GetService<SpeechListener>();
        _speaker = services?.GetService<ReplySpeaker>();
        _settings = services?.GetService<AssistantSettings>();
        try
        {
            _icons = Typeface.CreateFromAsset(Context.Assets, "MaterialSymbolsRounded.ttf");
        }
        catch (Exception)
        {
            _icons = null;
        }
        if (_speech is not null)
        {
            _speech.Level += OnLevel;
            _speech.Partial += OnPartial;
        }
    }

    public override void OnDestroy()
    {
        if (_speech is not null)
        {
            _speech.Level -= OnLevel;
            _speech.Partial -= OnPartial;
        }
        base.OnDestroy();
    }

    // ---- the panel ------------------------------------------------------------------------

    public override View OnCreateContentView()
    {
        Log("creating the panel");
        _dark = true;  // the overlay sits on a dark veil over the app, whatever the system theme
        if (Window?.Window is { } window)
        {
            window.SetNavigationBarColor(Color.Transparent);
            window.SetStatusBarColor(Color.Transparent);
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                window.SetDecorFitsSystemWindows(false);  // edge to edge: the veil runs behind the system bars
            }
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                window.NavigationBarContrastEnforced = false;
                window.StatusBarContrastEnforced = false;
            }
        }
        var ctx = Context;
        var height = Context.Resources?.DisplayMetrics?.HeightPixels ?? Dp(800);

        // A veil over the app below: lighter at the top, deep at the bottom. Tap it to close.
        var root = new FrameLayout(ctx)
        {
            Background = new GradientDrawable(GradientDrawable.Orientation.TopBottom!,
                [Color.Argb(170, 12, 16, 36), Color.Argb(225, 20, 26, 61), Color.Argb(245, 31, 39, 96)]),
        };
        root.Click += (_, _) => Hide();
        root.SetClipChildren(false);

        // Open the full chat: a small round button, top right.
        var open = IconButton("\ue89e", Secondary, "#1B2148", 22, 0.08f, shadow: (0.45f, 14, 5));  // open_in_new
        open.SetTextSize(Android.Util.ComplexUnitType.Sp, 20);
        open.Click += (_, _) => OpenDelta();
        root.AddView(open, new FrameLayout.LayoutParams(Dp(44), Dp(44), GravityFlags.Top | GravityFlags.End)
            { TopMargin = Dp(48), RightMargin = Dp(16) });

        // The middle: the orb floating free (tap it to talk), what Delta is doing, then the answer.
        var middle = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        middle.SetClipChildren(false);
        middle.SetClipToPadding(false);
        middle.SetGravity(GravityFlags.CenterHorizontal);
        root.AddView(middle, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top) { TopMargin = (int)(height * 0.45) - Dp(150) });  // the orb's middle near the middle of the screen
        _orbView = new PlatformGraphicsView(ctx, _orb);
        _orbView.SetBackgroundColor(Color.Transparent);
        _orbView.BackgroundColor = Microsoft.Maui.Graphics.Colors.Transparent;
        _orbView.Click += async (_, _) => await ActionAsync();
        middle.AddView(_orbView, new LinearLayout.LayoutParams(Dp(220 * OrbRenderer.Room), Dp(220 * OrbRenderer.Room))
            { TopMargin = -Dp(40), BottomMargin = -Dp(40) });  // the glow's room overlaps the space around it

        _answer = Text("", 16, Primary);
        _answer.SetLineSpacing(Dp(3), 1f);
        _answerScroll = new ScrollView(ctx) { Visibility = ViewStates.Gone, Clickable = true };
        _answerScroll.SetPadding(Dp(20), Dp(16), Dp(20), Dp(16));
        _answerScroll.Background = Surface("#1B2148", Dp(24), 0.08f, (0.45f, 22, 10));
        _answerScroll.AddView(_answer);
        middle.AddView(_answerScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            { TopMargin = Dp(18), LeftMargin = Dp(16), RightMargin = Dp(16) });
        _answerScroll.ViewTreeObserver!.GlobalLayout += (_, _) =>
        {
            var max = (int)(height * 0.32);
            if (_answerScroll.Height > max)
            {
                _answerScroll.LayoutParameters!.Height = max;
                _answerScroll.RequestLayout();
            }
        };

        // The bottom: chips (this screen, what's attached), the "+" tray, the input pill.
        var bottom = new LinearLayout(ctx) { Orientation = Orientation.Vertical, Clickable = true };
        bottom.SetClipChildren(false);
        bottom.SetClipToPadding(false);
        var bottomParams = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom) { LeftMargin = Dp(12), RightMargin = Dp(12), BottomMargin = SystemBarHeight("navigation_bar_height") + Dp(32) };
        root.AddView(bottom, bottomParams);
        root.SetOnApplyWindowInsetsListener(new Insets((top, bottomInset) =>
        {
            bottomParams.BottomMargin = bottomInset + Dp(32);  // a clear step above the gesture bar and the screen's curved corners
            bottom.LayoutParameters = bottomParams;
            if (open.LayoutParameters is FrameLayout.LayoutParams op)
            {
                op.TopMargin = top + Dp(20);
                open.LayoutParameters = op;
            }
        }));

        _chips = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        _chips.SetClipChildren(false);
        var chipScroll = new HorizontalScrollView(ctx) { HorizontalScrollBarEnabled = false };
        chipScroll.SetClipToPadding(false);
        chipScroll.SetClipChildren(false);
        chipScroll.SetPadding(0, Dp(4), 0, Dp(8));
        chipScroll.AddView(_chips);
        bottom.AddView(chipScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            { BottomMargin = Dp(10), LeftMargin = Dp(4) });

        _tray = new LinearLayout(ctx) { Orientation = Orientation.Horizontal, Visibility = ViewStates.Gone };
        _tray.SetClipChildren(false);
        _tray.AddView(TrayButton("\ue412", "camera"), new LinearLayout.LayoutParams(Dp(56), Dp(56)) { RightMargin = Dp(12) });  // photo_camera
        _tray.AddView(TrayButton("\ue413", "photos"), new LinearLayout.LayoutParams(Dp(56), Dp(56)) { RightMargin = Dp(12) });  // photo_library
        _tray.AddView(TrayButton("\ue2c7", "file"), new LinearLayout.LayoutParams(Dp(56), Dp(56)));                          // folder
        bottom.AddView(_tray, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            { BottomMargin = Dp(12), LeftMargin = Dp(4) });

        var bar = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        bar.SetClipChildren(false);
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetPadding(Dp(7), Dp(7), Dp(7), Dp(7));
        bar.Background = Surface("#1B2148", Dp(28), 0.07f, (0.5f, 26, 10));
        var plus = IconButton("\ue145", Secondary, null);  // add
        plus.SetTextSize(Android.Util.ComplexUnitType.Sp, 28);
        plus.Click += (_, _) => ToggleTray();
        _plus = plus;
        bar.AddView(plus, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        _input = new EditText(ctx)
        {
            Hint = "Ask Delta",
            Background = null,
            InputType = InputTypes.ClassText | InputTypes.TextFlagCapSentences,
            ImeOptions = ImeAction.Send,
        };
        _input.SetTextColor(Primary);
        _input.SetHintTextColor(Muted);
        _input.SetTextSize(Android.Util.ComplexUnitType.Sp, 17);
        _input.SetSingleLine(true);
        _input.TextChanged += (_, _) => UpdateAction();
        _input.EditorAction += async (_, e) =>
        {
            if (e.ActionId == ImeAction.Send)
            {
                await SendTypedAsync();
            }
        };
        _input.FocusChange += (_, e) =>
        {
            if (e.HasFocus && _listening)
            {
                _speech?.Cancel();  // typing instead
            }
        };
        bar.AddView(_input, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _action = IconButton("\ue31d", ActionInk, "#8F9DFF", 18, 0.45f);
        _action.Click += async (_, _) => await ActionAsync();
        bar.AddView(_action, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        bottom.AddView(bar);

        return root;
    }

    public override void OnShow(Bundle? args, Android.Service.Voice.ShowFlags flags)
    {
        base.OnShow(args, flags);
        if (IPlatformApplication.Current?.Services is { } services && services.GetService<AssistantSettings>() is { IsRoom: true })
        {
            // In room mode there is one screen, and what was on it stays out of the question.
            Hide();
            _ = services.GetRequiredService<RoomDevice>().PokeAsync(tapped: false);
            return;
        }
        Log($"show (flags {flags}, restoring {AssistCarry.Restoring})");
        _visible = true;
        StartFrames();
        if (_tray is not null && _plus is not null)
        {
            _tray.Visibility = ViewStates.Gone;
            _plus.Text = "\ue145";
        }
        _attachments.Clear();
        if (AssistCarry.Restoring)
        {
            // Back from the camera or a picker: as it was, plus what was taken or picked.
            _input!.Text = AssistCarry.Text;
            _attachments.AddRange(AssistCarry.Attachments);
            _screenText = AssistCarry.ScreenText;
            _screenshot = AssistCarry.Screenshot;
            _screenApp = AssistCarry.ScreenApp;
            AssistCarry.Clear();
            SetOrb(OrbState.Idle, _attachments.Count > 0 ? "Ask about it, or just send" : "Ask Delta");
            RebuildChips();
            UpdateAction();
            return;
        }
        _screenText = null;
        _screenshot = null;
        _screenApp = null;
        _useScreen = false;
        _freshDone = false;
        _answerScroll!.Visibility = ViewStates.Gone;
        _input!.Text = "";
        RebuildChips();
        UpdateAction();
        _ = ListenAsync();
    }

    public override void OnHide()
    {
        Log("hide");
        _visible = false;
        if (_screen?.IsHeld == true)
        {
            _screen.Release();
        }
        if (_listening)
        {
            _speech?.Cancel();
        }
        base.OnHide();
    }

    // ---- the screen it opened over ----------------------------------------------------------

    public override void OnHandleAssist(AssistState state)
    {
        base.OnHandleAssist(state);
        Log($"assist data (structure: {state.AssistStructure is not null})");
        if (AssistCarry.Restoring || state.AssistStructure is not { } structure)
        {
            return;
        }
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < structure.WindowNodeCount; i++)
        {
            Walk(structure.GetWindowNodeAt(i)?.RootViewNode, sb);
        }
        var package = structure.ActivityComponent?.PackageName;
        _screenApp = AppName(package);
        if (sb.Length > 0)
        {
            _screenText = new AskAttachment("screen", null, null, sb.ToString(), _screenApp ?? "screen");
        }
        Context.MainExecutor?.Execute(new Java.Lang.Runnable(RebuildChips));
    }

    public override void OnHandleScreenshot(Bitmap? screenshot)
    {
        base.OnHandleScreenshot(screenshot);
        Log($"screenshot ({screenshot is not null})");
        if (AssistCarry.Restoring || screenshot is null)
        {
            return;
        }
        _screenshot = Attachments.FromBitmap(screenshot, "screenshot");
        Context.MainExecutor?.Execute(new Java.Lang.Runnable(RebuildChips));
    }

    /// <summary>Visible text on the screen, depth first, up to 8000 characters.</summary>
    private static void Walk(AssistStructure.ViewNode? node, System.Text.StringBuilder sb)
    {
        if (node is null || sb.Length > 8000 || node.Visibility != ViewStates.Visible)
        {
            return;
        }
        var text = node.TextFormatted?.ToString() ?? node.ContentDescription;
        if (!string.IsNullOrWhiteSpace(text))
        {
            sb.AppendLine(text.Trim());
        }
        for (var i = 0; i < node.ChildCount; i++)
        {
            Walk(node.GetChildAt(i), sb);
        }
    }

    private string? AppName(string? package)
    {
        if (package is null)
        {
            return null;
        }
        try
        {
            var pm = Context.PackageManager!;
            return pm.GetApplicationLabel(pm.GetApplicationInfo(package, 0));
        }
        catch (Exception)
        {
            return package;
        }
    }

    // ---- chips ------------------------------------------------------------------------------

    private void RebuildChips()
    {
        if (_chips is null)
        {
            return;
        }
        _chips.RemoveAllViews();
        if (_screenText is not null || _screenshot is not null)
        {
            _screenChip = Chip(_useScreen ? "" : "", _useScreen ? $"Asking about {_screenApp ?? "this screen"}" : $"Ask about {_screenApp ?? "this screen"}", _useScreen);
            _screenChip.Click += (_, _) =>
            {
                _useScreen = !_useScreen;
                RebuildChips();
                UpdateAction();
            };
            _chips.AddView(_screenChip);
        }
        foreach (var a in _attachments.ToList())
        {
            var chip = Chip("", a.Name, true);  // close: tap to remove
            chip.Click += (_, _) =>
            {
                _attachments.Remove(a);
                RebuildChips();
                UpdateAction();
            };
            _chips.AddView(chip);
        }
        _chips.Visibility = _chips.ChildCount > 0 ? ViewStates.Visible : ViewStates.Gone;
    }

    /// <summary>"+" opens a tray of three tiles (camera, photos, files); tapping it again closes it.</summary>
    private void ToggleTray()
    {
        if (_tray is null || _plus is null)
        {
            return;
        }
        var open = _tray.Visibility != ViewStates.Visible;
        _plus.Text = open ? "\ue5cd" : "\ue145";  // close / add
        if (open)
        {
            HideKeyboard();
            _tray.Alpha = 0f;
            _tray.TranslationY = Dp(12);
            _tray.Visibility = ViewStates.Visible;
            _tray.Animate()!.Alpha(1f).TranslationY(0f).SetDuration(180).Start();
        }
        else
        {
            _tray.Visibility = ViewStates.Gone;
        }
    }

    /// <summary>A round button with just an icon (the "+" tray).</summary>
    private View TrayButton(string icon, string mode)
    {
        var button = IconButton(icon, Color.ParseColor("#18205A"), "#B9C6FF", 20, 0.35f, shadow: (0.3f, 8, 3));
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 24);
        button.Click += (_, _) => Pick(mode);
        return button;
    }

    /// <summary>The picker needs an activity: carry the state, step aside, come back with the result.</summary>
    private void Pick(string mode)
    {
        {
            // The picker needs an activity: carry the state, step aside, come back with the result.
            AssistCarry.Text = _input?.Text ?? "";
            AssistCarry.Attachments.Clear();
            AssistCarry.Attachments.AddRange(_attachments);
            AssistCarry.ScreenText = _screenText;
            AssistCarry.Screenshot = _screenshot;
            AssistCarry.ScreenApp = _screenApp;
            if (_listening)
            {
                _speech?.Cancel();
            }
            StartAssistantActivity(AttachActivity.For(Context, mode));
            Hide();
        }
    }

    /// <summary>A chip like the app's: icon and label, each centred, on a soft indigo pill (periwinkle when on).</summary>
    private View Chip(string icon, string label, bool selected)
    {
        var ink = selected ? ActionInk : Color.ParseColor("#CDD5FF");
        var chip = new LinearLayout(Context) { Orientation = Orientation.Horizontal, Clickable = true };
        chip.SetGravity(GravityFlags.CenterVertical);
        chip.SetPadding(Dp(14), 0, Dp(16), 0);
        chip.Background = Surface(selected ? "#8F9DFF" : "#252D5C", Dp(18), 0.07f, (0.3f, 10, 4));
        if (_icons is not null)
        {
            var glyph = new TextView(Context) { Text = icon, Typeface = _icons, Gravity = GravityFlags.Center };
            glyph.SetIncludeFontPadding(false);
            glyph.SetTextSize(Android.Util.ComplexUnitType.Sp, 18);
            glyph.SetTextColor(ink);
            chip.AddView(glyph, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(8) });
        }
        var text = new TextView(Context) { Text = label, Gravity = GravityFlags.CenterVertical };
        text.SetIncludeFontPadding(false);
        text.SetTextSize(Android.Util.ComplexUnitType.Sp, 13);
        text.SetTypeface(text.Typeface, TypefaceStyle.Bold);
        text.SetTextColor(ink);
        text.SetMaxWidth(Dp(200));
        text.SetSingleLine(true);
        text.Ellipsize = TextUtils.TruncateAt.End;
        chip.AddView(text, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        chip.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(36)) { RightMargin = Dp(8) };
        return chip;
    }

    // ---- talking ------------------------------------------------------------------------------

    private void UpdateAction()
    {
        if (_action is null)
        {
            return;
        }
        var hasSomething = !string.IsNullOrWhiteSpace(_input?.Text) || _attachments.Count > 0 || _useScreen;
        _action.Text = _listening || _turn is not null ? "" : hasSomething && !_listening ? "" : "";  // stop / send / mic
        _action.Background = Surface(_listening || _turn is not null ? "#FF9A9A" : "#8F9DFF", Dp(18), 0.45f);
        _action.Alpha = _busy && _turn is null ? 0.5f : 1f;
    }

    private async Task ActionAsync()
    {
        if (_listening)
        {
            _speech?.Stop();
        }
        else if (_turn is { } turn && _delta is not null)
        {
            try
            {
                await _delta.StopAsync(turn);
            }
            catch (Exception ex)
            {
                Log($"couldn't stop the answer: {ex.Message}");
                SetOrb(OrbState.Error, "Couldn't stop it");
            }
        }
        else if (!string.IsNullOrWhiteSpace(_input?.Text) || _attachments.Count > 0 || _useScreen)
        {
            await SendTypedAsync();
        }
        else
        {
            await ListenAsync();
        }
    }

    private async Task SendTypedAsync()
    {
        var text = _input?.Text?.Trim() ?? "";
        if (_busy || (text.Length == 0 && _attachments.Count == 0 && !_useScreen))
        {
            return;
        }
        _input!.Text = "";
        HideKeyboard();
        await SendAsync(text, spoken: false);
    }

    private async Task ListenAsync()
    {
        if (_speech is null || _busy || _listening)
        {
            return;
        }
        _listening = true;
        SetOrb(OrbState.Listening, "Listening…");
        if (_input is not null)
        {
            _input.Text = "";
            _input.Hint = "Listening…";
        }
        UpdateAction();
        string? text = null;
        try
        {
            text = await _speech.ListenAsync(_settings?.PreferOnDeviceSpeech ?? true);
        }
        catch (Exception ex)
        {
            SetOrb(OrbState.Error, ex.Message);
            ShowAnswer($"I couldn't listen: {ex.Message}");
        }
        finally
        {
            _listening = false;
            _orb.TargetLevel = 0;
            if (_input is not null)
            {
                _input.Hint = "Ask Delta";
            }
            UpdateAction();
        }
        if (!_visible)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            if (_orb.State == OrbState.Listening)
            {
                SetOrb(OrbState.Idle, "Ask Delta");
            }
            _input!.Text = "";
            if (_showingHeard)
            {
                ShowAnswer("");  // words heard along the way, but nothing came of them
            }
            return;
        }
        _input!.Text = "";
        await SendAsync(text, spoken: true);
    }

    private async Task SendAsync(string text, bool spoken)
    {
        if (_delta is null)
        {
            return;
        }
        _busy = true;
        UpdateAction();
        var attachments = _attachments.ToList();
        if (_useScreen)
        {
            if (_screenshot is not null)
            {
                attachments.Insert(0, _screenshot with { Name = $"screenshot ({_screenApp ?? "screen"})" });
            }
            if (_screenText is not null)
            {
                attachments.Insert(0, _screenText);
            }
        }
        _attachments.Clear();
        _useScreen = false;
        RebuildChips();
        var question = text.Length > 0 ? text : "What's this?";
        // What you said stays in the card until the answer starts arriving; a typed question is already in view.
        ShowAnswer(spoken ? question : "");
        _showingHeard = spoken;
        SetOrb(OrbState.Thinking, Shorten(question));
        var partial = new System.Text.StringBuilder();
        var followUp = false;
        try
        {
            if (!_freshDone)
            {
                _freshDone = true;
                await _delta.NewTopicAsync();  // summoned: a fresh conversation
            }
            var reply = await _delta.AskStreamingAsync(question, "assist", (kind, value) => Context.MainExecutor?.Execute(new Java.Lang.Runnable(() =>
            {
                switch (kind)
                {
                    case "turn" when _busy:
                        _turn = value;
                        UpdateAction();
                        break;
                    case "lost":
                        SetOrb(OrbState.Thinking, "Reconnecting…");
                        break;
                    case "back":
                        SetOrb(OrbState.Thinking, Shorten(question));
                        break;
                    case "text":
                        _showingHeard = false;
                        partial.Append(value);
                        SetOrb(OrbState.Speaking, "Answering");
                        ShowAnswer(ReplyChunker.ToPlainText(partial.ToString()));
                        break;
                    case "tool":
                        SetOrb(OrbState.Thinking, $"Checking {ToolLabel(value)}…");
                        break;
                    case "reset":
                        partial.Clear();
                        ShowAnswer("");
                        break;
                }
            })), attachments: attachments);
            ShowAnswer(ReplyChunker.ToPlainText(reply.Text));
            SetOrb(OrbState.Idle, Shorten(question));
            if (spoken && _speaker is not null)
            {
                SetOrb(OrbState.Speaking, Shorten(question));
                await _speaker.SpeakIfWantedAsync(reply.Text);
                if (_visible && !_listening && !_busy)
                {
                    SetOrb(OrbState.Idle, Shorten(question));
                }
            }
            // You spoke and Delta asked you something back: listen for the answer, no wake word needed.
            followUp = spoken && _visible && ReplyChunker.EndsWithQuestion(reply.Text);
        }
        catch (TurnEndedException ex)
        {
            SetOrb(ex.Status == "stopped" ? OrbState.Idle : OrbState.Error, Shorten(question));
            ShowAnswer(ex.Message);
        }
        catch (AnswerPendingException ex)
        {
            SetOrb(OrbState.Offline, "Still working on it");
            ShowAnswer(ex.Message);
            ChatPage.NotifyChangedElsewhere();
        }
        catch (Exception ex)
        {
            SetOrb(OrbState.Error, "Couldn't reach Delta");
            ShowAnswer($"Couldn't reach Delta. {ex.Message}");
        }
        finally
        {
            _busy = false;
            _turn = null;
            UpdateAction();
        }
        if (followUp && _visible)
        {
            Log("the reply asks something: listening for the answer");
            Voice.Haptics.Buzz(60);
            await ListenAsync();
        }
    }

    private static string ToolLabel(string tool) => tool switch
    {
        "web_search" or "web_fetch" => "the web",
        "getCalendarEvents" => "your calendar",
        "emailsNeedingReply" or "recentEmails" or "searchEmails" => "email",
        "recentTexts" => "texts",
        "homeControl" => "the house",
        _ => Words.Of(tool),
    };

    private static string Shorten(string text) => text.Length > 60 ? text[..60] + "…" : text;

    private void OnLevel(float level) => _orb.TargetLevel = _listening ? level : 0;

    /// <summary>
    /// Your words as they're understood, while you talk: large in the card under the orb (it wraps, so the newest words
    /// show), and in the input with the cursor at the end (a single line shows its end, not its start).
    /// </summary>
    private void OnPartial(string text)
    {
        if (_listening && _input is not null)
        {
            Context.MainExecutor?.Execute(new Java.Lang.Runnable(() =>
            {
                if (!_listening)
                {
                    return;
                }
                _input.Text = text;
                _input.SetSelection(_input.Text?.Length ?? 0);
                _showingHeard = true;
                ShowAnswer(text);
                _answerScroll?.Post(() => _answerScroll.FullScroll(FocusSearchDirection.Down));
            }));
        }
    }

    private bool _showingHeard;  // the card holds what you're saying, not an answer

    private void OpenDelta()
    {
        var intent = new Intent("com.deltaagent.phone.OPEN_CHAT");
        intent.SetPackage(Context.PackageName);
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        StartAssistantActivity(intent);
        Hide();
    }

    private void HideKeyboard()
    {
        var imm = (InputMethodManager?)Context.GetSystemService(Context.InputMethodService);
        imm?.HideSoftInputFromWindow(_input?.WindowToken, HideSoftInputFlags.None);
        _input?.ClearFocus();
    }

    // ---- orb animation ----------------------------------------------------------------------

    /// <summary>Puts text in the answer card; the card only shows once there's something in it.</summary>
    private void ShowAnswer(string text)
    {
        _answer!.Text = text;
        _answerScroll!.Visibility = string.IsNullOrWhiteSpace(text) ? ViewStates.Gone : ViewStates.Visible;
    }

    private PowerManager.WakeLock? _screen;

    /// <summary>
    /// Keeps the screen on while Delta is listening, thinking or answering, and for 10 s after, so
    /// you can read the answer. Without it the lock screen's own 10 s timeout turns the screen off
    /// mid-turn (and that closes the panel). After that the phone's normal timeout applies again.
    /// </summary>
    private void KeepScreenOn(bool active)
    {
        if (!_visible)
        {
            return;
        }
        if (_screen is null)
        {
            var power = (PowerManager)Context.GetSystemService(Context.PowerService)!;
#pragma warning disable CA1422, CS0618
            _screen = power.NewWakeLock(WakeLockFlags.ScreenBright, "Delta:panel");
#pragma warning restore CA1422, CS0618
            _screen.SetReferenceCounted(false);  // each call resets the time instead of stacking
        }
        _screen.Acquire(active ? 120_000 : 10_000);
    }

    private void SetOrb(OrbState state, string status)
    {
        if (_orb.State != state)
        {
            _orb.State = state;
            _orb.StateSince = OrbRenderer.Now;
        }
        KeepScreenOn(state is OrbState.Listening or OrbState.Thinking or OrbState.Speaking);
        if (_status is not null)
        {
            _status.Text = status;
        }
    }

    private FrameCallback? _frames;

    private void StartFrames()
    {
        _frames ??= new FrameCallback(this);
        Choreographer.Instance?.PostFrameCallback(_frames);
    }

    private sealed class FrameCallback(DeltaSession session) : Java.Lang.Object, Choreographer.IFrameCallback
    {
        public void DoFrame(long frameTimeNanos)
        {
            if (!session._visible || session._orbView is null)
            {
                return;
            }
            session._orb.Time = OrbRenderer.Now;
            session._orbView.Invalidate();
            Choreographer.Instance?.PostFrameCallback(this);
        }
    }

    // ---- look ---------------------------------------------------------------------------------

    // Midnight (docs/design).
    private Color Primary => Color.ParseColor("#EEF0FF");
    private Color Secondary => Color.ParseColor("#AAB2D8");
    private Color Muted => Color.ParseColor("#7A83B3");
    private Color Accent => Color.ParseColor("#8F9DFF");
    private static Color ActionInk => Color.ParseColor("#10164A");

    private TextView Text(string text, float sp, Color color)
    {
        var view = new TextView(Context) { Text = text };
        view.SetTextSize(Android.Util.ComplexUnitType.Sp, sp);
        view.SetTextColor(color);
        return view;
    }

    private TextView IconButton(string glyph, Color color, string? background, int radius = 25, float edge = 0.08f, (float Alpha, int Blur, int Dy)? shadow = null)
    {
        var button = new TextView(Context) { Text = glyph, Gravity = GravityFlags.Center };
        if (_icons is not null)
        {
            button.Typeface = _icons;
        }
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 24);
        button.SetTextColor(color);
        if (background is not null)
        {
            button.Background = Surface(background, Dp(radius), edge, shadow);
        }
        return button;
    }

    /// <summary>
    /// A Midnight surface, drawn like the app's cards: a solid rounded fill with a 1dp lit top edge
    /// (white at the top of the border, fading out a quarter of the way down), and a rounded
    /// outline so its elevation shadow is rounded too.
    /// </summary>
    private Drawable Surface(string color, float radius, float edge, (float Alpha, int Blur, int Dy)? shadow = null) =>
        new MidnightSurface(Color.ParseColor(color), radius, edge, Dp(1),
            shadow is { } sh ? (sh.Alpha, Dp(sh.Blur) * 0.8f, Dp(sh.Dy)) : null);

    /// <remarks>
    /// The shadow is drawn by the surface itself (a blurred copy of its rounded shape, offset down),
    /// like the app's, so it follows the corners exactly. It spills outside the view, so the
    /// overlay's containers don't clip their children.
    /// </remarks>
    private sealed class MidnightSurface(Color fill, float radius, float edge, float stroke, (float Alpha, float Blur, float Dy)? shadow) : Drawable
    {
        private readonly Android.Graphics.Paint _fill = new(PaintFlags.AntiAlias) { Color = fill };
        private readonly Android.Graphics.Paint _edge = new(PaintFlags.AntiAlias);
        private Android.Graphics.Paint? _shadow;

        public override void Draw(Android.Graphics.Canvas canvas)
        {
            var b = Bounds;
            var r = new Android.Graphics.RectF(b.Left, b.Top, b.Right, b.Bottom);
            if (shadow is { } sh)
            {
                if (_shadow is null)
                {
                    _shadow = new Android.Graphics.Paint(PaintFlags.AntiAlias) { Color = fill };
                    _shadow.SetShadowLayer(sh.Blur, 0, sh.Dy, Color.Argb((int)(sh.Alpha * 255), 0, 0, 0));
                }
                canvas.DrawRoundRect(r, radius, radius, _shadow);
            }
            canvas.DrawRoundRect(r, radius, radius, _fill);
            if (edge > 0)
            {
                _edge.SetStyle(Android.Graphics.Paint.Style.Stroke);
                _edge.StrokeWidth = stroke;
                using var shader = new Android.Graphics.LinearGradient(0, b.Top, 0, b.Top + b.Height() * 0.25f,
                    Color.Argb((int)(edge * 255), 255, 255, 255), Color.Argb(0, 255, 255, 255), Android.Graphics.Shader.TileMode.Clamp!);
                _edge.SetShader(shader);
                var inset = stroke / 2;
                canvas.DrawRoundRect(new Android.Graphics.RectF(r.Left + inset, r.Top + inset, r.Right - inset, r.Bottom - inset), radius - inset, radius - inset, _edge);
                _edge.SetShader(null);
            }
        }

        public override void GetOutline(Android.Graphics.Outline outline) => outline.SetRoundRect(Bounds, radius);

        public override void SetAlpha(int alpha) => _fill.Alpha = alpha;

        public override void SetColorFilter(ColorFilter? colorFilter) => _fill.SetColorFilter(colorFilter);

        [Obsolete("Deprecated in Android")]
        public override int Opacity => (int)Android.Graphics.Format.Translucent;
    }

    /// <summary>A system bar's height in pixels (until the window's insets arrive).</summary>
    private int SystemBarHeight(string name)
    {
        var res = Context.Resources;
        var id = res?.GetIdentifier(name, "dimen", "android") ?? 0;
        return id > 0 ? res!.GetDimensionPixelSize(id) : Dp(24);
    }

    /// <summary>Hands the system bars' top and bottom insets to a callback.</summary>
    private sealed class Insets(Action<int, int> apply) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars());
                apply(bars.Top, bars.Bottom);
            }
            else
            {
#pragma warning disable CA1422
                apply(insets.SystemWindowInsetTop, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
            }
            return insets;
        }
    }

    private static GradientDrawable Rounded(string color, float radius)
    {
        var d = new GradientDrawable();
        d.SetColor(Color.ParseColor(color));
        d.SetCornerRadius(radius);
        return d;
    }

    private int Dp(float dp) => (int)(dp * (Context.Resources?.DisplayMetrics?.Density ?? 3f) + 0.5f);
}
