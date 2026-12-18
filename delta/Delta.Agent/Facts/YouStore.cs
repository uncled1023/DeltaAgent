using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Who the user is, in Delta's database (docs/data.md, "Facts: typed models"): kept as rows (<see cref="StoredYou"/>, its
/// addresses, the post office, the user's other email addresses) and read as one <see cref="You"/>, which is what
/// <see cref="DeltaOptions.You"/> holds and what every workspace is sent.
/// </summary>
public sealed class YouStore(DeltaOptions options)
{
    /// <summary>Who the user is, as the database has it.</summary>
    public You Load() => Load(options);

    public static You Load(DeltaOptions options)
    {
        using var db = DeltaDb.Open(options);
        if (db.You.AsNoTracking().FirstOrDefault() is not { } you)
        {
            return new You();
        }
        var addresses = db.Addresses.AsNoTracking().ToDictionary(a => a.Id);
        var offices = db.PostOffices.AsNoTracking().ToDictionary(p => p.Id);
        PostalAddress? At(long? id) => id is { } i && addresses.TryGetValue(i, out var a) ? a.Address : null;
        var box = new[] { you.MailingId, you.ShippingId, you.HomeId }.Select(id => id is { } i ? addresses.GetValueOrDefault(i) : null)
            .FirstOrDefault(a => a?.Address.Kind is AddressKind.PoBox or AddressKind.StreetAddressedBox);
        var office = box?.PostOfficeId is { } o ? offices.GetValueOrDefault(o) : offices.Values.OrderBy(p => p.Id).FirstOrDefault();
        return new You
        {
            Name = you.Name.Length > 0 ? you.Name : You.Unnamed,
            FullName = you.FullName,
            Nicknames = [.. you.Nicknames],
            TimeZone = you.TimeZone.Length > 0 ? you.TimeZone : DeltaOptions.MachineTimeZone(),
            Emails = [.. db.Emails.AsNoTracking().OrderBy(e => e.Address).Select(e => e.Address)],
            Home = At(you.HomeId),
            Mailing = At(you.MailingId),
            Shipping = At(you.ShippingId),
            PostOffice = office is null ? null : new PostOffice { Name = office.Name, Address = At(office.AddressId) },
            CarriersDeliverToBox = box?.CarriersDeliver == true,
        };
    }

    /// <summary>
    /// Who the user is, made ready at start: the first time, what <c>setup.json</c> still says about them (from before it was
    /// kept here) is copied in once, marked as from setup, and those keys are ignored from then on.
    /// </summary>
    public static You Ready(DeltaOptions options, IConfiguration setup)
    {
        using (var db = DeltaDb.Open(options))
        {
            if (!db.You.Any())
            {
                FromSetup(db, setup, DateTimeOffset.UtcNow);
            }
        }
        return Load(options);
    }

    /// <summary>The setup keys that said who the user is, before: read once, by <see cref="Ready"/>.</summary>
    internal static void FromSetup(DeltaDb db, IConfiguration setup, DateTimeOffset now)
    {
        const string Source = "setup";
        string Text(string key) => (setup[key] ?? "").Trim();
        List<string> Texts(string key) => [.. setup.GetSection(key).GetChildren().Select(c => (c.Value ?? "").Trim()).Where(v => v.Length > 0)];
        T Stamp<T>(T fact, params string[] fields) where T : Fact
        {
            fact.Source = Source;
            fact.Learned = now;
            fact.Confirmed = true;
            fact.YourFields = [.. fields];
            return fact;
        }
        using var transaction = db.Database.BeginTransaction();
        var you = new StoredYou { Name = Text("UserName"), FullName = Text("UserFullName"), Nicknames = Texts("UserAliases") };
        var zone = Text("TimeZone");
        you.TimeZone = zone.Length > 0 && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _) ? zone : "";
        var fields = new List<string>();
        foreach (var (field, set) in new[] { ("Name", you.Name.Length > 0), ("FullName", you.FullName.Length > 0), ("Nicknames", you.Nicknames.Count > 0),
                     ("TimeZone", you.TimeZone.Length > 0) })
        {
            if (set)
            {
                fields.Add(field);
            }
        }

