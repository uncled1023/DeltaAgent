using System.Globalization;
using System.Text.Json.Nodes;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Widget;
using Delta.Phone.Assistant;
using Delta.Phone.Assist;

namespace Delta.Phone.Widget;

/// <summary>
/// Fills in the Today widget (<see cref="DeltaWidget"/>) from Delta's /api/today, the same answer the Today screen
/// shows. The last answer is kept in a file, so the widget draws at once (and while Delta is unreachable, with "as of"
/// in the corner) and only the fetch waits on the network.
/// </summary>
/// <remarks>
/// Fresh content comes from: the Today screen loading (it hands its answer over, no second request); a Delta
/// notification arriving (EventPump); the screen turning on, when the last fetch is over 5 minutes old; every 15 minutes
/// while the background service runs; and Android's own 30-minute update when it doesn't.
/// The home screen and the lock screen get the same content.
/// </remarks>
public static class DeltaWidgetUpdater
{
    private const string Tag = "DeltaWidget";
    private const string CacheName = "widget-today.json";
    private const string FetchedKey = "widgetTodayFetched";
    private static readonly TimeSpan MinFetchGap = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ScreenOnStale = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LoopEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ShowAsOfAfter = TimeSpan.FromMinutes(30);

    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static DateTime s_lastFetch = DateTime.MinValue;
    private static CancellationTokenSource? s_loop;
    private static ScreenOnReceiver? s_screenOn;
    private static Typeface? s_icons;

    private static string CachePath => System.IO.Path.Combine(FileSystem.AppDataDirectory, CacheName);

    public static int[] WidgetIds(Context context) =>
        AppWidgetManager.GetInstance(context)?.GetAppWidgetIds(new ComponentName(context, Java.Lang.Class.FromType(typeof(DeltaWidget)))) ?? [];

    // ---- getting the content ----------------------------------------------------------------------------

    /// <summary>The Today screen just loaded this: show it on the widget too.</summary>
    public static void Publish(Context context, JsonObject today, DateTimeOffset? savedAt = null)
    {
        if (WidgetIds(context).Length == 0)
        {
            return;
        }
        Save(today, savedAt ?? DateTimeOffset.UtcNow);
        s_lastFetch = DateTime.UtcNow;
        Render(context);
    }

