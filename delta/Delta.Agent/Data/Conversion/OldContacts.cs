using System.Text.Json;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The contacts (every process's): the phone's (<c>people</c>) and the directory Delta sent (<c>directory</c>), each card
/// JSON in one column, now a row with its own columns.
/// </summary>
internal static class OldContacts
{
    public static StoredContact Phone(OldRow r) => Contact(r, "people", ContactSource.Phone);

    public static StoredContact Directory(OldRow r) => Contact(r, "directory", ContactSource.Directory);

    private static StoredContact Contact(OldRow r, string table, ContactSource source)
    {
        var card = JsonSerializer.Deserialize<Card>(r.Text("card")) ?? throw new ConversionException(table, "card", "not a card");
        if (card.Name is not { Length: > 0 } name)
        {
            throw new ConversionException(table, "card", "a card without a name");
        }
        return new StoredContact
        {
            Source = source, ResourceName = r.Text("resource_name"), Name = name, Nicknames = card.Nicknames ?? [],
            BirthMonth = card.BirthMonth, BirthDay = card.BirthDay, BirthYear = card.BirthYear,
            Relations = [.. (card.Relations ?? []).Select(x => x is [var person, var type] ? new ContactRelation(person, type)
                : throw new ConversionException(table, "card", "a relation that isn't a person and what they are"))],
            Emails = card.Emails ?? [], Phones = card.Phones ?? [], City = card.City, Organization = card.Organization, Notes = card.Notes,
            IsMe = card.IsMe, Synced = r.Instant("synced"),
        };
    }

    /// <summary>The card as Contacts wrote it (its own record, serialized with the defaults).</summary>
    private sealed record Card(string? ResourceName, string? Name, List<string>? Nicknames, int? BirthMonth, int? BirthDay, int? BirthYear,
        List<string[]>? Relations, List<string>? Emails, List<string>? Phones, string? City, string? Organization, string? Notes, bool IsMe);
}
