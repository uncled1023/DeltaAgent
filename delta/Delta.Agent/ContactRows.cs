using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Where a contact came from: the user's phone, or the directory Delta sent (who's who in the other workspaces).</summary>
[JsonConverter(typeof(CamelCaseEnum<ContactSource>))]
public enum ContactSource
{
    Phone,
    Directory,
}

/// <summary>Someone a contact's card names, and what they are to them ("Robin Ellis", "spouse").</summary>
public sealed record ContactRelation(string Person, string Type);

/// <summary>A contact as kept: the phone's or the directory's (<see cref="Contacts"/>).</summary>
[PrimaryKey(nameof(Source), nameof(ResourceName))]
public sealed class StoredContact
{
    public ContactSource Source { get; set; }

    /// <summary>Its id where it came from (the phone's contact id, the directory's person).</summary>
    public required string ResourceName { get; set; }

    public required string Name { get; set; }

    public List<string> Nicknames { get; set; } = [];

    public int? BirthMonth { get; set; }

    public int? BirthDay { get; set; }

    public int? BirthYear { get; set; }

    public List<ContactRelation> Relations { get; set; } = [];

    public List<string> Emails { get; set; } = [];

    public List<string> Phones { get; set; } = [];

    public string? City { get; set; }

    public string? Organization { get; set; }

    public string? Notes { get; set; }

    /// <summary>The user's own card.</summary>
    public bool IsMe { get; set; }

    /// <summary>When it was last sent.</summary>
    public DateTimeOffset Synced { get; set; }

    public PersonCard ToCard() => new(ResourceName, Name, Nicknames, BirthMonth, BirthDay, BirthYear,
        [.. Relations.Select(r => (r.Person, r.Type))], Emails, Phones, City, Organization, Notes, IsMe);

    public static StoredContact From(PersonCard p, ContactSource source, DateTimeOffset synced) => new()
    {
        Source = source, ResourceName = p.ResourceName, Name = p.Name, Nicknames = [.. p.Nicknames], BirthMonth = p.BirthMonth,
        BirthDay = p.BirthDay, BirthYear = p.BirthYear, Relations = [.. p.Relations.Select(r => new ContactRelation(r.Person, r.Type))],
        Emails = [.. p.Emails], Phones = [.. p.Phones], City = p.City, Organization = p.Organization, Notes = p.Notes, IsMe = p.IsMe,
        Synced = synced,
    };
}
