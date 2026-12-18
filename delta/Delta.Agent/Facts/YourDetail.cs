using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>Which of the user's details a proposal is about (<see cref="DetailProposal"/>).</summary>
[JsonConverter(typeof(CamelCaseEnum<DetailKind>))]
public enum DetailKind
{
    /// <summary>Another name they go by.</summary>
    Nickname,

    /// <summary>An email address of theirs.</summary>
    Email,

    Home,
    Mailing,
    Shipping,

    /// <summary>Their post office: its name and address.</summary>
    PostOffice,

    /// <summary>Whether UPS and FedEx deliver to their box.</summary>
    CarriersDeliver,
}

/// <summary>Whether a detail is worth asking about (<see cref="YouStore.Screen(DetailProposal)"/>).</summary>
[JsonConverter(typeof(CamelCaseEnum<DetailScreen>))]
public enum DetailScreen
{
    Ask,

    /// <summary>Delta has it already.</summary>
    Known,

    /// <summary>The user set that part by hand: learning leaves it alone.</summary>
    Yours,

    /// <summary>There's nothing it could be said of (whether carriers deliver to a box, and no box).</summary>
    NothingToApply,
}

/// <summary>
/// One of the user's details that Delta isn't sure of (docs/data.md, "Asking"): proposed by learning or by the model, asked as a
/// question card, and kept only when the user says yes. Typed by its kind: a name or an email address (<see cref="Text"/>), an
/// address (<see cref="Address"/>), a post office (both), or whether carriers deliver to the box (<see cref="Flag"/>).
/// </summary>
public sealed record DetailProposal(DetailKind Kind, string Text = "", PostalAddress? Address = null, bool? Flag = null)
{
    /// <summary>The address roles, by kind.</summary>
    public static readonly IReadOnlyDictionary<DetailKind, string> Roles =
        new Dictionary<DetailKind, string> { [DetailKind.Home] = "home", [DetailKind.Mailing] = "mailing", [DetailKind.Shipping] = "shipping" };

    /// <summary>A proposal of this kind from one line ("PO Box 118, Ridgeview, CO 80000", "Jay", "yes"); null when it can't be.</summary>
    public static DetailProposal? FromLine(DetailKind kind, string? line)
    {
        line = line?.Trim() ?? "";
        var proposal = kind switch
        {
            DetailKind.Nickname or DetailKind.Email => new DetailProposal(kind, kind == DetailKind.Email ? line.ToLowerInvariant() : line),
            DetailKind.Home or DetailKind.Mailing or DetailKind.Shipping => PostalAddress.Parse(line) is { } a ? new DetailProposal(kind, Address: a) : null,
            // "Ridgeview Post Office, 410 Maple Dr, Ridgeview, CO 80000": the name, then its address.
            DetailKind.PostOffice => line.Split(',', 2, StringSplitOptions.TrimEntries) is [var name, var rest]
                ? new DetailProposal(kind, name, PostalAddress.Parse(rest))
                : new DetailProposal(kind, line),
            DetailKind.CarriersDeliver => line.ToLowerInvariant() switch
            {
                "yes" or "true" or "they do" => new DetailProposal(kind, Flag: true),
                "no" or "false" or "they don't" => new DetailProposal(kind, Flag: false),
                _ => null,
            },
            _ => null,
        };
        return proposal?.Problem() is null ? proposal : null;
    }

    /// <summary>
    /// As the user's other details read it: an address with the PO box's number in its town, or at the post office's street,
    /// is the box street-addressed ("410 Maple Dr #118").
    /// </summary>
    public DetailProposal Normalized(You you) =>
        Address is { } a && Roles.ContainsKey(Kind) ? this with { Address = a.AsBox(you.Box, you.PostOffice?.Address) } : this;

    /// <summary>
    /// The same detail, however it's written: a name or an email address in any case, an address that is the same place
    /// (<see cref="PostalAddress.SamePlace"/>), a post office by its name and, when both give one, its address.
    /// </summary>
    public bool Same(DetailProposal? other) => other is not null && other.Kind == Kind && Kind switch
    {
        DetailKind.Nickname or DetailKind.Email => string.Equals(Text, other.Text, StringComparison.OrdinalIgnoreCase),
        DetailKind.Home or DetailKind.Mailing or DetailKind.Shipping => Address?.SamePlace(other.Address) == true,
        DetailKind.PostOffice => string.Equals(Text, other.Text, StringComparison.OrdinalIgnoreCase)
            && (Address is null || other.Address is null || Address.SamePlace(other.Address)),
        _ => Flag == other.Flag,
    };

    /// <summary>What's wrong with it for its kind; null when it's a proposal that could be kept.</summary>
    public string? Problem() => Kind switch
    {
        DetailKind.Nickname => Text.Length is 0 or > 100 ? "A name, up to 100 characters." : null,
        DetailKind.Email => Text.Length is 0 or > 320 || !System.Net.Mail.MailAddress.TryCreate(Text, out var m) || m.Address != Text
            ? "An email address, in lowercase." : null,
        DetailKind.Home or DetailKind.Mailing or DetailKind.Shipping => Address is null ? "An address." : YouStore.Problem(Address),
        DetailKind.PostOffice => Text.Length is 0 or > 200 ? "The post office's name."
            : Address is not null ? YouStore.Problem(Address) : null,
        DetailKind.CarriersDeliver => Flag is null ? "Yes or no." : null,
        _ => "Not a detail Delta keeps.",
    };

    /// <summary>The value on one line, for its card and to edit (<see cref="FromLine"/> reads it back).</summary>
    public string Line() => Kind switch
    {
        DetailKind.Home or DetailKind.Mailing or DetailKind.Shipping => Address?.ToString() ?? "",
        DetailKind.PostOffice => Address is null ? Text : $"{Text}, {Address}",
        DetailKind.CarriersDeliver => Flag == true ? "yes" : "no",
        _ => Text,
    };

    /// <summary>The question it asks ("Is PO Box 118, Ridgeview, CO 80000 your mailing address?").</summary>
    public string Question() => Kind switch
    {
        DetailKind.Nickname => $"Do you go by \"{Text}\"?",
        DetailKind.Email => $"Is {Text} one of your email addresses?",
        DetailKind.Home or DetailKind.Mailing or DetailKind.Shipping => $"Is {Address} your {Roles[Kind]} address?",
        DetailKind.PostOffice => $"Is {Line()} your post office?",
        DetailKind.CarriersDeliver => Flag == true ? "Do UPS and FedEx deliver to your PO box?" : "Is it only USPS that delivers to your PO box?",
        _ => Line(),
    };
}