        // The post office, then the box at it (its city and ZIP the post office's when the box says none), then where packages go.
        var officeAddress = PostalAddress.Parse(Text("PostOfficeAddress"));
        StoredPostOffice? office = null;
        if (Text("PostOffice") is { Length: > 0 } officeName || officeAddress is not null)
        {
            StoredAddress? at = officeAddress is null ? null : Stamp(new StoredAddress { Address = officeAddress }, "Address");
            if (at is not null)
            {
                db.Addresses.Add(at);
                db.SaveChanges();
            }
            office = Stamp(new StoredPostOffice { Name = Text("PostOffice"), AddressId = at?.Id }, "Name", "Address");
            db.PostOffices.Add(office);
            db.SaveChanges();
        }
        StoredAddress? boxRow = null;
        if (PostalAddress.Parse(Text("PoBox")) is { } box)
        {
            box = box.Kind == AddressKind.Street && box.Street.Length > 0 && box.Street.All(char.IsAsciiDigit) ? box with { Kind = AddressKind.PoBox, Box = box.Street, Street = "" } : box;
            if (box.Kind == AddressKind.PoBox && box.City.Length == 0 && officeAddress is not null)
            {
                box = box with { City = officeAddress.City, State = officeAddress.State, Zip = officeAddress.Zip };
            }
            var row = Stamp(new StoredAddress
            {
                Address = box.AsBox(null, officeAddress), PostOfficeId = office?.Id, CarriersDeliver = setup.GetValue<bool?>("PoBoxAcceptsCarriers"),
            }, "Address", "CarriersDeliver");
            boxRow = row;
            db.Addresses.Add(row);
            db.SaveChanges();
            you.MailingId = row.Id;
            fields.Add("Mailing");
        }
        if (PostalAddress.Parse(Text("ShippingAddress")) is { } shipping)
        {
            shipping = shipping.AsBox(boxRow?.Address, officeAddress);
            var row = Stamp(new StoredAddress
            {
                Address = shipping,
                PostOfficeId = shipping.Kind == AddressKind.StreetAddressedBox ? office?.Id : null,
                CarriersDeliver = shipping.Kind == AddressKind.StreetAddressedBox ? setup.GetValue<bool?>("PoBoxAcceptsCarriers") : null,
            }, "Address");
            db.Addresses.Add(row);
            db.SaveChanges();
            you.ShippingId = row.Id;
            fields.Add("Shipping");
        }

