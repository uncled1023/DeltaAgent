using System.Text.Json.Nodes;
using Delta.Host;
using Delta.Sealing;
using Delta.Workspaces;

namespace Delta.Agent;

/// <summary>
/// What in the settings needs fixing, or would work better another way (docs/orchestrator.md, "Settings, as pages"): read
/// from what's really there, so the settings pages can say whether everything is right and where to change what isn't.
/// </summary>
public static class SettingsCheck
{
    /// <summary>Something that isn't working until it's changed.</summary>
    public const string Fix = "fix";

    /// <summary>Works, but probably not as wanted.</summary>
    public const string Suggest = "suggest";

    /// <summary>Only so it's known (nothing to change).</summary>
    public const string Note = "note";

    /// <summary>
    /// One finding, and the page it's changed on: setup (the guide), devices, delta, workspaces (the overview), or a workspace's
    /// (<paramref name="Workspace"/>), on its tab <paramref name="Section"/> (connectors, privacy, model, advanced; none: its overview).
    /// </summary>
    public sealed record Finding(string Page, string? Workspace, string Severity, string Title, string? Detail, string? Section = null);

    /// <summary>A workspace, as the check sees it. <paramref name="Settling"/>: it has only just come online (WorkspaceHub.SettleWithin).</summary>
    public sealed record WorkspaceFacts(string Name, bool Approved, bool Online, bool Reading, string? HostState, WorkspaceSettings Settings,
        bool Settling = false);

    /// <summary>Everything the check reads.</summary>
    public sealed record Facts(bool Encryption, bool PhoneApproved, bool DeltaKey, bool DeltaOverBudget, string DefaultWorkspace,
        IReadOnlyList<WorkspaceFacts> Workspaces, IReadOnlyList<JsonObject> WorkspaceAlerts, IReadOnlyList<LocalModelDown>? DeltaModelsDown = null,
        TimeZoneInfo? Zone = null, bool NameKnown = true, bool RunsInstall = true, bool LimitReached = false,
        string? House = null, bool HasPhone = true);

    public static void MapSettingsCheck(this RouteGroupBuilder api)
    {
        api.MapGet("/settings/check", (DeltaOptions options, Devices devices, KeyDirectory keys, Secrets secrets, WorkspaceHub hub,
            SealedStore sealedStore, Delta.Agent.Picture.Others others, Quarantine quarantine, LocalModelWatch models,
            Delta.Agent.Picture.PictureStore picture, HttpContext http) =>
        {
            if (http.Items[DeviceAuth.CallerKey] is not Caller { Device: { } d } || d.Kind == Devices.WorkspaceKind)
            {
                return Results.Json(new { error = "Only your own devices and the website can do this." }, statusCode: 403);
            }
            var now = DateTimeOffset.UtcNow;
            var owner = keys.OwnerPub;
            var valid = keys.ValidKeys();
            var phones = devices.List().Where(x => x.Kind is not (Devices.SessionKind or Devices.WorkspaceKind)).ToList();
            var hosted = HostEndpoints.Queue(options).Status(now)?.Workspaces ?? [];
            var healths = others.Health();
            var facts = new Facts(
                Encryption: owner is not null,
                PhoneApproved: owner is not null && phones.Any(p => keys.KeyOf(p.Id) is { } k && valid.Any(v => v.KeyId == k.KeyId)),
                DeltaKey: secrets.HasAnthropicKey,
                DeltaOverBudget: options.BackgroundDailyTokenBudget > 0 && quarantine.OverBudget,
                DefaultWorkspace: options.DefaultWorkspace,
                Workspaces: [.. sealedStore.Workspaces().Select(w => new WorkspaceFacts(
                    w.Name,
                    owner is not null && SealFormat.WorkspaceApproved(w.Name, w.SignPub, w.Approval, valid, owner),
                    hub.Online(w.Name),
                    healths.Any(x => x.Workspace == w.Name),
                    hosted.FirstOrDefault(x => x.Name == w.Name)?.State,
                    hub.SettingsOf(w.Name),
                    hub.Settling(w.Name, now)))],
                // With what's wrong with the links themselves: another version of the protocol, records Delta couldn't take.
                WorkspaceAlerts: [.. TodaySummary.WorkspaceAlerts(hub.Links(), hub.Online, healths, TimeZoneInfo.Local, now, hub.Listening),
                    .. hub.LinkAlerts(), .. WorkspaceHub.SkippedAlerts(picture.Skipped())],
                DeltaModelsDown: models.Down(), Zone: TimeZoneInfo.Local, NameKnown: options.You.Name != You.Unnamed,
                RunsInstall: options.RunsInstall, LimitReached: DailyLimit.Reached(options),
                House: options.HasHouse ? options.House : null, HasPhone: phones.Count > 0);
            return Results.Ok(Find(facts));
        });
    }

    /// <summary>A workspace's name as the settings pages show it (ui.js, workspaceTitle): HGC, Personal.</summary>
    public static string Title(string name) => name.Length == 0 ? name : name.Length <= 4 ? name.ToUpperInvariant() : char.ToUpperInvariant(name[0]) + name[1..];

