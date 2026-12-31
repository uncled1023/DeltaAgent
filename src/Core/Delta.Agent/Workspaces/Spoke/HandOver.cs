using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Delta.Agent;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>What a connector is that can be handed over: one with a sign-in of its own.</summary>
[JsonConverter(typeof(CamelCaseEnum<HandedKind>))]
public enum HandedKind
{
    Mail,
    Ical,
    GoogleCalendar,

    /// <summary>A Google account read through Google's own servers (<see cref="GoogleWork"/>).</summary>
    Google,
    Garmin,
    Monarch,
}

/// <summary>A connector that waits in the shared workspace for whoever it's for (what it signs in with is a secret).</summary>
/// <param name="Person">The member it's for.</param>
/// <param name="Title">What it's called on a page: an address, a name.</param>
public sealed record HandedOver([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("person")] string Person,
    [property: JsonPropertyName("kind")] HandedKind Kind, [property: JsonPropertyName("title")] string Title, [property: JsonPropertyName("at")] DateTimeOffset At)
{
    [JsonIgnore] public string Secret => $"handed-{Id}";
}

/// <summary>
/// Giving someone at home a mailbox or another connector that whoever runs the server connected (docs/architecture/household.md,
/// "Giving someone a connector"). It ends up in that person's own workspace, and nobody else's Delta reads it any more. The two
/// have no workspace in common but the shared one, so it waits there, unread, until they take it:
/// <list type="number">
/// <item><c>hand-pack</c>: the workspace that has it seals it for the shared one.</item>
/// <item><c>hand-keep</c>: the shared one keeps it, for that person.</item>
/// <item><c>hand-done</c>: the first lets go of it, without signing it out.</item>
/// <item><c>hand-out</c>: that person's device asks the shared one, which seals it for their own workspace.</item>
/// <item><c>hand-take</c>: their workspace tries it and connects it.</item>
/// <item><c>hand-taken</c>: the shared one forgets it.</item>
/// </list>
/// Whoever gave it takes it back in the same three last steps. Neither Delta nor a browser can open what passes.
/// Home Assistant isn't one: its token opens the whole house. A calendar there is given with <c>calendars-give</c>.
/// </summary>
/// <param name="asker">The member whose device asks; null: a device of whoever's workspace it is.</param>
public sealed class HandOver(WorkspaceInstance instance, WorkspaceSecrets secrets, WorkspaceIdentity identity, Func<DeltaOptions> engine, string? asker,
    Func<MailConnector, string, CancellationToken, Task> tryMail, Func<string, CancellationToken, Task> tryCalendar)
{
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    /// <summary>What a member may ask of the shared workspace: about what's for them.</summary>
    public static bool MembersMay(string? op) => op is "handed" or "hand-out" or "hand-taken";

    /// <param name="Name">Its short name, for a mailbox or an iCal calendar; else its account.</param>
    /// <param name="Secrets">By which secret of a workspace it is; a mailbox's and a calendar's is called <c>it</c>, as its name may change.</param>
    /// <param name="Files">What's kept in files, by their path in the workspace's folder.</param>
    private sealed record Package(HandedKind Kind, string Name, string Title, MailConnector? Mail, IcalConnector? Ical, List<string>? Accounts,
        Dictionary<string, string> Secrets, Dictionary<string, string> Files)
    {
        [JsonIgnore] public string Stamp => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, Json)));
    }

    private const string It = "it";

    // ---- from the workspace that has it ----------------------------------------------------------------------------------

    /// <param name="request"><c>kind</c>, <c>name</c>: which; <c>to</c>, <c>agree</c>: the shared workspace and its key, which the device checked.</param>
    public SetupResult Pack(JsonObject request)
    {
        if (Target(request) is not var (to, agree))
        {
            return SetupResult.Failed("Which workspace to hand it to.");
        }
        if (!instance.Settings.Open)
        {
            return SetupResult.Failed($"The {instance.Name} workspace isn't Open: what's in it stays in it.");
        }
        if (Read(request) is not { } p)
        {
            return SetupResult.Failed("It isn't connected here any more.");
        }
        return new SetupResult(new JsonObject { ["ok"] = true, ["box"] = Seal(p, to, agree), ["stamp"] = p.Stamp });
    }

    /// <summary>Lets go of it here, as it was packed: signed in still, as the sign-in goes on elsewhere.</summary>
    public SetupResult Done(JsonObject request)
    {
        if (Read(request) is not { } p)
        {
            return new SetupResult(new JsonObject { ["ok"] = true });  // told twice
        }
        if (p.Stamp != (string?)request["stamp"])
        {
            return SetupResult.Failed("Its sign-in was renewed meanwhile. Give it again.");
        }
        foreach (var secret in p.Mail is { } m ? [m.Secret] : p.Ical is { } i ? [i.Secret] : p.Secrets.Keys.ToList())
        {
            secrets.Delete(secret);
        }
        foreach (var file in p.Files.Keys)
        {
            File.Delete(PathOf(file));
        }
        instance.Update(c => c with
        {
            Connectors = p.Kind switch
            {
                HandedKind.Mail => c.Connectors with { Mail = [.. c.Connectors.Mail.Where(x => x.Name != p.Name)] },
                HandedKind.Ical => c.Connectors with { Ical = [.. c.Connectors.Ical.Where(x => x.Name != p.Name)] },
                HandedKind.GoogleCalendar => c.Connectors with { GoogleCalendarAccount = null },
                HandedKind.Google => c.Connectors with { GoogleAccount = null },
                HandedKind.Garmin => c.Connectors with { GarminAccount = null },
                _ => c.Connectors with { Monarch = false, MonarchAccounts = null },
            },
        });
        return new SetupResult(new JsonObject { ["ok"] = true }, Restart: true);
    }

    private Package? Read(JsonObject request)
    {
        var c = instance.Config.Connectors;
        var name = (string?)request["name"];
        var options = engine();
        Package? With(HandedKind kind, string? account, string[] kept, string[] files, List<string>? accounts = null)
        {
            var values = kept.Select(k => (k, Value: secrets.Get(k))).ToList();
            return account is null || values.Any(v => v.Value is null) || kept.Length == 0 && files.Length == 0 ? null
                : new Package(kind, account, account, null, null, accounts, values.ToDictionary(v => v.k, v => v.Value!),
                    files.ToDictionary(f => f, f => File.ReadAllText(PathOf(f))));
        }
        return Kind(request) switch
        {
            HandedKind.Mail when c.Mail.FirstOrDefault(m => m.Name == name) is { } mail && secrets.Get(mail.Secret) is { } password =>
                OfMail(mail, password),
            HandedKind.Ical when c.Ical.FirstOrDefault(i => i.Name == name) is { } ical && secrets.Get(ical.Secret) is { } address =>
                OfCalendar(ical, address),
            HandedKind.GoogleCalendar => With(HandedKind.GoogleCalendar, c.GoogleCalendarAccount, [GoogleCalendar.ClientSecret, GoogleCalendar.RefreshSecret], []),
            HandedKind.Google => With(HandedKind.Google, c.GoogleAccount, [GoogleWork.ClientSecret, GoogleWork.RefreshSecret], []),
            HandedKind.Garmin when GarminConnector.HasTokens(options) => With(HandedKind.Garmin, c.GarminAccount, [],
                [.. Directory.GetFiles(GarminConnector.TokenDirectory(options), "*.json").Select(f => $"garmin/{Path.GetFileName(f)}").Order()]),
            HandedKind.Monarch when c.Monarch && File.Exists(PathOf("monarch.json")) => With(HandedKind.Monarch, "Monarch", [], ["monarch.json"], c.MonarchAccounts),
            _ => null,
        };
    }

    private static Package OfMail(MailConnector mail, string password) =>
        new(HandedKind.Mail, mail.Name, mail.Address, mail, null, null, new() { [It] = password }, []);

    private static Package OfCalendar(IcalConnector ical, string address) =>
        new(HandedKind.Ical, ical.Name, ical.Name, null, ical, null, new() { [It] = address }, []);

    // ---- in the shared workspace -------------------------------------------------------------------------------------------

    /// <param name="request"><c>from</c>, <c>sign</c>, <c>box</c>: what was packed, and by which workspace; <c>person</c>: who it's for.</param>
    public SetupResult Keep(JsonObject request) =>
        Open(request, out var problem) is { } p ? Keep((string?)request["person"], p) : SetupResult.Failed(problem);

    /// <summary>A new mailbox that's someone's from the start: never read here.</summary>
    public SetupResult KeepMail(string person, MailConnector mail, string password) => Keep(person, OfMail(mail, password));

    /// <summary>A new calendar that's someone's from the start.</summary>
    public SetupResult KeepCalendar(string person, IcalConnector ical, string address) => Keep(person, OfCalendar(ical, address));

    private SetupResult Keep(string? person, Package p)
    {
        if (instance.Config.Members.FirstOrDefault(m => m.Id == person) is not { } member)
        {
            return SetupResult.Failed($"They aren't in {instance.Name}.");
        }
        // Their own calendar, whoever's it was called where it came from.
        if (p.Ical is { } ical && ical.Whose.Equals(member.Name, StringComparison.OrdinalIgnoreCase))
        {
            p = p with { Ical = ical with { Whose = IcalConnector.Mine } };
        }
        var kept = new HandedOver(Guid.NewGuid().ToString("N")[..12], member.Id, p.Kind, p.Title, DateTimeOffset.UtcNow);
        secrets.Set(kept.Secret, JsonSerializer.Serialize(p, Json));
        var before = instance.Config.Handed.Where(h => h.Person == kept.Person && h.Kind == kept.Kind && h.Title == kept.Title).ToList();
        instance.Update(c => c with { Handed = [.. c.Handed.Except(before), kept] });
        before.ForEach(b => secrets.Delete(b.Secret));
        return List();
    }

    /// <summary>What waits: for a member, theirs.</summary>
    public SetupResult List() => new(new JsonObject { ["ok"] = true, ["handed"] = Waiting() });

    public JsonArray Waiting() => new([.. Mine().Select(h => new JsonObject
    {
        ["id"] = h.Id, ["person"] = h.Person, ["name"] = instance.Config.Members.FirstOrDefault(m => m.Id == h.Person)?.Name,
        ["kind"] = JsonSerializer.SerializeToNode(h.Kind, Json), ["title"] = h.Title,
    })]);

    private IEnumerable<HandedOver> Mine() => instance.Config.Handed.Where(h => asker is null || h.Person == asker);

    /// <param name="request"><c>id</c>: which; <c>to</c>, <c>agree</c>: the workspace of whoever asks, and its key.</param>
    public SetupResult Out(JsonObject request)
    {
        if (Target(request) is not var (to, agree))
        {
            return SetupResult.Failed("Which workspace to put it in.");
        }
        return Mine().FirstOrDefault(h => h.Id == (string?)request["id"]) is { } kept && secrets.Get(kept.Secret) is { } text
            && JsonSerializer.Deserialize<Package>(text, Json) is { } p
            ? new SetupResult(new JsonObject { ["ok"] = true, ["box"] = Seal(p, to, agree) })
            : SetupResult.Failed("It isn't waiting any more.");
    }

    public SetupResult Taken(JsonObject request)
    {
        if (Mine().FirstOrDefault(h => h.Id == (string?)request["id"]) is { } kept)
        {
            instance.Update(c => c with { Handed = [.. c.Handed.Where(h => h.Id != kept.Id)] });
            secrets.Delete(kept.Secret);
        }
        return List();
    }

    // ---- in the workspace it's for -----------------------------------------------------------------------------------------

    public async Task<SetupResult> TakeAsync(JsonObject request, CancellationToken ct)
    {
        if (Open(request, out var problem) is not { } p)
        {
            return SetupResult.Failed(problem);
        }
        var c = instance.Config.Connectors;
        var has = p.Kind switch
        {
            HandedKind.GoogleCalendar => c.GoogleCalendarAccount,
            HandedKind.Google => c.GoogleAccount,
            HandedKind.Garmin => c.GarminAccount,
            HandedKind.Monarch when c.Monarch => "Monarch",
            _ => null,
        };
        // The same account is what an earlier try left, or its sign-in renewed.
        if (has is not null && has != p.Name)
        {
            return SetupResult.Failed($"{instance.Name} is connected to {has} already, and can have one of those. Remove that first.");
        }
        if (p.Mail is { } mail)
        {
            await tryMail(mail, p.Secrets[It], ct);
            var old = c.Mail.FirstOrDefault(m => m.Address.Equals(mail.Address, StringComparison.OrdinalIgnoreCase));
            mail = mail with { Name = old?.Name ?? Free(mail.Name, c.Mail.Select(m => m.Name)) };
            secrets.Set(mail.Secret, p.Secrets[It]);
            instance.Update(x => x with { Connectors = x.Connectors with { Mail = [.. x.Connectors.Mail.Where(m => m.Name != mail.Name), mail] } });
        }
        else if (p.Ical is { } ical)
        {
            await tryCalendar(p.Secrets[It], ct);
            var old = c.Ical.FirstOrDefault(i => secrets.Get(i.Secret) == p.Secrets[It]);
            ical = ical with { Name = old?.Name ?? Free(ical.Name, c.Ical.Select(i => i.Name)) };
            secrets.Set(ical.Secret, p.Secrets[It]);
            instance.Update(x => x with { Connectors = x.Connectors with { Ical = [.. x.Connectors.Ical.Where(i => i.Name != ical.Name), ical] } });
        }
        else
        {
            foreach (var (key, value) in p.Secrets)
            {
                secrets.Set(key, value);
            }
            foreach (var (file, text) in p.Files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PathOf(file))!);
                await File.WriteAllTextAsync(PathOf(file), text, ct);
            }
            instance.Update(x => x with
            {
                Connectors = p.Kind switch
                {
                    HandedKind.GoogleCalendar => x.Connectors with { GoogleCalendarAccount = p.Name },
                    HandedKind.Google => x.Connectors with { GoogleAccount = p.Name },
                    HandedKind.Garmin => x.Connectors with { GarminAccount = p.Name },
                    _ => x.Connectors with { Monarch = true, MonarchAccounts = p.Accounts },
                },
            });
        }
        return new SetupResult(new JsonObject { ["ok"] = true, ["title"] = p.Title }, Restart: true);
    }

    private static string Free(string name, IEnumerable<string> taken)
    {
        var names = taken.ToHashSet();
        return Enumerable.Range(1, int.MaxValue).Select(n => n == 1 ? name : $"{name[..Math.Min(name.Length, 28)]}-{n}").First(n => !names.Contains(n));
    }

    // ---- on the way ----------------------------------------------------------------------------------------------------------

    private static HandedKind? Kind(JsonObject request) =>
        Enum.TryParse<HandedKind>((string?)request["kind"], ignoreCase: true, out var kind) && Enum.IsDefined(kind) ? kind : null;

    private static (string To, string Agree)? Target(JsonObject request) =>
        (string?)request["to"] is { } to && WorkspaceHub.NamePattern().IsMatch(to) && (string?)request["agree"] is { } agree ? (to, agree) : null;

    private JsonNode? Seal(Package p, string to, string agree) => JsonSerializer.SerializeToNode(SealFormat.SealInbound(SealFormat.InboundRef(to), to, agree,
        SealFormat.WorkspaceKeyId(instance.Name), DateTimeOffset.UtcNow, JsonSerializer.SerializeToUtf8Bytes(p, Json), identity.SignBytes), Json);

    private Package? Open(JsonObject request, out string problem)
    {
        problem = "There's nothing to take.";
        if ((string?)request["from"] is not { } from || !WorkspaceHub.NamePattern().IsMatch(from) || (string?)request["sign"] is not { } sign
            || request["box"].Deserialize<InboundEnvelope>(Json) is not { } box)
        {
            return null;
        }
        if (box.By != SealFormat.WorkspaceKeyId(from) || SealFormat.OpenInbound(box, sign, identity.Receiving(instance.Name)) is not { } content
            || JsonSerializer.Deserialize<Package>(content, Json) is not { } p || p.Files.Keys.Any(f => !IsOne(p.Kind, f)) || p.Secrets.Keys.Any(s => !IsSecretOf(p.Kind, s)))
        {
            problem = $"What came doesn't check out: it isn't from {from}, or wasn't meant for {instance.Name}.";
            return null;
        }
        if (!DateTimeOffset.TryParse(box.Created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var made)
            || (DateTimeOffset.UtcNow - made).Duration() > FreshFor)
        {
            problem = "It took too long to arrive. Start again.";
            return null;
        }
        return p;
    }

    /// <summary>Only a connector's own files, whatever was sent.</summary>
    private static bool IsOne(HandedKind kind, string file) => kind switch
    {
        HandedKind.Monarch => file == "monarch.json",
        HandedKind.Garmin => file.StartsWith("garmin/", StringComparison.Ordinal) && file.EndsWith(".json", StringComparison.Ordinal)
            && file["garmin/".Length..] is var name && name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0,
        _ => false,
    };

    private static bool IsSecretOf(HandedKind kind, string secret) => kind switch
    {
        HandedKind.Mail or HandedKind.Ical => secret == It,
        HandedKind.GoogleCalendar => secret is GoogleCalendar.ClientSecret or GoogleCalendar.RefreshSecret,
        HandedKind.Google => secret is GoogleWork.ClientSecret or GoogleWork.RefreshSecret,
        _ => false,
    };

    private string PathOf(string file) => engine().DataPath(file);
}
