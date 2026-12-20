using System.Text.Json.Nodes;
using Delta.Sealing;

namespace Delta.Phone.Sealing;

/// <summary>
/// Settings → Devices and encryption (docs/sealing.md): every device and website sign-in, each with its encryption key beside
/// it (approve it after comparing fingerprints, revoke it, rename or remove the device); setting end-to-end encryption up
/// (this phone becomes the first device and shows the recovery key), or approving this phone with the recovery key; and the
/// workspaces to approve. Workspaces send their content encrypted for the approved devices; Delta can't read it.
/// </summary>
public sealed class EncryptionPage : ContentPage
{
    private readonly VerticalStackLayout _layout = new() { Padding = new Thickness(16, 12, 16, 24), Spacing = 12 };

    public EncryptionPage()
    {
        Title = "Devices and encryption";
        this.Styled();
        Content = new ScrollView { Content = _layout };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _layout.Children.Clear();
        _layout.Children.Add(DeltaTheme.Card(new VerticalStackLayout
        {
            Spacing = 8,
            Children =
            {
                DeltaTheme.Eyebrow(Icons.Lock, "Workspace content"),
                DeltaTheme.Secondary("Workspaces (work, for one) send what they find encrypted for your devices only. Delta passes it on without being able to read it, so Delta's model never sees it. It shows here and on the website, and isn't spoken or sent to the watch.", 13),
            },
        }));
        if (!PhoneDeviceKey.Supported)
        {
            _layout.Children.Add(DeltaTheme.Card(DeltaTheme.Secondary("This needs Android 12 or later.", 14)));
            return;
        }
        SealStatus status;
        try
        {
            status = await Sealed.StatusAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Encryption: {ex}");  // the whole trace, in logcat
            _layout.Children.Add(DeltaTheme.Card(DeltaTheme.Secondary($"Couldn't load: {ex.Message}", 14)));
            return;
        }

        var main = new VerticalStackLayout { Spacing = 12 };
        _layout.Children.Add(DeltaTheme.Card(main));
        if (!status.SetUp)
        {
            main.Children.Add(DeltaTheme.Body("Not set up yet. Setting it up here makes this phone the first approved device and gives you a recovery key to write down."));
            main.Children.Add(Button("Set up encryption", true, SetUpAsync));
            return;
        }
        main.Children.Add(DeltaTheme.Secondary($"Your encryption ID: {status.OwnerFingerprint}. It's the same on every device; if one ever shows another, don't approve anything there.", 13));
        if (status.OwnerChanged)
        {
            main.Children.Add(new Label { Text = "Delta now shows a different encryption ID than this phone trusted before. Nothing is opened until that's sorted out.", FontSize = 14 }
                .Themed(Label.TextColorProperty, DeltaTheme.Danger));
        }
        main.Children.Add(DeltaTheme.Row(Icons.Lock, "This phone", status.Me?.Fingerprint,
            status.Approved ? DeltaTheme.Chip("Approved", DeltaTheme.SuccessSoft, DeltaTheme.Success) : DeltaTheme.Chip("Not approved", DeltaTheme.WarningSoft, DeltaTheme.Warning)));
        if (!status.Approved)
        {
            main.Children.Add(DeltaTheme.Secondary($"Approve it from an approved browser (Settings → Devices and encryption on Delta's website) and check it shows {status.Me?.Fingerprint}. Or use your recovery key.", 13));
            main.Children.Add(Button("Use recovery key", false, RecoverAsync));
        }

        if (status.Workspaces.Count > 0)
        {
            _layout.Children.Add(DeltaTheme.SectionLabel("Workspaces"));
            var spaces = new VerticalStackLayout { Spacing = 10 };
            _layout.Children.Add(DeltaTheme.Card(spaces));
            foreach (var w in status.Workspaces)
            {
                // Worked out here, not taken from Delta: compared with what the workspace's own machine shows.
                var fingerprint = SealFormat.WorkspaceFingerprint(w.Name, w.SignPub);
                var approved = status.OwnerPub is { } owner && SealFormat.WorkspaceApproved(w.Name, w.SignPub, w.Approval, status.Valid, owner);
                spaces.Children.Add(DeltaTheme.Row(Icons.Lock, w.Name, fingerprint,
                    approved ? DeltaTheme.Chip("Approved", DeltaTheme.SuccessSoft, DeltaTheme.Success) : DeltaTheme.Chip("Waiting", DeltaTheme.WarningSoft, DeltaTheme.Warning)));
                if (status.Approved && !approved)
                {
                    spaces.Children.Add(Button("Approve", true, () => ApproveWorkspaceAsync(w.Name, w.SignPub, fingerprint)));
                }
                if (status.Approved && approved)
                {
                    var name = w.Name;
                    spaces.Children.Add(Button("Open", true, () => Navigation.PushAsync(new WorkspacePage(name))));
                }
            }
        }

        await DrawDevicesAsync(status);
    }