        // Their addresses: the mailboxes Delta read, and the others.
        var mailboxes = setup.GetSection("MailAccounts").GetChildren().Select(m => (m["Address"] ?? "").Trim());
        foreach (var address in mailboxes.Concat(Texts("OwnAddresses")).Where(a => a.Contains('@')).Select(a => a.ToLowerInvariant()).Distinct())
        {
            db.Emails.Add(Stamp(new YourEmail { Address = address }, "Address"));
        }
        db.You.Add(Stamp(you, [.. fields]));
        db.SaveChanges();
        transaction.Commit();
    }

    // ---- what the user sets (the website's and the apps' cards): each change is theirs, confirmed, and learning leaves it alone ----

    /// <summary>The roles an address can have.</summary>
    public static readonly string[] Roles = ["home", "mailing", "shipping"];

    /// <summary>Where each part of what Delta knows came from, for the cards: by part ("you", "home", "postOffice", an email).</summary>
    public Dictionary<string, FactSource> Sources()
    {
        using var db = DeltaDb.Open(options);
        var sources = new Dictionary<string, FactSource>();
        if (db.You.AsNoTracking().FirstOrDefault() is not { } you)
        {
            return sources;
        }
        sources["you"] = FactSource.Of(you);
        var addresses = db.Addresses.AsNoTracking().ToDictionary(a => a.Id);
        foreach (var (role, id) in new[] { ("home", you.HomeId), ("mailing", you.MailingId), ("shipping", you.ShippingId) })
        {
            if (id is { } i && addresses.TryGetValue(i, out var a))
            {
                sources[role] = FactSource.Of(a);
            }
        }
        if (db.PostOffices.AsNoTracking().OrderBy(p => p.Id).FirstOrDefault() is { } office)
        {
            sources["postOffice"] = FactSource.Of(office);
        }
        foreach (var e in db.Emails.AsNoTracking())
        {
            sources[e.Address] = FactSource.Of(e);
        }
        return sources;
    }

    /// <summary>The user's names and time zone, as they set them. Null when it's done, else what's wrong.</summary>
    public string? SetNames(string name, string fullName, IEnumerable<string> nicknames, string timeZone, DateTimeOffset now)
    {
        name = name.Trim();
        fullName = fullName.Trim();
        var nicks = nicknames.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        timeZone = timeZone.Trim();
        if (name.Length is 0 or > 100 || fullName.Length > 200 || nicks.Count > 50 || nicks.Any(n => n.Length > 100))
        {
            return "A name (up to 100 characters), and a full name and nicknames that aren't too long.";
        }
        if (timeZone.Length > 0 && !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
        {
            return $"{timeZone} isn't a time zone (like America/Denver).";
        }
        Change(db =>
        {
            var you = Row(db);
            var changed = new List<string>();
            void Set<T>(string field, T before, T after, Action<T> set)
            {
                if (!EqualityComparer<T>.Default.Equals(before, after) || !you.YourFields.Contains(field))
                {
                    set(after);
                    changed.Add(field);
                }
            }
            Set("Name", you.Name, name, v => you.Name = v);
            Set("FullName", you.FullName, fullName, v => you.FullName = v);
            Set("Nicknames", string.Join("\n", you.Nicknames), string.Join("\n", nicks), _ => you.Nicknames = nicks);
            Set("TimeZone", you.TimeZone, timeZone, v => you.TimeZone = v);
            if (changed.Count > 0)
            {
                Stamp(you, By.You(now), changed);
            }
        });
        return null;
    }

    /// <summary>
    /// One of the user's addresses (<see cref="Roles"/>), as they set it; null clears it. An address the same as one already
    /// kept is that one (one row, both roles); a row another role also uses is left to it, and this role gets its own.
    /// </summary>
    public string? SetAddress(string role, PostalAddress? address, DateTimeOffset now) => SetAddress(role, address, By.You(now));

    private string? SetAddress(string role, PostalAddress? address, By by)
    {
        if (!Roles.Contains(role))
        {
            return $"No such address: {role}.";
        }
        if (address is not null && Problem(address) is { } problem)
        {
            return problem;
        }
        Change(db =>
        {
            var you = Row(db);
            long? Get() => role switch { "home" => you.HomeId, "mailing" => you.MailingId, _ => you.ShippingId };
            void Point(long? id)
            {
                _ = role switch { "home" => you.HomeId = id, "mailing" => you.MailingId = id, _ => you.ShippingId = id };
            }
            var was = Get();
            if (address is null)
            {
                Point(null);
            }
            else if (db.Addresses.AsEnumerable().FirstOrDefault(a => a.Address == address) is { } same)
            {
                Stamp(same, by, ["Address"]);
                Point(same.Id);
            }
            else if (was is { } id && db.Addresses.Find(id) is { } row && new[] { you.HomeId, you.MailingId, you.ShippingId }.Count(x => x == id) == 1)
            {
                row.Address = address;
                Stamp(row, by, ["Address"]);
            }
            else
            {
                var added = new StoredAddress { Address = address };
                Stamp(added, by, ["Address"]);
                db.Addresses.Add(added);
                db.SaveChanges();
                Point(added.Id);
            }
            // Which address is which is the user's now (when they set it); where their names came from stays as it was.
            if (by.Yours)
            {
                you.YourFields = [.. you.YourFields.Union([char.ToUpperInvariant(role[0]) + role[1..]])];
            }
            db.SaveChanges();
            Forget(db, you);
        });
        return null;
    }

    /// <summary>The post office (its name and address), and whether UPS and FedEx deliver to the box, as the user set them.</summary>
    public string? SetPostOffice(string name, PostalAddress? address, bool carriersDeliver, DateTimeOffset now) =>
        SetPostOffice(name, address, carriersDeliver, By.You(now));

    /// <summary>The post office; whether carriers deliver to the box when it's said (null leaves it).</summary>
    private string? SetPostOffice(string name, PostalAddress? address, bool? carriersDeliver, By by)
    {
        name = name.Trim();
        if (name.Length > 200)
        {
            return "That name is too long.";
        }
        if (address is not null && Problem(address) is { } problem)
        {
            return problem;
        }
        Change(db =>
        {
            var you = Row(db);
            var office = db.PostOffices.OrderBy(p => p.Id).FirstOrDefault();
            if (office is null)
            {
                office = new StoredPostOffice();
                db.PostOffices.Add(office);
            }
            office.Name = name;
            var at = office.AddressId is { } id ? db.Addresses.Find(id) : null;
            if (address is null)
            {
                office.AddressId = null;
            }
            else if (at is not null)
            {
                at.Address = address;
                Stamp(at, by, ["Address"]);
            }
            else
            {
                at = new StoredAddress { Address = address };
                Stamp(at, by, ["Address"]);
                db.Addresses.Add(at);
                db.SaveChanges();
                office.AddressId = at.Id;
            }
            Stamp(office, by, ["Name", "Address"]);
            db.SaveChanges();
            // The box is at it, and the carriers deliver to the box or don't.
            foreach (var box in db.Addresses.Where(a => a.Id == you.MailingId || a.Id == you.ShippingId || a.Id == you.HomeId).AsEnumerable()
                         .Where(a => a.Address.Kind is AddressKind.PoBox or AddressKind.StreetAddressedBox))
            {
                box.PostOfficeId = office.Id;
                if (carriersDeliver is { } deliver)
                {
                    box.CarriersDeliver = deliver;
                    Stamp(box, by, ["CarriersDeliver"]);
                }
            }
            db.SaveChanges();
            Forget(db, you);
        });
        return null;
    }

    /// <summary>One of the user's email addresses, added (or confirmed) by them.</summary>
    public string? AddEmail(string address, DateTimeOffset now) => AddEmail(address, By.You(now));

    private string? AddEmail(string address, By by)
    {
        address = address.Trim().ToLowerInvariant();
        if (address.Length is 0 or > 320 || !System.Net.Mail.MailAddress.TryCreate(address, out var parsed) || parsed.Address != address)
        {
            return "That isn't an email address.";
        }
        Change(db =>
        {
            Row(db);
            if (db.Emails.Find(address) is not { } email)
            {
                email = new YourEmail { Address = address };
                db.Emails.Add(email);
            }
            Stamp(email, by, ["Address"]);
        });
        return null;
    }

    /// <summary>One of the user's email addresses, no longer theirs. False: it wasn't one.</summary>
    public bool RemoveEmail(string address)
    {
        address = address.Trim().ToLowerInvariant();
        var removed = false;
        Change(db => removed = db.Emails.Where(e => e.Address == address).ExecuteDelete() > 0);
        return removed;
    }

    /// <summary>What's wrong with an address for keeping; null when it can be kept.</summary>
    public static string? Problem(PostalAddress a)
    {
        var parts = new[] { a.Street, a.Unit, a.Box, a.City, a.State, a.Zip, a.Country };
        if (parts.Any(p => p.Length > 200))
        {
            return "Part of that address is too long.";
        }
        return a.Kind switch
        {
            AddressKind.PoBox when a.Box.Length == 0 => "A PO box needs its number.",
            AddressKind.StreetAddressedBox when a.Box.Length == 0 || a.Street.Length == 0 => "A box at the post office's street needs the street and the box's number.",
            AddressKind.Street when a.Street.Length == 0 => "A street address needs its street.",
            _ => a.City.Length == 0 && a.Zip.Length == 0 ? "Its town or ZIP code, too." : null,
        };
    }

    /// <summary>The row of who the user is, made when there's none yet.</summary>
    private static StoredYou Row(DeltaDb db)
    {
        if (db.You.FirstOrDefault() is { } you)
        {
            return you;
        }
        you = new StoredYou();
        db.You.Add(you);
        return you;
    }

    /// <summary>Who changed a fact, when, and whether the fields are the user's own (set by hand) from now on.</summary>
    private sealed record By(string Source, DateTimeOffset At, bool Yours)
    {
        /// <summary>The user, by hand: theirs.</summary>
        public static By You(DateTimeOffset at) => new("you", at, true);
    }

    /// <summary>
    /// Fields just changed: confirmed (the user set them, or said yes to them), where they came from, and the user's own when
    /// they set them by hand.
    /// </summary>
    private static void Stamp(Fact fact, By by, IEnumerable<string> fields)
    {
        fact.Source = by.Source;
        fact.Learned = by.At;
        fact.Confirmed = true;
        if (by.Yours)
        {
            fact.YourFields = [.. fact.YourFields.Union(fields)];
        }
    }

    // ---- asking: a detail Delta isn't sure of, kept when the user says yes (Suggestions, DetailProposal) ----------------

    /// <summary>
    /// Whether to ask: not when it's known already, when the part it would change is one the user set by hand (learning leaves
    /// those alone), or when there's nothing it could apply to (carriers, and no PO box).
    /// </summary>
    public DetailScreen Screen(DetailProposal d)
    {
        var you = Load();
        if (Screen(you, options.MyAddresses(), d) is not DetailScreen.Ask and var known)
        {
            return known;
        }
        using var db = DeltaDb.Open(options);
        var row = db.You.AsNoTracking().FirstOrDefault();
        var office = db.PostOffices.AsNoTracking().OrderBy(p => p.Id).FirstOrDefault();
        var yours = d.Kind switch
        {
            DetailKind.Home or DetailKind.Mailing or DetailKind.Shipping => row?.YourFields.Contains(d.Kind.ToString()) == true,
            DetailKind.PostOffice => office?.YourFields.Contains("Name") == true,
            DetailKind.CarriersDeliver => db.Addresses.AsNoTracking().AsEnumerable().Any(a => a.Address == you.Box && a.YourFields.Contains("CarriersDeliver")),
            _ => false,
        };
        return yours ? DetailScreen.Yours : DetailScreen.Ask;
    }

    /// <summary>
    /// What can be told from who the user is alone (all an engine has: <see cref="DeltaOptions.You"/> and its mailboxes): known
    /// already, nothing it could apply to, or worth asking as far as it can tell (Delta decides the rest).
    /// </summary>
    public static DetailScreen Screen(You you, IEnumerable<string> addresses, DetailProposal d) => d.Kind switch
    {
        DetailKind.Nickname => you.Names.Any(n => n.Equals(d.Text, StringComparison.OrdinalIgnoreCase)) ? DetailScreen.Known : DetailScreen.Ask,
        DetailKind.Email => addresses.Contains(d.Text, StringComparer.OrdinalIgnoreCase) ? DetailScreen.Known : DetailScreen.Ask,
        DetailKind.Home or DetailKind.Mailing or DetailKind.Shipping =>
            d.Address?.SamePlace(d.Kind switch { DetailKind.Home => you.Home, DetailKind.Mailing => you.Mailing, _ => you.Shipping }) == true
                ? DetailScreen.Known : DetailScreen.Ask,
        DetailKind.PostOffice => string.Equals(you.PostOfficeName, d.Text, StringComparison.OrdinalIgnoreCase)
            && (d.Address is null || d.Address.SamePlace(you.PostOffice?.Address)) ? DetailScreen.Known : DetailScreen.Ask,
        DetailKind.CarriersDeliver => you.Box is null ? DetailScreen.NothingToApply
            : you.CarriersDeliverToBox == d.Flag ? DetailScreen.Known : DetailScreen.Ask,
        _ => DetailScreen.NothingToApply,
    };

    /// <summary>
    /// A detail the user said yes to (<paramref name="source"/>: "suggested:12"): kept and confirmed, and theirs by hand only
    /// when they changed it before keeping it (<paramref name="edited"/>). Null when it's kept, else what's wrong.
    /// </summary>
    public string? Apply(DetailProposal d, string source, bool edited, DateTimeOffset now)
    {
        if (d.Problem() is { } problem)
        {
            return problem;
        }
        var by = new By(edited ? "you" : source, now, edited);
        switch (d.Kind)
        {
            case DetailKind.Nickname:
                Change(db =>
                {
                    var you = Row(db);
                    if (!you.Nicknames.Contains(d.Text, StringComparer.OrdinalIgnoreCase))
                    {
                        you.Nicknames = [.. you.Nicknames, d.Text];
                        Stamp(you, by, ["Nicknames"]);
                    }
                });
                return null;
            case DetailKind.Email:
                return AddEmail(d.Text, by);
            case DetailKind.PostOffice:
                return SetPostOffice(d.Text, d.Address, null, by);
            case DetailKind.CarriersDeliver:
                if (Load().Box is not { } box)
                {
                    return "There's no PO box to say it of.";
                }
                Change(db =>
                {
                    foreach (var row in db.Addresses.AsEnumerable().Where(a => a.Address == box))
                    {
                        row.CarriersDeliver = d.Flag;
                        Stamp(row, by, ["CarriersDeliver"]);
                    }
                });
                return null;
            default:
                return SetAddress(DetailProposal.Roles[d.Kind], d.Normalized(Load()).Address, by);
        }
    }

    /// <summary>Addresses nothing points to any more: gone (an address is only kept for a role or a post office).</summary>
    private static void Forget(DeltaDb db, StoredYou you)
    {
        var used = new[] { you.HomeId, you.MailingId, you.ShippingId }.Concat(db.PostOffices.Select(p => p.AddressId).AsEnumerable())
            .OfType<long>().ToHashSet();
        db.Addresses.Where(a => !used.Contains(a.Id)).ExecuteDelete();
    }

    /// <summary>A change, saved in one transaction; then who the user is is read again, for this process and every workspace.</summary>
    private void Change(Action<DeltaDb> change)
    {
        using (var db = DeltaDb.Open(options))
        {
            using var transaction = db.Database.BeginTransaction();
            change(db);
            db.SaveChanges();
            transaction.Commit();
        }
        options.You = Load();
    }
}

/// <summary>Where a fact came from, for its card: "setup", "you", or what it was learned from; whether it's confirmed.</summary>
public sealed record FactSource(string Source, DateTimeOffset Learned, bool Confirmed, IReadOnlyList<string> YourFields)
{
    public static FactSource Of(Fact fact) => new(fact.Source, fact.Learned, fact.Confirmed, fact.YourFields);
}
