using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Delta.Phone.Assistant.Local;

/// <summary>A language model running on the phone (Gemini Nano through AICore, or Gemma through LiteRT-LM).</summary>
public interface IOnDeviceModel
{
    /// <summary>For the log and the chat ("Gemini Nano", "Gemma 4 E2B").</summary>
    string Name { get; }

    /// <summary>Whether it can answer right now (installed, loaded, and allowed: Nano only while the app is on screen).</summary>
    Task<bool> CanAnswerAsync(CancellationToken ct);

    /// <summary>One completion: the system instruction and the conversation so far as one prompt.</summary>
    Task<string> GenerateAsync(string system, string prompt, CancellationToken ct);
}

/// <summary>
/// Runs a small on-device model as Delta: the question plus what the phone knows that's relevant
/// (pinned facts, matching Notebook lines, today's and tomorrow's schedule), and the same tools
/// as Delta's offline set (<see cref="LocalTools"/>), through a JSON protocol: each turn the model
/// replies with one JSON object, either an answer or a tool call, and the tool's result comes back
/// as the next turn. The protocol is the same for Gemini Nano (which has no tool calling on a
/// Pixel 9) and Gemma, so both behave alike. "UNKNOWN" means it can't answer from what it has.
/// </summary>
public sealed partial class OnDeviceAgent(IOnDeviceModel model, LocalTools tools, Func<JsonObject?> snapshot)
{
    private const int MaxRounds = 3;
    public const string Unknown = "UNKNOWN";

    public string Name => model.Name;

    public Task<bool> CanAnswerAsync(CancellationToken ct) => model.CanAnswerAsync(ct);

    /// <returns>The answer, or null if the model couldn't answer from what the phone has.</returns>
    public async Task<LocalAnswer?> AnswerAsync(string question, DateTime now, IReadOnlyList<(string Role, string Text)> history,
        Action<string, string>? onEvent, CancellationToken ct)
    {
        var system = SystemPrompt(now);
        var transcript = new StringBuilder();
        transcript.Append("Context:\n").Append(BuildContext(tools, snapshot, question, now)).Append("\n\n");
        // The last exchange, for follow-ups ("and tomorrow?").
        foreach (var (role, text) in history.TakeLast(2))
        {
            transcript.Append(role == "user" ? "User: " : "Delta: ").Append(text.Length > 400 ? text[..400] : text).Append('\n');
        }
        transcript.Append("User: ").Append(question.Trim()).Append('\n');
        var used = new List<string>();
        for (var round = 0; round < MaxRounds; round++)
        {
            var raw = await model.GenerateAsync(system, transcript.ToString() + "Delta (JSON):", ct);
            var reply = Parse(raw);
            if (reply is { Tool: { } name } && LocalTools.All.Any(t => t.Name == name))
            {
                if (LocalTools.All.First(t => t.Name == name).Action && !ActionAsked(question, name, reply.Args ?? []))
                {
                    // A small model reaching for an action the user didn't ask for (e.g. saving a note in
                    // answer to a question): never act on that. The question counts as unanswered.
                    Offline.OfflineLog.Write($"{model.Name} wanted {name}({(reply.Args ?? []).ToJsonString()}) for \"{question}\"; not asked for, so not done.");
                    return null;
                }
                onEvent?.Invoke("tool", name);
                var result = await tools.RunAsync(name, reply.Args ?? [], ct);
                used.Add(name);
                transcript.Append("Delta (JSON): ").Append(raw.Trim()).Append('\n')
                    .Append("Tool result (").Append(name).Append("): ").Append(result).Append('\n');
                // An action's result is the confirmation; no need for another round.
                if (LocalTools.All.First(t => t.Name == name).Action)
                {
                    return new LocalAnswer(result, used);
                }
                continue;
            }
            var answer = (reply?.Answer ?? raw).Trim().Trim('"');
            if (answer.Length == 0 || answer.Contains(Unknown, StringComparison.Ordinal) || IsCantAnswer(answer))
            {
                return null;
            }
            return new LocalAnswer(answer, used);
        }
        return null;
    }

    private string SystemPrompt(DateTime now)
    {
        var name = (string?)snapshot()?["userName"] is { Length: > 0 } n ? n : "the user";
        var sb = new StringBuilder();
        sb.Append($"You are Delta, {name}'s personal assistant. You're running on {name}'s phone because the home server ")
          .Append("can't be reached, so you only know what's in the Context and what your tools return.\n")
          .Append($"Now: {now.ToString("dddd, MMMM d, yyyy h:mm tt", CultureInfo.InvariantCulture)}.\n")
          .Append("Reply with ONE JSON object and nothing else, either\n")
          .Append("{\"answer\": \"your reply\"}  (one to three short plain sentences, speaking to the user as \"you\")\n")
          .Append("or\n{\"tool\": \"name\", \"args\": {...}}  to use a tool. Tools:\n");
        foreach (var t in LocalTools.All)
        {
            sb.Append("- ").Append(t.Name).Append('(')
              .Append(string.Join(", ", t.Parameters.Select(p => p.Required ? p.Name : p.Name + "?")))
              .Append("): ").Append(t.Description).Append('\n');
        }
        sb.Append("Use a tool to change anything (lists, reminders, alarms, timers, the Notebook, loops); never claim you did something ")
          .Append("without calling its tool. Times are local; dates are YYYY-MM-DD, times HH:MM (24-hour).\n")
          .Append("Only state facts from the Context or a tool result. If you can't answer from them (news, weather, general knowledge ")
          .Append($"you're unsure of, anything else), reply {{\"answer\": \"{Unknown}\"}}.\n")
          .Append("Questions about the outside world (store hours, businesses, news, sports, prices, people who aren't the user's contacts) ")
          .Append($"aren't in the user's data: reply {{\"answer\": \"{Unknown}\"}}. Never answer them with the user's schedule or lists instead.");
        return sb.ToString();
    }

