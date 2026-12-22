using System.Text.Json.Nodes;

namespace Delta.Agent.Picture;

/// <summary>
/// Delta's own contact cards, made from the people the Open workspaces know (their person records in the picture, joined by
/// the people index). Unlike the directory a workspace receives (who's who: names, addresses, numbers, birthdays), Delta's
/// model may see these workspaces' content in full, so its cards carry what the contacts did before the move: what each
/// person is to the user ("my wife", "Mom" resolve through the user's own card), where they work, the city, and the card's
/// notes. A Sealed workspace's people carry no names here, so they're never in it.
/// </summary>
public static class PeopleCards
{
    /// <param name="everyone">The people index's people.</param>
    /// <param name="self">This process's own compartment: its own contacts are its own, not taken again.</param>
    /// <param name="userName">The user's name, for their own card when no workspace sent one.</param>
    public static List<PersonCard> For(IEnumerable<IndexedPerson> everyone, string self, string userName)
    {
        var cards = new List<PersonCard>();
        var relations = new List<(string Person, string Type)>();
        PersonCard? me = null;
        foreach (var person in everyone)
        {
            var theirs = person.Named.Where(r => r.Owner != self).ToList();
            if (theirs.Count == 0)
            {
                continue;
            }
            string? First(string field) => theirs.Select(r => (string?)r.Content![field]).FirstOrDefault(v => v is { Length: > 0 });
            List<string> Merged(string field) => [.. theirs.SelectMany(r => (r.Content![field] as JsonArray ?? []).Select(n => (string?)n))
                .OfType<string>().Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
            int? month = null, day = null;
            if (First("birthday") is { Length: 5 } b && int.TryParse(b[..2], out var m) && int.TryParse(b[3..], out var d))
            {
                (month, day) = (m, d);
            }
            var notes = string.Join("\n", theirs.Select(r => (string?)r.Content!["notes"]).OfType<string>().Where(n => n.Length > 0).Distinct());
            var name = First("name")!;
            // Only a first name read somewhere ("sibling of Robin"), nobody's card: as someone's whole name it would stand in
            // front of the one Robin there is, or hide that there are two.
            if (!name.Trim().Contains(' ') && theirs.All(r => (string?)r.Structure["source"] == "notes"))
            {
                continue;
            }
            var card = new PersonCard($"directory:{person.Id}", name, Merged("nicknames"), month, day, null, [], Merged("emails"), Merged("phones"),
                First("city"), First("organization"), notes.Length > 0 ? notes : null, person.Me);
            if (person.Me)
            {
                me = card;
                continue;
            }
            cards.Add(card);
            // What they are to the user, as the workspace that has their card worked it out: on the user's own card, as the
            // phone's contacts have it.
            if (First("relation") is { } relation)
            {
                relations.Add((name, relation));
            }
        }
        if (me is not null || relations.Count > 0)
        {
            me = me is null
                ? new PersonCard("directory:me", userName, [], null, null, null, relations, [], [], null, null, null, true)
                : me with { Relations = [.. me.Relations, .. relations] };
            cards.Insert(0, me);
        }
        return cards;
    }
}