    /// <summary>Each device with its key: when it was paired and last used, whether it opens workspace content, and what to do.</summary>
    private async Task DrawDevicesAsync(SealStatus status)
    {
        JsonArray devices;
        try
        {
            devices = await Sealed.DevicesAsync();
        }
        catch (Exception ex)
        {
            _layout.Children.Add(DeltaTheme.Card(DeltaTheme.Secondary($"Couldn't load your devices: {ex.Message}", 14)));
            return;
        }
        _layout.Children.Add(DeltaTheme.SectionLabel("Your devices"));
        var list = new VerticalStackLayout { Spacing = 10 };
        _layout.Children.Add(DeltaTheme.Card(list));
        list.Children.Add(DeltaTheme.Secondary("Each pairs with Delta, and each website sign-in is one too. To open what your workspaces send, a device also needs approving once, by one already approved: Delta can't approve anything.", 13));
        SealKey? KeyOf(long id) => status.Keys.LastOrDefault(k => k.DeviceId == id);
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in devices.OfType<JsonObject>())
        {
            var id = (long)d["id"]!;
            var name = (string?)d["name"] ?? "Device";
            var kind = (string?)d["kind"] ?? "";
            var shared = (bool?)d["shared"] == true;
            var current = (bool?)d["current"] == true;
            var k = KeyOf(id);
            if (k is not null)
            {
                shown.Add(k.Key.KeyId);
            }
            var paired = DateTimeOffset.TryParse((string?)d["paired"], out var p) ? p.ToLocalTime().ToString("MMM d, yyyy") : "";
            var seen = current ? "this phone" : DateTimeOffset.TryParse((string?)d["lastSeen"], out var l) ? $"last used {l.ToLocalTime():MMM d, h:mm tt}" : "not used yet";
            var sub = $"{(kind == "session" ? "browser" : kind == "pc" ? "computer" : kind)}{(shared ? " · shared" : "")} · {(kind == "session" ? "signed in" : "paired")} {paired} · {seen}";
            View? chip = !status.SetUp || shared ? null
                : k?.Valid == true ? DeltaTheme.Chip("Opens workspace content", DeltaTheme.SuccessSoft, DeltaTheme.Success)
                : k?.Key.Revocation is not null ? DeltaTheme.Chip("Revoked", DeltaTheme.CardAlt, DeltaTheme.TextSecondary)
                : k?.Key.Approval is not null ? DeltaTheme.Chip("Not valid", DeltaTheme.DangerSoft, DeltaTheme.Danger)
                : k is not null ? DeltaTheme.Chip("Waiting", DeltaTheme.WarningSoft, DeltaTheme.Warning) : null;
            list.Children.Add(DeltaTheme.Row(kind is "session" or "pc" ? Icons.Today : Icons.Bolt, name, sub, chip));
            if (status.SetUp && !shared && k is not null)
            {
                list.Children.Add(DeltaTheme.Secondary(k.Valid ? $"Fingerprint {k.Fingerprint}" : $"Approve it if it shows {k.Fingerprint}", 12));
            }
            else if (status.SetUp && !shared && !current)
            {
                list.Children.Add(DeltaTheme.Secondary(kind == "pc" ? "No key from it yet, so there's nothing to approve: open Delta on that computer once and it shows up here to approve."
                    : kind == "session" ? "No key from it yet, so there's nothing to approve: open Delta's website in that browser once."
                    : "No key from it yet, so there's nothing to approve: open Delta → Settings → Devices and encryption on it once.", 12));
            }
            var actions = new HorizontalStackLayout { Spacing = 8 };
            if (status.Approved && k is { Valid: false } && k.Key.Revocation is null)
            {
                actions.Children.Add(Button("Approve", true, () => ApproveAsync(k)));
            }
            else if (status.Approved && k is { Valid: true } && !k.Mine)
            {
                actions.Children.Add(Button("Revoke", false, () => RevokeAsync(k, status.Keys)));
            }
            actions.Children.Add(Button("Rename", false, () => RenameAsync(id, name)));
            if (!current)
            {
                actions.Children.Add(Button(kind == "session" ? "Sign out" : "Remove", false, () => RemoveAsync(id, name, kind == "session")));
            }
            list.Children.Add(actions);
            list.Children.Add(DeltaTheme.Divider());
        }
        // Keys that can still open workspace content but aren't a device's own now (removed, or an older key of one).
        var loose = status.Keys.Where(k => k.Valid && !k.Mine && !shown.Contains(k.Key.KeyId)).ToList();
        if (loose.Count > 0)
        {
            list.Children.Add(DeltaTheme.Eyebrow(Icons.Lock, "Other keys that can still open workspace content"));
            foreach (var k in loose)
            {
                list.Children.Add(DeltaTheme.Row(Icons.Lock, k.DeviceName ?? k.Key.Name, $"{(k.DeviceId is null ? "its device was removed" : "an older key of this device")} · {k.Fingerprint}"));
                if (status.Approved)
                {
                    list.Children.Add(Button("Revoke", false, () => RevokeAsync(k, status.Keys)));
                }
            }
        }
    }

    private async Task RenameAsync(long id, string name)
    {
        var named = await DisplayPromptAsync("Rename", "How it shows here, on the website and in Delta's messages about it.", "Rename", "Cancel",
            maxLength: 60, initialValue: name);
        if (!string.IsNullOrWhiteSpace(named) && named.Trim() != name)
        {
            await RunAsync("Couldn't rename it", () => Sealed.RenameDeviceAsync(id, named.Trim()));
        }
    }

    private async Task RemoveAsync(long id, string name, bool session)
    {
        if (await DisplayAlertAsync(session ? $"Sign out {name}?" : $"Remove {name}?",
                session ? "It has to sign in again to use Delta." : "It stops working with Delta at once. It can be paired again with a new code.",
                session ? "Sign out" : "Remove", "Cancel"))
        {
            await RunAsync("Couldn't remove it", () => Sealed.RemoveDeviceAsync(id));
        }
    }

    private static DeltaButton Button(string text, bool primary, Func<Task> onTap)
    {
        var button = new DeltaButton(text, primary, compact: true);
        button.Clicked += async (_, _) => await onTap();
        return button;
    }

    private async Task SetUpAsync()
    {
        if (!await DisplayAlertAsync("Set up encryption?", "This phone becomes the first approved device, and you get a recovery key to write down. You'll need it if every approved device is lost.", "Set up", "Cancel"))
        {
            return;
        }
        string recovery;
        try
        {
            recovery = await Sealed.SetUpAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Encryption: {ex}");  // the whole trace, in logcat
            await DisplayAlertAsync("Couldn't set it up", ex.Message, "OK");
            return;
        }
        await Navigation.PushModalAsync(new RecoveryKeyPage(recovery));
    }

    private async Task ApproveAsync(SealKey k)
    {
        if (!await DisplayAlertAsync($"Approve {k.DeviceName ?? k.Key.Name}?",
                $"Only if that device shows exactly:\n\n{k.Fingerprint}\n\nApproved, it can see everything your workspaces send.", "It matches: approve", "Cancel"))
        {
            return;
        }
        await RunAsync("Couldn't approve it", () => Sealed.ApproveAsync(k.Key));
    }

    private async Task ApproveWorkspaceAsync(string name, string signPub, string fingerprint)
    {
        if (await DisplayAlertAsync($"Approve the {name} workspace?",
                $"Only if, on its machine, its window (DeltaWorkspace.exe) or `workspace --name {name} status` shows exactly:\n\n{fingerprint}\n\nApproved, it can send content to your devices.",
                "It matches: approve", "Cancel"))
        {
            await RunAsync("Couldn't approve it", () => Sealed.ApproveWorkspaceAsync(name, signPub));
        }
    }

    private async Task RevokeAsync(SealKey k, IReadOnlyList<SealKey> all)
    {
        var approvedByIt = all.Where(o => o.Valid && o.Key.Approval?.By == k.Key.KeyId).Select(o => o.DeviceName ?? o.Key.Name).ToList();
        var extra = approvedByIt.Count > 0 ? $" It approved {string.Join(", ", approvedByIt)}: revoke those too if it was lost or stolen." : "";
        if (await DisplayAlertAsync($"Revoke {k.DeviceName ?? k.Key.Name}?", $"It gets no more workspace content.{extra}", "Revoke", "Cancel"))
        {
            await RunAsync("Couldn't revoke it", () => Sealed.RevokeAsync(k.Key));
        }
    }

    private async Task RecoverAsync()
    {
        var text = await DisplayPromptAsync("Use your recovery key", "Type the recovery key you wrote down when encryption was set up. It approves this phone and is forgotten again.",
            "Approve this phone", "Cancel", keyboard: Keyboard.Plain);
        if (!string.IsNullOrWhiteSpace(text))
        {
            await RunAsync("Couldn't approve this phone", () => Sealed.UseRecoveryAsync(text));
        }
    }

    private async Task RunAsync(string failed, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Encryption: {ex}");  // the whole trace, in logcat
            await DisplayAlertAsync(failed, ex.Message, "OK");
        }
        await LoadAsync();
    }
}

