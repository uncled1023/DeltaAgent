using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>One thing to fill in for a trigger or a step.</summary>
/// <param name="Name">Its name in the trigger's config or the step's payload.</param>
/// <param name="Type">"text", "long" (several lines), "number", "time", "yesNo" or "choice" (one of <paramref name="Options"/>).</param>
public sealed record PlaybookField(string Name, string Label, string Type = "text", bool Required = false, string Hint = "",
    IReadOnlyList<PlaybookOption>? Options = null, string Default = "");

public sealed record PlaybookOption(string Value, string Label);

/// <summary>A trigger or a kind of step, as the forms offer it.</summary>
/// <param name="Undo">For a step: the payload field its undo takes, when the user says what undoes it.</param>
/// <param name="Unavailable">Why it can't be used here (empty: it can).</param>
public sealed record PlaybookChoice(string Kind, string Title, string Hint, IReadOnlyList<PlaybookField> Fields, PlaybookField? Undo = null, string Unavailable = "");

/// <summary>
/// What a playbook's triggers and steps take: the one description the website's and the phone's forms are drawn from, and
/// what a playbook is checked against, whoever writes it (a form, or Delta in the chat).
/// </summary>
public static class PlaybookForm
{
    private static readonly IReadOnlyList<PlaybookOption> Days =
        [.. Enum.GetValues<RoutineDays>().Select(d => new PlaybookOption(d.Name(), d switch
        {
            RoutineDays.Daily => "Every day", RoutineDays.Weekdays => "Weekdays", RoutineDays.Weekends => "Weekends", _ => $"{d}s",
        }))];

    public static IReadOnlyList<PlaybookChoice> Triggers { get; } =
    [
        Trigger(PlaybookTriggerKind.Schedule, "At a time", "",
            new("time", "Time", "time", true), new("days", "Days", "choice", false, "", Days, RoutineDays.Daily.Name())),
        Trigger(PlaybookTriggerKind.Presence, "Someone comes or goes", "From the people Home Assistant follows.",
            new("event", "When", "choice", true, "",
                [new("arrivedHome", "Someone gets home"), new("leftHome", "Someone leaves"), new("nobodyHomeFor", "Nobody's been home for a while")], "arrivedHome"),
            new("person", "Who", "text", false, "Their name in Home Assistant. Empty: anyone."),
            new("minutes", "For at least (minutes)", "number", false, "Only for nobody home.", Default: "15")),
        Trigger(PlaybookTriggerKind.HomeState, "Something in the house", "Once each time it gets that way.",
            new("entity", "What", "text", true, "Its name in Home Assistant, or its id. Like: Front door, lock.front_door."),
            new("state", "Is", "text", true, "As Home Assistant says it: on, off, open, unlocked."),
            new("minutes", "For at least (minutes)", "number", false, "", Default: "15")),
        Trigger(PlaybookTriggerKind.FlightChange, "A flight changes", "One of your booked flights, from the airline's app and emails.",
            new("minDelayMinutes", "Leaves late by (minutes)", "number", true, "", Default: "30"),
            new("cancelled", "Or it's cancelled", "yesNo", Default: "true")),
        Trigger(PlaybookTriggerKind.BeforeEvent, "Before something on the calendar", "Once for each event, however close together.",
            new("titleContains", "Its title has", "text", false, "Empty: every timed event."),
            new("leadMinutes", "Minutes before", "number", true, "", Default: "30")),
        Trigger(PlaybookTriggerKind.InsightKind, "Delta notices something", "",
            new PlaybookField("kind", "What", "choice", true, "",
                [.. Enum.GetValues<InsightKind>().Select(k => new PlaybookOption(k.Name(), Capital(k.Words())))])),
    ];

