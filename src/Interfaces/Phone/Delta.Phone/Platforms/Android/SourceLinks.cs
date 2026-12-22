using Android.Content;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Opens a link from Delta where the thing came from: Gmail for mail.google.com links, Messenger
/// for messenger.com, the conversation in the default texting app (Google Messages) for sms:, the
/// event (or the day) in Google Calendar for content://com.android.calendar, another app by package for app:&lt;package&gt;, the weather
/// app for weather:, and Delta's own screens for delta://trips, delta://loops, delta://notebook, delta://schedule, delta://shopping.
/// </summary>
public static class SourceLinks
{
    private const string Gmail = "com.google.android.gm";
    private const string Messenger = "com.facebook.orca";
    private const string Calendar = "com.google.android.calendar";

    /// <summary>What a tap on this link does, for menus ("Open in Gmail").</summary>
    public static string Label(string link) => link switch
    {
        _ when link.StartsWith("https://mail.google.com/", StringComparison.Ordinal) => "Open in Gmail",
        _ when link.StartsWith("https://www.messenger.com/", StringComparison.Ordinal) || link == $"app:{Messenger}" => "Open in Messenger",
        _ when link.StartsWith("sms:", StringComparison.Ordinal) || link == "app:com.google.android.apps.messaging" => "Open in Messages",
        _ when link.StartsWith("https://wa.me/", StringComparison.Ordinal) || link == "app:com.whatsapp" => "Open in WhatsApp",
        _ when link.StartsWith("content://com.android.calendar/", StringComparison.Ordinal) => "Open in Calendar",
        "app:com.google.android.dialer" => "Open in Phone",
        _ when link.StartsWith("app:", StringComparison.Ordinal) => "Open the app",
        _ when link.StartsWith("delta://", StringComparison.Ordinal) => "Open in Delta",
        _ => "Open",
    };

    public static async Task OpenAsync(string? link)
    {
        if (string.IsNullOrEmpty(link))
        {
            return;
        }
        try
        {
            if (link.StartsWith("delta://", StringComparison.Ordinal))
            {
                await OpenInDeltaAsync(link["delta://".Length..]);
            }
            else if (link == "weather:")
            {
                await WeatherApps.OpenAsync(IPlatformApplication.Current?.Services.GetService<AssistantSettings>()?.WeatherApp ?? "");
            }
            else if (link.StartsWith("app:", StringComparison.Ordinal))
            {
                LaunchApp(link[4..]);
            }
            else if (link.StartsWith("https://mail.google.com/", StringComparison.Ordinal))
            {
                OpenGmail(link);
            }
            else if (link.StartsWith("https://www.messenger.com/", StringComparison.Ordinal))
            {
                // The Messenger app takes messenger.com/t/<thread> links; if it won't, at least open it.
                if (!View(link, Messenger, fallbackToAnyApp: false))
                {
                    LaunchApp(Messenger);
                }
            }
            else if (link.StartsWith("content://com.android.calendar/", StringComparison.Ordinal))
            {
                await OpenCalendarAsync(link);
            }
            else if (link.StartsWith("sms:", StringComparison.Ordinal))
            {
                OpenTexts(link["sms:".Length..]);
            }
            else
            {
                View(link, null);  // tel:, wa.me...
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"Couldn't open {link}: {ex.Message}");
        }
    }