/// <summary>The recovery key, shown once, with a switch to say it's written down before leaving.</summary>
public sealed class RecoveryKeyPage : ContentPage
{
    public RecoveryKeyPage(string recovery)
    {
        Title = "Your recovery key";
        this.Styled();
        var written = new Switch();
        var done = new DeltaButton("Done", primary: true) { IsEnabled = false, Opacity = 0.5 };
        written.Toggled += (_, e) =>
        {
            done.IsEnabled = e.Value;
            done.Opacity = e.Value ? 1 : 0.5;
        };
        done.Clicked += async (_, _) => await Navigation.PopModalAsync();
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(20, 40, 20, 24),
                Spacing = 16,
                Children =
                {
                    DeltaTheme.Heading("Your recovery key"),
                    DeltaTheme.Secondary("Write this down and keep it somewhere safe, away from your devices. It's shown only now. With it you can approve a device when every other one is lost; without it, you would start over and lose what was sealed.", 14),
                    DeltaTheme.Card(new Label { Text = recovery, FontSize = 20, FontFamily = "monospace", LineBreakMode = LineBreakMode.WordWrap }
                        .Themed(Label.TextColorProperty, DeltaTheme.Text)),
                    DeltaTheme.SwitchRow(written, "I've written it down"),
                    done,
                },
            },
        };
    }

    // The back button doesn't skip writing it down.
    protected override bool OnBackButtonPressed() => true;
}