    /// <summary>Fetches Today from Delta and redraws. Skipped when there's no widget, or it was fetched in the last minute (unless forced).</summary>
    public static async Task RefreshAsync(Context context, bool force = false, CancellationToken ct = default)
    {
        if (WidgetIds(context).Length == 0 || (!force && DateTime.UtcNow - s_lastFetch < MinFetchGap))
        {
            return;
        }
        if (!await s_gate.WaitAsync(0, ct))
        {
            return;  // a fetch is already running
        }
        try
        {
            var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>();
            if (delta is not null && IPlatformApplication.Current?.Services.GetService<AssistantSettings>()?.IsPaired == true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var today = (JsonObject)(await delta.GetTodayAsync(LocationReporter.Latest, timeout.Token)).DeepClone();
                // A Sealed workspace's rows: opened only where its content may be spoken (this is on the lock screen too).
                await Delta.Phone.Sealing.Sealed.OpenCardsAsync(today, glance: true);
                if (today.Count > 0)
                {
                    // From the phone's saved copy when Delta is unreachable: keep its age, so the widget says "as of".
                    Save(today, delta.LastSavedAt ?? DateTimeOffset.UtcNow);
                }
                s_lastFetch = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info(Tag, $"refresh failed: {ex.Message}");
        }
        finally
        {
            s_gate.Release();
        }
        Render(context);  // also when it failed: the "as of" label moves on
    }

    /// <summary>Runs inside the background service: every 15 minutes, and when the screen comes on after 5 minutes.</summary>
    public static void Start(Context context)
    {
        if (s_loop is not null)
        {
            return;
        }
        var cts = s_loop = new CancellationTokenSource();
        var app = context.ApplicationContext ?? context;
        s_screenOn = new ScreenOnReceiver();
        app.RegisterReceiver(s_screenOn, new IntentFilter(Intent.ActionScreenOn));
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                await RefreshAsync(app, force: true, cts.Token);
                await Task.Delay(LoopEvery, cts.Token).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        });
    }

    public static void Stop(Context context)
    {
        s_loop?.Cancel();
        s_loop = null;
        if (s_screenOn is { } receiver)
        {
            try
            {
                (context.ApplicationContext ?? context).UnregisterReceiver(receiver);
            }
            catch (Java.Lang.IllegalArgumentException)
            {
                // not registered
            }
            s_screenOn = null;
        }
    }

    private sealed class ScreenOnReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (context is not null && DateTime.UtcNow - s_lastFetch > ScreenOnStale)
            {
                _ = RefreshAsync(context.ApplicationContext ?? context);
            }
        }
    }

    private static void Save(JsonObject today, DateTimeOffset savedAt)
    {
        try
        {
            File.WriteAllText(CachePath, today.ToJsonString());
            Preferences.Set(FetchedKey, savedAt.ToUnixTimeMilliseconds());
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn(Tag, $"couldn't save: {ex.Message}");
        }
    }

    private static (JsonObject? Today, DateTimeOffset At) Load()
    {
        try
        {
            if (File.Exists(CachePath) && JsonNode.Parse(File.ReadAllText(CachePath)) is JsonObject today)
            {
                return (today, DateTimeOffset.FromUnixTimeMilliseconds(Preferences.Get(FetchedKey, 0L)));
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn(Tag, $"couldn't read the saved copy: {ex.Message}");
        }
        return (null, default);
    }

    // ---- drawing -----------------------------------------------------------------------------------------

    /// <summary>Redraws every Today widget (or just these) from the saved answer.</summary>
    public static void Render(Context context, int[]? ids = null)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context)!;
            var (saved, at) = Load();
            // Worded for now, not for when it was fetched (between fetches, or hours old while Delta is down).
            var today = saved is null ? null : TodayAging.At(saved, DateTime.Now);
            foreach (var id in ids ?? WidgetIds(context))
            {
                var width = manager.GetAppWidgetOptions(id)?.GetInt(AppWidgetManager.OptionAppwidgetMinWidth) ?? 0;
                manager.UpdateAppWidget(id, Build(context, today, at, width));
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn(Tag, $"render failed: {ex}");  // never crash the app over the widget
        }
    }

    /// <summary>
    /// The widget as <paramref name="t"/> says, every part of it: the home screen keeps the views it drew and applies a new
    /// update on top of them (same layout, so they aren't inflated again), so a part that was shown once and isn't now must be
    /// hidden here, or it stays, with what it said then (an alert long cleared stayed for hours).
    /// </summary>
    private static RemoteViews Build(Context context, JsonObject? t, DateTimeOffset at, int widthDp)
    {
        var narrow = widthDp is > 0 and < 230;
        var v = new RemoteViews(context.PackageName, Resource.Layout.delta_widget);
        v.SetOnClickPendingIntent(Android.Resource.Id.Background, LinkIntent(context, "delta://today"));
        v.SetOnClickPendingIntent(Resource.Id.header, LinkIntent(context, "delta://today"));
        v.SetOnClickPendingIntent(Resource.Id.talk, TalkIntent(context));
        // Everything that's there only sometimes starts hidden; what this answer has is shown below.
        foreach (var part in (int[])[Resource.Id.weather, Resource.Id.alert, Resource.Id.blurb, Resource.Id.footer, Resource.Id.stale,
            Resource.Id.pill_owe, Resource.Id.pill_waiting, Resource.Id.pill_replies, Resource.Id.pill_packages])
        {
            v.SetViewVisibility(part, Android.Views.ViewStates.Gone);
        }

        if (t is null)
        {
            var paired = IPlatformApplication.Current?.Services.GetService<AssistantSettings>()?.IsPaired == true;
            v.SetTextViewText(Resource.Id.date, DateTime.Now.ToString("dddd, MMMM d", CultureInfo.CurrentCulture).ToUpperInvariant());
            v.SetTextViewText(Resource.Id.greeting, "Delta");
            v.SetTextViewText(Resource.Id.empty, paired ? "Couldn't reach Delta yet. Tap to open Today." : "Open Delta and pair it to see your day here.");
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                v.SetRemoteAdapter(Resource.Id.list, new RemoteViews.RemoteCollectionItems.Builder().Build());  // no rows from before
                v.SetEmptyView(Resource.Id.list, Resource.Id.empty);
            }
            return v;
        }

        // Header: date, greeting, weather.
        v.SetTextViewText(Resource.Id.date, ((string?)t["date"] ?? DateTime.Now.ToString("dddd, MMMM d", CultureInfo.CurrentCulture)).ToUpperInvariant());
        v.SetTextViewText(Resource.Id.greeting, (string?)t["name"] is { Length: > 0 } name ? $"{(string?)t["greeting"] ?? "Hello"}, {name}" : (string?)t["greeting"] ?? "Hello");
        v.SetTextViewText(Resource.Id.empty, "Open Delta for the rest of your day.");
        if (t["weather"] is JsonObject w)
        {
            v.SetViewVisibility(Resource.Id.weather, Android.Views.ViewStates.Visible);
            v.SetImageViewBitmap(Resource.Id.weather_icon, Glyph(context, TodayPage.WeatherIcon((string?)w["condition"], (bool?)w["isDay"]), Rgb("#A5B4FF"), 30));
            v.SetTextViewText(Resource.Id.weather_temp, $"{w["temperature"]}°");
            var range = w["high"] is null || narrow ? "" : $"H {w["high"]}° · L {w["low"]}°";
            v.SetTextViewText(Resource.Id.weather_range, range);
            v.SetViewVisibility(Resource.Id.weather_range, range.Length > 0 ? Android.Views.ViewStates.Visible : Android.Views.ViewStates.Gone);
            v.SetContentDescription(Resource.Id.weather, $"{w["temperature"]} degrees, {(string?)w["text"]}");
            v.SetOnClickPendingIntent(Resource.Id.weather, LinkIntent(context, "weather:"));
        }

        if ((t["alerts"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault() is { } alert)
        {
            v.SetViewVisibility(Resource.Id.alert, Android.Views.ViewStates.Visible);
            v.SetImageViewBitmap(Resource.Id.alert_icon, Glyph(context, Icons.Warning, Rgb("#FFD98A"), 16));
            v.SetTextViewText(Resource.Id.alert_text, (string?)alert["title"] ?? "");
            v.SetOnClickPendingIntent(Resource.Id.alert, LinkIntent(context, "delta://today"));
        }
        if ((string?)t["brief"]?["blurb"] is { Length: > 0 } blurb)
        {
            v.SetViewVisibility(Resource.Id.blurb, Android.Views.ViewStates.Visible);
            v.SetTextViewText(Resource.Id.blurb, blurb);
        }

        // Everything else the Today screen has, as a list that fills the widget and scrolls.
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            var items = new RemoteViews.RemoteCollectionItems.Builder().SetHasStableIds(true).SetViewTypeCount(3);
            var id = 0L;
            foreach (var row in Rows(context, t, narrow))
            {
                items.AddItem(++id, row);
            }
            v.SetRemoteAdapter(Resource.Id.list, items.Build());
            v.SetEmptyView(Resource.Id.list, Resource.Id.empty);
            v.SetPendingIntentTemplate(Resource.Id.list, ListTapTemplate(context));
        }

        // What needs you, and how old this is.
        var pills = Pills(t);
        var stale = DateTimeOffset.UtcNow - at > ShowAsOfAfter;
        if (pills.Count > 0 || stale)
        {
            v.SetViewVisibility(Resource.Id.footer, Android.Views.ViewStates.Visible);
        }
        foreach (var p in pills)
        {
            v.SetViewVisibility(p.Id, Android.Views.ViewStates.Visible);
            v.SetImageViewBitmap(p.IconId, Glyph(context, p.Icon, Rgb(p.Color), 14));
            v.SetTextViewText(p.TextId, p.Text);
            v.SetContentDescription(p.Id, p.Description);
            v.SetOnClickPendingIntent(p.Id, LinkIntent(context, p.Link));
        }
        if (stale)
        {
            v.SetViewVisibility(Resource.Id.stale, Android.Views.ViewStates.Visible);
            var local = at.ToLocalTime();
            var asOf = local.Date == DateTime.Today
                ? $"as of {local.ToString("t", CultureInfo.CurrentCulture)}"
                : $"as of {local.ToString("ddd t", CultureInfo.CurrentCulture)}";
            // Old because Delta can't be reached (not just between fetches): say so.
            var offline = IPlatformApplication.Current?.Services.GetService<DeltaClient>()?.Reachable == false;
            v.SetTextViewText(Resource.Id.stale, offline ? $"Delta offline · {asOf}" : asOf);
        }
        return v;
    }

    /// <summary>The list, in the Today screen's order: up next, the brief, needs you, noticed, packages, trip, coming up, talk to.</summary>
    private static IEnumerable<RemoteViews> Rows(Context context, JsonObject t, bool narrow)
    {
        yield return Section(context, "Up next");
        var events = (t["events"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (events.Count == 0)
        {
            yield return Item(context, Badge(context, Icons.Event, DeltaTheme.Gray), "Nothing on the calendar",
                "Today or tomorrow. Tap for the next two weeks.", null, "delta://schedule");
        }
        foreach (var e in events)
        {
            yield return Event(context, e, narrow);
        }

        if (t["brief"]?["items"] is JsonArray { Count: > 0 } brief)
        {
            yield return Section(context, "Today's brief");
            foreach (var b in brief.OfType<JsonObject>())
            {
                var (icon, tone) = TodayPage.BriefStyle((string?)b["category"] ?? "note");
                yield return Item(context, Badge(context, icon, tone), (string?)b["title"] ?? "", (string?)b["detail"], (string?)b["when"], (string?)b["link"]);
            }
        }
        if (t["needsYou"] is JsonArray { Count: > 0 } needs)
        {
            yield return Section(context, "Needs you");
            foreach (var n in needs.OfType<JsonObject>())
            {
                var person = (string?)n["person"];
                var lead = person is { Length: > 0 } ? Avatar(context, person) : Badge(context, Icons.Done, DeltaTheme.Amber);
                yield return Item(context, lead, (string?)n["title"] ?? "", (string?)n["note"], (bool?)n["urgent"] == true ? "Overdue" : null,
                    (string?)n["link"] ?? "delta://loops");
            }
        }
        if (t["noticed"] is JsonArray { Count: > 0 } noticed)
        {
            yield return Section(context, "Delta noticed");
            foreach (var n in noticed.OfType<JsonObject>())
            {
                var (icon, tone) = TodayPage.NoticedStyle((string?)n["kind"] ?? "");
                yield return Item(context, Badge(context, icon, tone), (string?)n["title"] ?? "", (string?)n["detail"], (string?)n["when"],
                    (string?)n["link"] ?? "delta://today");
            }
        }
        if (t["packages"] is JsonArray { Count: > 0 } packages)
        {
            yield return Section(context, "Packages");
            foreach (var p in packages.OfType<JsonObject>())
            {
                var waiting = (bool?)p["waiting"] == true;
                var tone = (string?)p["tone"] is "bad" or "warn" ? DeltaTheme.Amber : DeltaTheme.Teal;
                yield return Item(context, Badge(context, waiting ? Icons.Mailbox : Icons.Shipping, tone), (string?)p["title"] ?? "",
                    (string?)p["subtitle"], (string?)p["chip"], (string?)p["link"] ?? "delta://packages");
            }
        }
        if (t["trip"] is JsonObject trip)
        {
            yield return Section(context, "Next trip");
            yield return Item(context, Badge(context, Icons.Luggage, DeltaTheme.Teal), ((string?)trip["title"] ?? "").Replace("Trip to ", ""),
                (string?)trip["dates"], (string?)trip["when"], "delta://trips");
        }
        if (t["plans"] is JsonArray { Count: > 0 } plans)
        {
            yield return Section(context, "Coming up");
            foreach (var p in plans.OfType<JsonObject>())
            {
                yield return Item(context, Badge(context, TodayPage.KindIcon((string?)p["kind"]), DeltaTheme.Purple), (string?)p["title"] ?? "",
                    (string?)p["when"], null, (string?)p["link"] ?? "delta://trips");
            }
        }
        if (t["talkTo"] is JsonArray { Count: > 0 } talk)
        {
            yield return Section(context, "When you talk to");
            foreach (var r in talk.OfType<JsonObject>())
            {
                var person = (string?)r["person"] ?? "?";
                yield return Item(context, Avatar(context, person), person, (string?)r["what"], null, (string?)r["link"] ?? "delta://loops");
            }
        }
    }

    private static RemoteViews Section(Context context, string title)
    {
        var row = new RemoteViews(context.PackageName, Resource.Layout.delta_widget_section);
        row.SetTextViewText(Resource.Id.section_title, title.ToUpperInvariant());
        return row;
    }

    private static RemoteViews Event(Context context, JsonObject e, bool narrow)
    {
        var row = new RemoteViews(context.PackageName, Resource.Layout.delta_widget_event);
        row.SetTextViewText(Resource.Id.event_time, (string?)e["time"] ?? "");
        row.SetTextViewText(Resource.Id.event_day, (string?)e["day"] ?? "");
        row.SetTextViewText(Resource.Id.event_title, (string?)e["title"] ?? "");
        var detail = string.Join(" · ", new[] { (string?)e["end"] is { Length: > 0 } end ? $"until {end}" : "", (string?)e["location"] ?? "" }.Where(s => s.Length > 0));
        Optional(row, Resource.Id.event_detail, detail);
        Optional(row, Resource.Id.event_chip, narrow ? null : (string?)e["relative"]);
        row.SetOnClickFillInIntent(Resource.Id.event_row, LinkFillIn((string?)e["link"] ?? "delta://schedule"));
        return row;
    }

    private static RemoteViews Item(Context context, Bitmap lead, string title, string? detail, string? chip, string? link)
    {
        var row = new RemoteViews(context.PackageName, Resource.Layout.delta_widget_row);
        row.SetImageViewBitmap(Resource.Id.item_badge, lead);
        row.SetTextViewText(Resource.Id.item_title, title);
        Optional(row, Resource.Id.item_detail, detail);
        Optional(row, Resource.Id.item_chip, chip);
        row.SetOnClickFillInIntent(Resource.Id.item_row, LinkFillIn(link ?? "delta://today"));
        return row;
    }

    private static void Optional(RemoteViews row, int id, string? text)
    {
        var show = !string.IsNullOrWhiteSpace(text);
        row.SetViewVisibility(id, show ? Android.Views.ViewStates.Visible : Android.Views.ViewStates.Gone);
        row.SetTextViewText(id, show ? text : "");
    }

    private sealed record Pill(int Id, int IconId, int TextId, string Icon, string Color, string Text, string Description, string Link);

    /// <summary>The counts the Today screen shows as tiles (only the ones above zero), and packages that matter today.</summary>
    private static List<Pill> Pills(JsonObject t)
    {
        var list = new List<Pill>();
        int Count(string key) => t["counts"]?[key] is JsonValue value && value.TryGetValue<int>(out var n) ? n : 0;
        if (Count("owe") is > 0 and var owe)
        {
            list.Add(new(Resource.Id.pill_owe, Resource.Id.pill_owe_icon, Resource.Id.pill_owe_text, Icons.Done, "#FFD98A",
                $"{owe}", $"You owe {owe}", "delta://loops"));
        }
        if (Count("waiting") is > 0 and var waiting)
        {
            list.Add(new(Resource.Id.pill_waiting, Resource.Id.pill_waiting_icon, Resource.Id.pill_waiting_text, Icons.Hourglass, "#C9B6FF",
                $"{waiting}", $"Waiting on {waiting}", "delta://loops"));
        }
        if (Count("replies") is > 0 and var replies)
        {
            list.Add(new(Resource.Id.pill_replies, Resource.Id.pill_replies_icon, Resource.Id.pill_replies_text, Icons.Mail, "#8BE8D2",
                $"{replies}", $"{replies} to reply", "delta://loops"));
        }
        if (t["packages"] is JsonArray { Count: > 0 } packages)
        {
            var atPostOffice = packages.Count(p => (bool?)p?["waiting"] == true);
            list.Add(new(Resource.Id.pill_packages, Resource.Id.pill_packages_icon, Resource.Id.pill_packages_text,
                atPostOffice > 0 ? Icons.Mailbox : Icons.Shipping, "#8BE8D2",
                $"{packages.Count}",
                atPostOffice > 0 ? $"{atPostOffice} at the post office" : $"{packages.Count} packages today",
                "delta://packages"));
        }
        return list;
    }

    // ---- bitmaps (RemoteViews can't set a font, so icons and avatars are drawn) ---------------------------

    private static readonly Dictionary<string, Bitmap> s_bitmaps = [];

    private static int Rgb(string hex) => Android.Graphics.Color.ParseColor(hex).ToArgb();

    private static int Rgb(Microsoft.Maui.Graphics.Color c) =>
        Android.Graphics.Color.Argb((int)(c.Alpha * 255), (int)(c.Red * 255), (int)(c.Green * 255), (int)(c.Blue * 255)).ToArgb();

    private static int Px(Context context, int dp) => (int)Math.Ceiling(dp * (context.Resources?.DisplayMetrics?.Density ?? 3f));

    /// <summary>A Material Symbols glyph in this colour, at this size in dp.</summary>
    private static Bitmap Glyph(Context context, string glyph, int color, int dp) =>
        Cached($"g{glyph}{color}{dp}", () => Draw(context, dp, (canvas, px) => DrawText(canvas, IconFont(context), glyph, color, px, px)));

    /// <summary>An icon square like the Today screen's: the icon in the tone's ink on its pastel.</summary>
    private static Bitmap Badge(Context context, string glyph, DeltaTheme.Tone tone, int dp = 32) =>
        Cached($"b{glyph}{tone.GetHashCode()}{dp}", () => Draw(context, dp, (canvas, px) =>
        {
            using var fill = new Android.Graphics.Paint(PaintFlags.AntiAlias) { Color = new Android.Graphics.Color(Rgb(tone.Pastel.Dark)) };
            canvas.DrawRoundRect(new Android.Graphics.RectF(0, 0, px, px), px * 0.35f, px * 0.35f, fill);
            DrawText(canvas, IconFont(context), glyph, Rgb(tone.Ink.Dark), px * 0.55f, px);
        }));

    /// <summary>A person's initials in a round avatar, coloured as in the app.</summary>
    private static Bitmap Avatar(Context context, string name, int dp = 32) =>
        Cached($"a{name}{dp}", () => Draw(context, dp, (canvas, px) =>
        {
            var tone = DeltaTheme.AvatarTone(name);
            using var fill = new Android.Graphics.Paint(PaintFlags.AntiAlias) { Color = new Android.Graphics.Color(Rgb(tone.Pastel.Dark)) };
            canvas.DrawCircle(px / 2f, px / 2f, px / 2f, fill);
            DrawText(canvas, Typeface.Create(Typeface.Default, TypefaceStyle.Bold)!, DeltaTheme.Initials(name), Rgb(tone.Ink.Dark), px * 0.4f, px);
        }));

    private static Typeface IconFont(Context context) => s_icons ??= Typeface.CreateFromAsset(context.Assets, "MaterialSymbolsRounded.ttf")!;

    private static Bitmap Cached(string key, Func<Bitmap> make)
    {
        lock (s_bitmaps)
        {
            if (!s_bitmaps.TryGetValue(key, out var bitmap))
            {
                s_bitmaps[key] = bitmap = make();
            }
            return bitmap;
        }
    }

    private static Bitmap Draw(Context context, int dp, Action<Canvas, int> paint)
    {
        var px = Px(context, dp);
        var bitmap = Bitmap.CreateBitmap(px, px, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bitmap);
        paint(canvas, px);
        return bitmap;
    }

    /// <summary>Text centred in a square of side <paramref name="box"/>.</summary>
    private static void DrawText(Canvas canvas, Typeface typeface, string text, int color, float size, int box)
    {
        using var paint = new Android.Graphics.Paint(PaintFlags.AntiAlias)
        {
            Color = new Android.Graphics.Color(color),
            TextSize = size,
            TextAlign = Android.Graphics.Paint.Align.Center,
        };
        paint.SetTypeface(typeface);
        var bounds = new Android.Graphics.Rect();
        paint.GetTextBounds(text, 0, text.Length, bounds);
        canvas.DrawText(text, box / 2f, box / 2f - bounds.ExactCenterY(), paint);
    }

    // ---- taps ---------------------------------------------------------------------------------------------

    /// <summary>Opens a Delta link (the event in Calendar, a tab, the weather app) through <see cref="WidgetLinkActivity"/>.</summary>
    private static PendingIntent LinkIntent(Context context, string link)
    {
        var intent = new Intent(context, typeof(WidgetLinkActivity))
            .SetAction(WidgetLinkActivity.Action)
            .SetData(Android.Net.Uri.FromParts("delta-widget", link, null))  // distinct data: one PendingIntent per link
            .PutExtra(WidgetLinkActivity.ExtraLink, link)
            .AddFlags(ActivityFlags.NewTask | ActivityFlags.NoAnimation);
        return PendingIntent.GetActivity(context, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
    }

    /// <summary>
    /// The list's rows share one tap (a list can't hold a PendingIntent per row): this template, which each row fills in
    /// with its link (<see cref="LinkFillIn"/>). Mutable so the fill-in can add the link.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("android31.0")]
    private static PendingIntent ListTapTemplate(Context context)
    {
        var intent = new Intent(context, typeof(WidgetLinkActivity))
            .SetAction(WidgetLinkActivity.Action)
            .AddFlags(ActivityFlags.NewTask | ActivityFlags.NoAnimation);
        return PendingIntent.GetActivity(context, 3, intent, PendingIntentFlags.Mutable | PendingIntentFlags.UpdateCurrent)!;
    }

    private static Intent LinkFillIn(string link) =>
        new Intent().SetData(Android.Net.Uri.FromParts("delta-widget", link, null)).PutExtra(WidgetLinkActivity.ExtraLink, link);

    /// <summary>
    /// The orb: Delta's panel over whatever's on screen (as "hey Delta" opens it) when Delta is the phone's assistant;
    /// otherwise the chat, listening.
    /// </summary>
    private static PendingIntent TalkIntent(Context context)
    {
        if (WakeWordListener.IsAssistant(context))
        {
            var talk = new Intent(context, typeof(DeltaWidget)).SetAction(DeltaWidget.ActionTalk);
            return PendingIntent.GetBroadcast(context, 1, talk, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        }
        var assist = new Intent(context, typeof(MainActivity)).SetAction(Intent.ActionAssist).AddFlags(ActivityFlags.NewTask);
        return PendingIntent.GetActivity(context, 2, assist, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
    }

    /// <summary>The orb was tapped: open the panel.</summary>
    internal static void Talk(Context context)
    {
        if (DeltaVoiceService.Current is { } assistant)
        {
            MainThread.BeginInvokeOnMainThread(assistant.Reopen);
            return;
        }
        // Delta stopped being the assistant since the widget was drawn: the chat, listening (Android may hold back an
        // activity started from a broadcast), and redraw so the orb opens the chat directly from now on.
        Android.Util.Log.Info(Tag, "talk: the assistant service isn't running");
        try
        {
            context.StartActivity(new Intent(context, typeof(MainActivity)).SetAction(Intent.ActionAssist).AddFlags(ActivityFlags.NewTask));
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info(Tag, $"talk: couldn't open the chat: {ex.Message}");
        }
        Render(context);
    }
}