    /// <summary>
    /// The conversation with these numbers in the default texting app. "Compose to" (smsto:) in a fresh task: a plain
    /// view of sms: brings the app's open task forward, showing whatever conversation was open there instead.
    /// </summary>
    private static void OpenTexts(string numbers)
    {
        var app = Android.Provider.Telephony.Sms.GetDefaultSmsPackage(Platform.AppContext) ?? "com.google.android.apps.messaging";
        var intent = new Intent(Intent.ActionSendto, Android.Net.Uri.Parse($"smsto:{numbers}"))
            .AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTask);
        intent.SetPackage(app);
        try
        {
            Platform.AppContext.StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            intent.SetPackage(null);
            Platform.AppContext.StartActivity(intent);
        }
    }

    /// <summary>
    /// The event itself when the link names it (?title=): found in the phone's calendar by title near that time (all-day
    /// events start at midnight UTC there, so within 14 hours), opened by its id. Else the calendar at that time.
    /// </summary>
    private static async Task OpenCalendarAsync(string link)
    {
        var uri = Android.Net.Uri.Parse(link)!;
        var title = uri.GetQueryParameter("title");
        var plain = link.Split('?')[0];
        if (long.TryParse(uri.LastPathSegment, out var when) && title is { Length: > 0 }
            && await Permissions.RequestAsync<Permissions.CalendarRead>() == PermissionStatus.Granted
            && FindEvent(when, title) is { } found)
        {
            var open = new Intent(Intent.ActionView, ContentUris.WithAppendedId(Android.Provider.CalendarContract.Events.ContentUri!, found.Id))
                .PutExtra(Android.Provider.CalendarContract.ExtraEventBeginTime, found.Begin)
                .PutExtra(Android.Provider.CalendarContract.ExtraEventEndTime, found.End)
                .AddFlags(ActivityFlags.NewTask);
            open.SetPackage(Calendar);
            try
            {
                Platform.AppContext.StartActivity(open);
                return;
            }
            catch (ActivityNotFoundException)
            {
                open.SetPackage(null);
                Platform.AppContext.StartActivity(open);
                return;
            }
        }
        // The calendar's "show this time" intent needs its type; without it other apps claim the link.
        View(plain, Calendar, type: "time/epoch");
    }

    private static (long Id, long Begin, long End)? FindEvent(long when, string title)
    {
        var window = (long)TimeSpan.FromHours(14).TotalMilliseconds;
        var builder = Android.Provider.CalendarContract.Instances.ContentUri!.BuildUpon()!;
        ContentUris.AppendId(builder, when - window);
        ContentUris.AppendId(builder, when + window);
        using var cursor = Platform.AppContext.ContentResolver?.Query(builder.Build()!,
            [Android.Provider.CalendarContract.Instances.EventId, Android.Provider.CalendarContract.Instances.Begin,
             Android.Provider.CalendarContract.Instances.End, "title" /* EventsColumns.TITLE */], null, null, null);
        (long Id, long Begin, long End)? best = null;
        while (cursor?.MoveToNext() == true)
        {
            if (!string.Equals(cursor.GetString(3)?.Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var found = (cursor.GetLong(0), cursor.GetLong(1), cursor.GetLong(2));
            if (best is null || Math.Abs(found.Item2 - when) < Math.Abs(best.Value.Begin - when))
            {
                best = found;
            }
        }
        return best;
    }

    /// <summary>
    /// Directions to a place in Google Maps itself (its directions link, sent to the Maps app: no "open with" every time);
    /// any maps app if Maps isn't there. <paramref name="query"/>: the address or name, else the coordinates are used.
    /// </summary>
    public static void OpenDirections(double? lat, double? lon, string query)
    {
        var destination = query.Length > 0 ? query
            : lat is { } la && lon is { } lo ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{la},{lo}") : "";
        if (destination.Length == 0)
        {
            return;
        }
        if (View($"https://www.google.com/maps/dir/?api=1&destination={Uri.EscapeDataString(destination)}", "com.google.android.apps.maps",
                fallbackToAnyApp: false))
        {
            return;
        }
        View(lat is { } a && lon is { } b
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"geo:{a},{b}?q={Uri.EscapeDataString(destination)}")
            : $"geo:0,0?q={Uri.EscapeDataString(destination)}", null);
    }

    private static Task OpenInDeltaAsync(string target)
    {
        // An update from Delta, downloaded and checked: Android's installer (it asks you to confirm).
        if (target == "update" && IPlatformApplication.Current?.Services.GetService<PhoneUpdates>() is { } updates)
        {
            return updates.InstallAsync();
        }
        // The evening review: what's open, each with Done / Later / Not a thing.
        if (target == "review" && Shell.Current is { } reviewShell
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } reviewClient)
        {
            return reviewShell.Navigation.PushAsync(new ReviewPage(reviewClient));
        }
        // A notification's Later…: when to bring it back; once picked, the notification goes away.
        if (target.StartsWith("later?", StringComparison.Ordinal)
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } laterClient)
        {
            return PutOffAsync(laterClient, target["later?".Length..]);
        }
        // The next two weeks (the Today screen's "See all").
        if (target == "schedule" && Shell.Current is { } current
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } client)
        {
            return current.Navigation.PushAsync(new SchedulePage(client));
        }
        if (target == "notebook" && Shell.Current is { } shell
            && IPlatformApplication.Current?.Services.GetService<NotebookPage>() is { } notebook)
        {
            return shell.Navigation.PushAsync(notebook);
        }
        if (target == "shopping" && Shell.Current is { } shop
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } shopClient)
        {
            return shop.Navigation.PushAsync(new ShoppingPage(shopClient));
        }
        if (target is "goals" or "packages" or "wellness" or "actions" && Shell.Current is { } page
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } pageClient)
        {
            return page.Navigation.PushAsync(target switch { "goals" => new GoalsPage(pageClient), "wellness" => new WellnessPage(pageClient), "actions" => new ActionsPage(pageClient), _ => new PackagesPage(pageClient) });
        }
        // One goal ("goals/12"), from Today.
        if (target.StartsWith("goals/", StringComparison.Ordinal) && long.TryParse(target["goals/".Length..], out var goalId) && Shell.Current is { } g
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } goalClient)
        {
            return OpenGoalAsync(g, goalClient, goalId);
        }
        // Notes, or one note ("notes/12", or another workspace's: "notes/12/hgc").
        if ((target == "notes" || target.StartsWith("notes/", StringComparison.Ordinal)) && Shell.Current is { } n
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } notes)
        {
            return target == "notes" ? n.Navigation.PushAsync(new NotesPage(notes))
                : target["notes/".Length..].Split('/') is [var idText, .. var rest] && long.TryParse(idText, out var noteId)
                    ? n.Navigation.PushAsync(new NotePage(notes, noteId, rest is [var ws] ? Uri.UnescapeDataString(ws) : null))
                : Task.CompletedTask;
        }
        // Packages, or one package ("package/12", or another workspace's by global id: "package/hgc%3Apackage%3A3").
        if ((target == "packages" || target.StartsWith("package/", StringComparison.Ordinal)) && Shell.Current is { } s
            && IPlatformApplication.Current?.Services.GetService<DeltaClient>() is { } delta)
        {
            return target == "packages" ? s.Navigation.PushAsync(new PackagesPage(delta))
                : Uri.UnescapeDataString(target["package/".Length..]) is { Length: > 0 } key ? s.Navigation.PushAsync(new PackagePage(delta, key, "Package"))
                : Task.CompletedTask;
        }
        return AppShell.GoToTabAsync(target);
    }

    /// <summary>The goal's own page, or the list when it can't be had (done or deleted since, or Delta can't be reached).</summary>
    private static async Task OpenGoalAsync(Shell shell, DeltaClient delta, long id)
    {
        System.Text.Json.Nodes.JsonObject? goal = null;
        try
        {
            goal = GoalForm.Items((await delta.GetGoalsAsync("active"))["goals"]).FirstOrDefault(g => (long?)g["id"] == id);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"Goal {id}: {ex.Message}");
        }
        await shell.Navigation.PushAsync(goal is null ? new GoalsPage(delta) : new GoalPage(delta, goal));
    }

    private static async Task PutOffAsync(DeltaClient delta, string query)
    {
        var args = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "");
        if (!args.TryGetValue("subject", out var subject) || subject.Length == 0)
        {
            return;
        }
        var eventId = args.TryGetValue("event", out var e) && long.TryParse(e, out var id) ? id : 0;
        if (await LaterSheet.ChooseAsync(delta, subject, args.GetValueOrDefault("title", ""), eventId)
            && args.TryGetValue("tag", out var tag) && tag.Length > 0)
        {
            AndroidX.Core.App.NotificationManagerCompat.From(Platform.AppContext)!.Cancel(tag, EventPump.NotificationId);
        }
    }

    /// <summary>
    /// Opens the email's conversation in the Gmail app, in its account, through Gmail's own
    /// conversation deep link: https://gmail.app.goo.gl/?link=&lt;https://mail.google.com/mail/mu/mp/
    /// ?authuser=&lt;account&gt;#th=%23thread-f%3A&lt;thread id, decimal&gt;&gt;&amp;tf=cv&amp;account=&lt;account&gt;.
    /// Gmail's link handler (TrampolineActivity.handleTearOffDeepLink, the route of Gmail web's
    /// pop-out links) finds the account by name and opens conversation "#thread-f:&lt;X-GM-THRID&gt;".
    /// Found by reading the Gmail 2026.11 APK; the obvious routes don't work for other apps: its
    /// mail.google.com link catcher crashes, its main screen drops the thread, and its message
    /// deep link (VIEW_MESSAGE_DEEPLINK) only serves apps signed by Google.
    /// The inbox link (#inbox) just opens Gmail.
    /// </summary>
    private static void OpenGmail(string link)
    {
        var match = System.Text.RegularExpressions.Regex.Match(link, @"/mail/u/([^/]+)/#all/([0-9a-fA-F]+)$");
        if (match.Success && ulong.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out var thread))
        {
            var account = Uri.EscapeDataString(Uri.UnescapeDataString(match.Groups[1].Value));
            var conversation = Uri.EscapeDataString($"#thread-f:{thread}");
            var inner = $"https://mail.google.com/mail/mu/mp/?authuser={account}#th={conversation}";
            var open = $"https://gmail.app.goo.gl/?link={Uri.EscapeDataString(inner)}&tf=cv&account={account}";
            if (View(open, Gmail, fallbackToAnyApp: false))
            {
                return;
            }
        }
        LaunchApp(Gmail);
    }

    /// <summary>ACTION_VIEW, in that app when given (falls back to whatever handles the link).</summary>
    private static bool View(string link, string? package, bool fallbackToAnyApp = true, string? type = null)
    {
        var context = Platform.AppContext;
        Intent Make()
        {
            var i = new Intent(Intent.ActionView).AddFlags(ActivityFlags.NewTask);
            return type is null ? i.SetData(Android.Net.Uri.Parse(link)) : i.SetDataAndType(Android.Net.Uri.Parse(link), type);
        }
        var intent = Make();
        if (package is not null)
        {
            intent.SetPackage(package);
        }
        try
        {
            context.StartActivity(intent);
            return true;
        }
        catch (ActivityNotFoundException) when (package is not null && fallbackToAnyApp)
        {
            context.StartActivity(Make());
            return true;
        }
        catch (ActivityNotFoundException)
        {
            return false;
        }
    }

    private static void LaunchApp(string package)
    {
        var context = Platform.AppContext;
        if (context.PackageManager?.GetLaunchIntentForPackage(package) is { } launch)
        {
            launch.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(launch);
        }
        else
        {
            Android.Util.Log.Warn("Delta", $"{package} isn't installed.");
        }
    }
}