    public static IReadOnlyList<PlaybookChoice> Steps { get; } =
    [
        Step(ActionKind.HomeControl, "Do something in the house", "", new PlaybookField("command", "Say it to the house", "text", true, "Like: turn off the porch lights."))
            with { Undo = new PlaybookField("command", "To undo it", "text", false, "Like: turn on the porch lights. Empty: no Undo.") },
        Step(ActionKind.Notify, "Tell me something", "", new("message", "What to say", "long", true), new("title", "Title", "text")),
        Step(ActionKind.TodoAdd, "Add to a to-do list", "", new("item", "What", "text", true), new("list", "List", "text", false, "One of your to-do lists. Empty: your reminders.")),
        Step(ActionKind.ShoppingAdd, "Add to the shopping list", "", new("name", "What", "text", true), new("quantity", "How much", "text"), new("store", "Only from", "text")),
        Step(ActionKind.PhoneAlarm, "Set an alarm on the phone", "", new("time", "Time", "time", true), new("label", "Label", "text")),
        Step(ActionKind.PhoneSetting, "Change a phone setting", "", new("setting", "Setting", "text", true, "Like: ringer, do not disturb."), new("value", "To", "text", true)),
        Step(ActionKind.CalendarBlock, "Block time on the calendar", "", new("title", "Title", "text"),
            new("durationMinutes", "Minutes", "number", Default: "30"),
            new("start", "Starts", "text", false, "Like: 2027-01-15 09:00. Empty: right before the event it's for, or in an hour.")),
        Step(ActionKind.GmailDraft, "Draft an email", "Saved in your drafts, never sent.", new("person", "To whom", "text", true),
            new("say", "What to say", "long", false, "Empty: Delta answers their last message."), new("to", "Address", "text", false, "Empty: the one Delta knows.")),
        Step(ActionKind.SendEmail, "Send an email", Asks, new("contactName", "To whom", "text", true), new("to", "Address", "text", true),
            new("subject", "Subject", "text"), new("body", "Message", "long", true)),
        Step(ActionKind.SendText, "Send a text", Asks, new("contactName", "To whom", "text", true), new("to", "Number", "text", true),
            new("body", "Message", "long", true)),
    ];

    private const string Asks = "Waits for your tap, unless Sending allows it.";

    /// <summary>What's wrong with a playbook, in words; null when it can be kept.</summary>
    /// <param name="canSend">Whether messages may be sent from here (an Open workspace's engine).</param>
    public static string? Problem(PlaybookTriggerKind trigger, string configJson, IReadOnlyList<PlaybookStep> steps, bool canSend)
    {
        if (Parse(configJson) is not { } config)
        {
            return "What starts it isn't written right.";
        }
        if (Missing(Triggers.First(t => t.Kind == trigger.Name()).Fields, config) is { } missing)
        {
            return $"What starts it: {missing}";
        }
        if (steps.Count == 0)
        {
            return "It needs at least one step.";
        }
        foreach (var (step, i) in steps.Select((s, i) => (s, i + 1)))
        {
            if (string.IsNullOrWhiteSpace(step.Title))
            {
                return $"Step {i} needs a title.";
            }
            if (step.Payload is null || Missing(Steps.First(s => s.Kind == step.Kind.Name()).Fields, step.Payload) is not null)
            {
                return $"Step {i} ({step.Title}): {(step.Payload is null ? "say what to do." : Missing(Steps.First(s => s.Kind == step.Kind.Name()).Fields, step.Payload))}";
            }
            if (!canSend && !Actions.IsSafeNonMessaging(step.Kind))
            {
                return $"Step {i} ({step.Title}): messages can't be sent from here.";
            }
        }
        return null;
    }

