using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>A post office: where a PO box is, for directions and packages waiting to be picked up.</summary>
public sealed record PostOffice
{
    /// <summary>Its name ("Ridgeview Post Office").</summary>
    public string Name { get; init; } = "";

    public PostalAddress? Address { get; init; }
}

/// <summary>
/// Who the user is (docs/data.md, "Facts: typed models"): what Delta knows, kept in its database (<see cref="YouStore"/>) and
/// sent to every workspace, whose engine works with it. Immutable: a change is a new one.
/// </summary>
public sealed record You
{
    /// <summary>The name used before one is known.</summary>
    public const string Unnamed = "the user";

    /// <summary>How Delta addresses the user ("Jordan").</summary>
    public string Name { get; init; } = Unnamed;

    /// <summary>Their full name, so mail addressed to them is told from mail about them ("Jordan Ellis").</summary>
    public string FullName { get; init; } = "";

    /// <summary>Other names they go by ("Jay"): so "I still owe you that, Jay" in a meeting is read as talking to them.</summary>
    public List<string> Nicknames { get; init; } = [];

    /// <summary>Their time zone (IANA, "America/Denver").</summary>
    public string TimeZone { get; init; } = DeltaOptions.MachineTimeZone();

    /// <summary>Their other email addresses, besides the mailboxes read: mail from them is theirs.</summary>
    public List<string> Emails { get; init; } = [];

    /// <summary>Where they live.</summary>
    public PostalAddress? Home { get; init; }

    /// <summary>Where their mail goes (a PO box, often).</summary>
    public PostalAddress? Mailing { get; init; }

    /// <summary>Where packages should be sent.</summary>
    public PostalAddress? Shipping { get; init; }

    /// <summary>The post office their box is at.</summary>
    public PostOffice? PostOffice { get; init; }

    /// <summary>Whether UPS and FedEx deliver to the box (street addressing): if not, one shipped there is flagged.</summary>
    public bool CarriersDeliverToBox { get; init; }

    /// <summary>Their PO box, whichever role it is.</summary>
    [JsonIgnore]
    public PostalAddress? Box => new[] { Mailing, Shipping, Home }.FirstOrDefault(a => a?.Kind is AddressKind.PoBox or AddressKind.StreetAddressedBox);

    /// <summary>The post office's name, or nothing.</summary>
    [JsonIgnore]
    public string PostOfficeName => PostOffice?.Name ?? "";

    /// <summary>Every name that means them: the name, the full name and the nicknames.</summary>
    [JsonIgnore]
    public IEnumerable<string> Names => new[] { Name, FullName }.Concat(Nicknames).Where(n => n.Length > 0 && n != Unnamed);

    /// <summary>As it's sent: JSON.</summary>
    public JsonObject ToJson() => JsonSerializer.SerializeToNode(this, JsonSerializerOptions.Web)!.AsObject();

    public bool Same(You? other) => other is not null && ToJson().ToJsonString() == other.ToJson().ToJsonString();

    /// <summary>What Delta sent as "you", or null when it isn't one: each part kept within bounds.</summary>
    public static You? From(JsonObject? json)
    {
        You? you;
        try
        {
            you = json?.Deserialize<You>(JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
        if (you is null)
        {
            return null;
        }
        static string Clip(string? s, int max) => (s ?? "").Trim() is var t && t.Length <= max ? t : "";
        static List<string> Clips(List<string>? list, int max) =>
            [.. (list ?? []).Select(s => Clip(s, max)).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(50)];
        static PostalAddress? Bound(PostalAddress? a) => a is null ? null : a with
        {
            Street = Clip(a.Street, 200), Unit = Clip(a.Unit, 50), Box = Clip(a.Box, 50), City = Clip(a.City, 100), State = Clip(a.State, 50),
            Zip = Clip(a.Zip, 20), Country = Clip(a.Country, 50),
        };
        var name = Clip(you.Name, 100);
        return you with
        {
            Name = name.Length > 0 ? name : Unnamed, FullName = Clip(you.FullName, 200), Nicknames = Clips(you.Nicknames, 100),
            TimeZone = TimeZoneInfo.TryFindSystemTimeZoneById(Clip(you.TimeZone, 100), out _) ? you.TimeZone.Trim() : DeltaOptions.MachineTimeZone(),
            Emails = Clips(you.Emails, 320), Home = Bound(you.Home), Mailing = Bound(you.Mailing), Shipping = Bound(you.Shipping),
            PostOffice = you.PostOffice is { } po ? new PostOffice { Name = Clip(po.Name, 200), Address = Bound(po.Address) } : null,
        };
    }
}
