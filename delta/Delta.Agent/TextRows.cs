using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What a stored message is.</summary>
[JsonConverter(typeof(CamelCaseEnum<TextKind>))]
public enum TextKind
{
    Text,

    /// <summary>A voicemail's transcript.</summary>
    Voicemail,
}

/// <summary>A message as an engine keeps it (<see cref="TextMessage"/>), for 60 days.</summary>
[Index(nameof(ThreadKey), nameof(Time))]
[Index(nameof(Conversation), nameof(Time))]
[Index(nameof(Processed))]
[Index(nameof(Hash), IsUnique = true)]
public sealed class StoredText
{
    public long Id { get; set; }

    /// <summary>The source: "sms", "gmessages", "messenger", or the app's package for a notification.</summary>
    public string App { get; set; } = "";

    /// <summary>The thread's name to show: the contact's name for a one-to-one thread.</summary>
    public string Conversation { get; set; } = "";

    public bool IsGroup { get; set; }

    public string Sender { get; set; } = "";

    public bool FromMe { get; set; }

    public string Body { get; set; } = "";

    public DateTimeOffset Time { get; set; }

    public TextKind Kind { get; set; }

    /// <summary>The thread, its direction, its text and its time: the same message from another source isn't kept twice.</summary>
    public required string Hash { get; set; }

    /// <summary>Read for loops (or too old to be: context only).</summary>
    public bool Processed { get; set; }

    public DateTimeOffset Received { get; set; }

    /// <summary>
    /// The thread it's in, reconciled across sources: <c>p:name</c> (a person), <c>n:digits</c> (a number), <c>g:members</c> (a
    /// group by its members), <c>gn:name</c> (a group known only by its name); <c>v:</c> before one for a voicemail.
    /// </summary>
    public required string ThreadKey { get; set; }

    /// <summary>The sender's number, when known.</summary>
    public string? Address { get; set; }

    public TextMessage ToMessage() => new(Id, App, Conversation, IsGroup, Sender, FromMe, Body, Time, Kind, Processed);
}

/// <summary>How to open a thread in an app it came through: the app's own id for it, else the numbers (<c>tel:...</c>).</summary>
[PrimaryKey(nameof(ThreadKey), nameof(App))]
public sealed class TextRef
{
    public required string ThreadKey { get; set; }

    public required string App { get; set; }

    public required string Ref { get; set; }

    public DateTimeOffset Updated { get; set; }
}

/// <summary>The rules open text loops were last checked under (<see cref="Texts.RuleVersion"/>). One row.</summary>
public sealed class TextRules
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; } = 1;

    public int Version { get; set; }
}