    private static string? Missing(IReadOnlyList<PlaybookField> fields, JsonObject given)
    {
        foreach (var f in fields)
        {
            var value = Text(given, f.Name);
            if (value.Length == 0)
            {
                if (f.Required)
                {
                    return $"\"{f.Label}\" is missing.";
                }
                continue;
            }
            var fine = f.Type switch
            {
                "number" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _),
                "time" => TimeOnly.TryParse(value, CultureInfo.InvariantCulture, out _),
                "choice" => f.Options!.Any(o => o.Value.Equals(value, StringComparison.OrdinalIgnoreCase)),
                "yesNo" => bool.TryParse(value, out _),
                _ => true,
            };
            if (!fine)
            {
                return $"\"{f.Label}\" can't be \"{value}\".";
            }
        }
        return null;
    }

    /// <summary>What was filled in, as it's kept: numbers as numbers, yes and no as such, a time as "17:30", a choice as the form has it, and nothing for what's empty.</summary>
    public static JsonObject Tidy(IReadOnlyList<PlaybookField> fields, JsonObject given)
    {
        var tidy = new JsonObject();
        foreach (var (name, value) in given)
        {
            var text = Text(given, name);
            if (value is JsonValue && text.Length == 0)
            {
                continue;
            }
            tidy[name] = fields.FirstOrDefault(f => f.Name == name)?.Type switch
            {
                "number" when int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n,
                "yesNo" when bool.TryParse(text, out var b) => b,
                "time" when TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var at) => at.ToString("HH:mm", CultureInfo.InvariantCulture),
                "choice" => fields.First(f => f.Name == name).Options!.FirstOrDefault(o => o.Value.Equals(text, StringComparison.OrdinalIgnoreCase))?.Value ?? text,
                not null => text,  // a number typed for a text (a phone number) is text
                null => value?.DeepClone(),
            };
        }
        return tidy;
    }

    public static string Tidy(PlaybookTriggerKind trigger, string configJson) =>
        Parse(configJson) is { } config ? Tidy(Triggers.First(t => t.Kind == trigger.Name()).Fields, config).ToJsonString() : "{}";

    public static List<PlaybookStep> Tidy(IReadOnlyList<PlaybookStep> steps) =>
        [.. steps.Select(s => s with
        {
            Title = s.Title.Trim(), Payload = Tidy(Steps.First(x => x.Kind == s.Kind.Name()).Fields, s.Payload),
            UndoPayload = s.UndoPayload is { } undo && Tidy([], undo) is { Count: > 0 } kept ? kept : null,
        })];

    /// <summary>What starts a playbook, in a sentence.</summary>
    public static string Describe(Playbook p)
    {
        var c = Parse(p.TriggerConfigJson) ?? [];
        string T(string name) => Text(c, name);
        return p.TriggerKind switch
        {
            PlaybookTriggerKind.Schedule =>
                $"{Days.FirstOrDefault(d => d.Value.Equals(T("days"), StringComparison.OrdinalIgnoreCase))?.Label ?? "Every day"} at " +
                (TimeOnly.TryParse(T("time"), CultureInfo.InvariantCulture, out var at) ? at.ToString("h:mm tt", CultureInfo.InvariantCulture) : T("time")),
            PlaybookTriggerKind.Presence => T("event") switch
            {
                "nobodyHomeFor" => $"Nobody home for {(T("minutes") is { Length: > 0 } m ? m : "0")} minutes",
                "leftHome" => $"{(T("person") is { Length: > 0 } who ? who : "Someone")} leaves home",
                _ => $"{(T("person") is { Length: > 0 } who ? who : "Someone")} gets home",
            },
            PlaybookTriggerKind.HomeState => $"{T("entity")} is {T("state")}{(T("minutes") is { Length: > 0 } and not "0" and var m ? $" for {m} minutes" : "")}",
            PlaybookTriggerKind.FlightChange =>
                $"A flight leaves {(T("minDelayMinutes") is { Length: > 0 } m ? m : "30")} minutes late{(T("cancelled").Equals("true", StringComparison.OrdinalIgnoreCase) ? " or is cancelled" : "")}",
            PlaybookTriggerKind.BeforeEvent =>
                $"{(T("leadMinutes") is { Length: > 0 } m ? m : "30")} minutes before {(T("titleContains") is { Length: > 0 } t ? $"“{t}”" : "anything")} on the calendar",
            PlaybookTriggerKind.InsightKind => $"Delta notices: {EnumText.Parse<InsightKind>(T("kind"))?.Words() ?? T("kind")}",
            _ => "",
        };
    }

    public static JsonObject? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A field as text, however it's written (30 or "30", true or "true").</summary>
    public static string Text(JsonObject? given, string name) => given?[name] is JsonValue v ? v.ToString().Trim() : "";

    public static string Text(string json, string name) => Text(Parse(json), name);

    /// <summary>What each kind takes, for the chat model: "schedule {time, days?}; …".</summary>
    public static string Says(IReadOnlyList<PlaybookChoice> choices) => string.Join("; ", choices.Select(c => $"{c.Kind} {{{string.Join(", ", c.Fields.Select(f =>
        f.Name + (f.Required ? "" : "?") + (f.Options is { Count: <= 4 } o ? $": {string.Join("|", o.Select(x => x.Value))}" : "")))}}}")) + ".";

    private static PlaybookChoice Trigger(PlaybookTriggerKind kind, string title, string hint, params PlaybookField[] fields) => new(kind.Name(), title, hint, fields);

    private static PlaybookChoice Step(ActionKind kind, string title, string hint, params PlaybookField[] fields) => new(kind.Name(), title, hint, fields);

    private static string Capital(string s) => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
}