    /// <summary>What needs fixing first, then what's suggested, then what's only noted.</summary>
    public static List<Finding> Find(Facts f)
    {
        var found = new List<Finding>();
        void Add(string page, string? workspace, string severity, string title, string? detail = null, string? section = null) =>
            found.Add(new Finding(page, workspace, severity, title, detail, section));

        if (!f.NameKnown)
        {
            Add("you", null, Suggest, "Delta doesn't know your name",
                "Tell it in About you: your name, the others you go by, your time zone and addresses. Every workspace gets them.");
        }
        if (!f.Encryption)
        {
            Add("devices", null, Fix, "Encryption isn't set up",
                "The set up guide does it, and gives you a recovery key. Until then no workspace can send you anything Delta can't read.");
        }
        else if (!f.HasPhone)
        {
            // Never connected: nothing is broken, and not everyone wants one.
            Add("setup", null, Suggest, "Your phone isn't connected", "For reminders, and Delta when you're out. The set up guide connects it.");
        }
        else if (!f.PhoneApproved)
        {
            Add("devices", null, Fix, "No phone is approved for encryption",
                "Approve the phone from this browser, or set it up there with the recovery key.");
        }
        if (!f.DeltaKey)
        {
            Add("delta", null, Fix, "Delta has no model key",
                f.RunsInstall ? "It can't think without one." : "It can't think without one. Whoever runs this server adds it.");
        }
        if (f.LimitReached)
        {
            Add("delta", null, Note, "Delta is paused until midnight", "Your limit for today on this server is used up. Whoever runs the server sets it.");
        }
        else if (f.DeltaOverBudget)
        {
            Add("delta", null, Note, "Delta's background reading is paused until midnight", "Its background budget for today is used up.");
        }
        // Its own local model (embeddings) not answering: search goes by words until it's back (LocalModelWatch).
        foreach (var down in f.DeltaModelsDown ?? [])
        {
            var (title, note) = TodaySummary.LocalModelDown("Delta", down.Url, down.Since, f.Zone ?? TimeZoneInfo.Local);
            Add("delta", null, Fix, title, note);
        }
        // On somebody else's server a person needs no workspace of their own: it's for mail and calendars only they read.
        if (f.RunsInstall && f.Workspaces.Count == 0)
        {
            Add("workspaces", null, Fix, "There are no workspaces yet", "Your data lives in them: add Personal first.");
        }
        else if (f.RunsInstall && f.Workspaces.All(w => w.Name != f.DefaultWorkspace))
        {
            Add("workspaces", null, Fix, $"There's no {Title(f.DefaultWorkspace)} workspace",
                f.House is null ? "It's where Delta reads your own things (the house, your lists, reminders)."
                    : "It's where Delta keeps your own things (your lists, notes, reminders).");
        }
        // Shopping and home control go there and nowhere else, so without it they don't work.
        if (f.House is { } house && f.Workspaces.All(w => w.Name != house || !w.Settings.Open))
        {
            Add("delta", null, Fix, f.Workspaces.Any(w => w.Name == house) ? $"{Title(house)} isn't Open" : $"There's no {Title(house)} workspace",
                "It's set as where the house is, so shopping and home control have nowhere to go. Open it, or choose another in Where things go.");
        }
        var away = f.WorkspaceAlerts.Where(a => ((string?)a["title"] ?? "").Contains("out of touch", StringComparison.Ordinal))
            .Select(a => (string?)a["workspace"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var w in f.Workspaces)
        {
            var name = Title(w.Name);
            if (!w.Approved)
            {
                Add("workspace", w.Name, Fix, $"{name} isn't approved",
                    "Check that its fingerprint matches its machine's, then approve it on its page. Until then it can't send you anything.");
                continue;
            }
            if (w.HostState is { } state && state != "running")
            {
                Add("workspace", w.Name, Fix, $"{name} is {state}", "Start it on its page.");
            }
            // Only just connected, it hasn't said yet what it's reading: not a problem until it's had the time to.
            else if (w.Online && !w.Reading && !w.Settling && !away.Contains(w.Name))
            {
                Add("workspace", w.Name, Fix, $"{name} isn't reading anything",
                    "It needs its own Claude account (its Model and desks tab).", "model");
            }
            if (w.Name == f.DefaultWorkspace && w.Settings.Actions != "act")
            {
                Add("workspace", w.Name, Suggest, $"Delta may only {(w.Settings.Actions == "draft" ? "draft" : "read")} through {name}",
                    (f.House is null ? "So it can't run the house, change your lists or set reminders." : "So it can't change your lists or set reminders.")
                        + " Set What Delta may do to Act after asking you.", "privacy");
            }
            if (w.Name == f.House && w.Settings is { Open: true, Actions: not "act" })
            {
                Add("workspace", w.Name, Suggest, $"Delta may only {(w.Settings.Actions == "draft" ? "draft" : "read")} through {name}",
                    "So it can't run the house or change the shopping list. Set What Delta may do to Act after asking you.", "privacy");
            }
            if (w.Settings.KeepDays is { } days)
            {
                Add("workspace", w.Name, Suggest, $"{name}'s items on Delta are dropped after {days} day{(days == 1 ? "" : "s")}",
                    "Set Keep its items to No limit to keep them.", "privacy");
            }
        }
        foreach (var alert in f.WorkspaceAlerts)
        {
            var title = (string?)alert["title"] ?? "";
            Add("workspace", (string?)alert["workspace"], title.Contains("paused", StringComparison.Ordinal) ? Note : Fix, title, (string?)alert["note"]);
        }
        return [.. found.OrderBy(x => x.Severity switch { Fix => 0, Suggest => 1, _ => 2 })];
    }
}