    /// <summary>What the model always gets: pinned facts, kept lessons, Notebook lines matching the question, today and tomorrow.</summary>
    public static string BuildContext(LocalTools tools, Func<JsonObject?> snapshot, string question, DateTime now)
    {
        var s = snapshot();
        var sb = new StringBuilder();
        var pinned = (s?["facts"] as JsonArray ?? []).Where(f => (bool?)f?["pinned"] == true).Select(f => (string?)f?["text"]).OfType<string>();
        var core = string.Join(" ", pinned);
        if (core.Length > 0)
        {
            sb.Append("About the user: ").Append(core.Length > 1200 ? core[..1200] : core).Append('\n');
        }
        // The lessons the user kept in the Notebook (How I work), newest first.
        var lessons = string.Join(" ", (s?["lessons"] as JsonArray ?? []).Reverse().Select(l => (string?)l?["text"]).OfType<string>());
        if (lessons.Length > 0)
        {
            sb.Append("How the user wants you to work (follow these): ").Append(lessons.Length > 800 ? lessons[..800] : lessons).Append('\n');
        }
        foreach (var line in tools.Relevant(question, 4))
        {
            sb.Append(line.Length > 300 ? line[..300] : line).Append('\n');
        }
        sb.Append(tools.Schedule(now.Date, 2)).Append('\n');
        if (s?["generated"] is { } generated && DateTimeOffset.TryParse((string?)generated, out var at))
        {
            sb.Append($"(Saved from the server {at.LocalDateTime.ToString("MMM d h:mm tt", CultureInfo.InvariantCulture)}.)");
        }
        return sb.ToString().Trim();
    }

    private sealed record Reply(string? Answer, string? Tool, JsonObject? Args);

    /// <summary>
    /// Whether the user's own words ask for this action, and its text comes from what they said. The
    /// models may only act on a request: "what time does Target open?" must never add a note, whatever
    /// the conversation before it was about.
    /// </summary>
    public static bool ActionAsked(string question, string tool, JsonObject args)
    {
        var cue = tool switch
        {
            "addToList" => ActionCue.AddToList,
            "remember" => ActionCue.Remember,
            "setReminder" => ActionCue.Reminder,
            "setAlarm" => ActionCue.Alarm,
            "setTimer" => ActionCue.Timer,
            "addLoop" => ActionCue.AddLoop,
            "closeLoop" => ActionCue.CloseLoop,
            _ => null,
        };
        if (cue is null || !cue.IsMatch(question))
        {
            return false;
        }
        // The thing being saved has to come from the request (not from an earlier exchange).
        var text = tool switch
        {
            "addToList" => (string?)args["item"],
            "remember" => (string?)args["fact"],
            "setReminder" => (string?)args["task"],
            "addLoop" => $"{(string?)args["person"]} {(string?)args["what"]}",
            "closeLoop" => (string?)args["match"],
            _ => null,
        };
        if (text is null)
        {
            return true;  // alarms and timers: the time is checked by the tool itself
        }
        var said = LocalTools.Words(question);
        return LocalTools.Words(text).Any(said.Contains);
    }

    private static class ActionCue
    {
        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        public static readonly Regex AddToList = new(@"\b(add|put|note|jot|write\s+down|list|buy|get\s+some|pick\s+up)\b", Options);
        public static readonly Regex Remember = new(@"\b(remember|keep\s+in\s+mind|don't\s+forget|note\s+that|for\s+future\s+reference)\b", Options);
        public static readonly Regex Reminder = new(@"\b(remind|reminder)\b", Options);
        public static readonly Regex Alarm = new(@"\b(alarm|wake\s+me)\b", Options);
        public static readonly Regex Timer = new(@"\btimer\b", Options);
        public static readonly Regex AddLoop = new(@"\b(track|i\s+owe|owes\s+me|i\s+promised|follow\s+up|waiting\s+(on|for)|i\s+need\s+to\s+send|loop)\b", Options);
        public static readonly Regex CloseLoop = new(@"\b(done|did|finished|handled|sent|paid|replied|answered|took\s+care|close|mark)\b", Options);
    }

    /// <summary>
    /// Small models often say they can't answer in their own words instead of the agreed UNKNOWN ("I don't
    /// have access to real-time information…"). That's not an answer: the user gets the honest "can't answer
    /// that without a connection", and the exchange isn't kept.
    /// </summary>
    public static bool IsCantAnswer(string answer) => CantAnswer().IsMatch(answer);

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(real[- ]time|(do not|don't|doesn't|does not) have (access|information|the ability)|(can't|cannot|can not|unable to|not able to) (look (that |it )?up|access|browse|search|provide|check)|recommend checking|as an ai\b|i('m| am) (just )?a (language model|text-based))", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CantAnswer();

    /// <summary>The model's JSON (tolerant: text around it, code fences); plain text counts as the answer.</summary>
    private static Reply? Parse(string raw)
    {
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }
        try
        {
            if (JsonNode.Parse(raw[start..(end + 1)]) is not JsonObject o)
            {
                return null;
            }
            return new Reply(o["answer"]?.ToString(), o["tool"]?.ToString(), o["args"] as JsonObject ?? o["arguments"] as JsonObject);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
