using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;

namespace Delta.Agent;

/// <summary>
/// What of the house a guest may see and change (docs/presence.md): lights, plugs, fans, TVs and music, the thermostat, the
/// weather. They may add to the shopping list too, never see it. Never a lock, a door, a cover, an alarm, a camera, or who's home. It's a list of what is allowed, so a kind of
/// device or a script added to Home Assistant later isn't a guest's until it's added here. Whoever holds Home Assistant
/// applies it (a workspace answering Delta's <c>guest</c> call), and says which kinds of device a command may reach, so Home
/// Assistant itself never matches a lock called "front door".
/// </summary>
public static class GuestHouse
{
    /// <summary>The kinds of device a guest may turn on and off.</summary>
    public static readonly IReadOnlyList<string> Controls = ["light", "switch", "fan", "media_player"];

    /// <summary>The kinds of device a guest may see the state of.</summary>
    public static readonly IReadOnlyList<string> Sees = [.. Controls, "climate", "weather"];

    /// <summary>Home Assistant's tools (as <see cref="HomeTools"/> names them) a guest may use.</summary>
    private static readonly HashSet<string> Tools = new(StringComparer.Ordinal)
    {
        HomeTools.LiveContext, "homeTurnOn", "homeTurnOff", "homeLightSet", "homeFanSetSpeed",
        "homeMediaPause", "homeMediaUnpause", "homeMediaNext", "homeMediaPrevious", "homeMediaPlayerMute", "homeMediaPlayerUnmute",
        "homeMediaSearchAndPlay", "homeSetVolume", "homeSetVolumeRelative",
        "homeClimateGetTemperature", "homeThermostatStatus", "homeThermostatSet", "homeThermostatPreset",
    };

    /// <summary>The tools that can reach any kind of device, so the kinds are always said.</summary>
    private static readonly HashSet<string> AnyKind = new(StringComparer.Ordinal) { HomeTools.LiveContext, "homeTurnOn", "homeTurnOff" };

    /// <summary>Adds to the shopping list. It never says what's on it, not even that something was there already.</summary>
    public const string ShoppingTool = "addShopping";

    /// <summary>The most things added at once.</summary>
    private const int MaxItems = 20;

    private static JsonObject ShoppingDefinition() => new()
    {
        ["name"] = ShoppingTool,
        ["description"] = "Puts things on the house's shopping list, one entry per thing. It only adds: what's on the list can't be read or changed here.",
        ["input_schema"] = JsonNode.Parse("""
            {"type": "object", "properties": {"items": {"type": "array", "description": "What to add", "items": {"type": "object", "properties": {
              "name": {"type": "string", "description": "The thing, without the amount (\"Ground beef\")"},
              "quantity": {"type": "string", "description": "How much, if said (\"2 lbs\", \"a dozen\")"},
              "note": {"type": "string", "description": "Anything else said about it (\"the oat kind\")"}}, "required": ["name"]}}}, "required": ["items"]}
            """),
    };

    private static string AddShopping(Shopping shopping, JsonNode? items)
    {
        var added = new List<string>();
        foreach (var item in (items as JsonArray ?? []).Take(MaxItems))
        {
            string Text(string field) => item is JsonObject o && o[field] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            var name = item is JsonValue plain && plain.TryGetValue<string>(out var only) ? only : Text("name");
            if (shopping.AddForGuest(name, Text("quantity"), Text("note")))
            {
                added.Add(Quarantine.Clip(name, 80));  // as they said it, never as it's on the list
            }
        }
        return added.Count > 0 ? $"Added to the shopping list: {string.Join(", ", added)}." : "Failed: nothing to add.";
    }

    public static bool May(string tool) => tool == ShoppingTool || Tools.Contains(tool);

    /// <summary>
    /// The input as it's sent: for a tool that can reach any kind of device, only the kinds a guest may (the ones asked for
    /// that are among them, or all of those). Null when it asks only for kinds a guest may not.
    /// </summary>
    public static Dictionary<string, JsonElement>? Limited(string tool, IReadOnlyDictionary<string, JsonElement> input)
    {
        var limited = input.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        if (!AnyKind.Contains(tool))
        {
            return limited;
        }
        var allowed = tool == HomeTools.LiveContext ? Sees : Controls;
        var asked = !input.TryGetValue("domain", out var domain) ? []
            : domain.ValueKind == JsonValueKind.Array ? domain.EnumerateArray().Select(d => d.ToString()).ToList()
            : domain.ToString() is { Length: > 0 } one ? [one] : [];
        var kinds = asked.Count == 0 ? allowed : [.. allowed.Intersect(asked, StringComparer.OrdinalIgnoreCase)];
        if (kinds.Count == 0)
        {
            return null;
        }
        limited["domain"] = JsonSerializer.SerializeToElement(kinds);
        return limited;
    }

    /// <summary>
    /// What a guest is shown of a tool's answer: of the live overview, only the devices of the kinds they may see, whatever
    /// Home Assistant sent. One in a form this doesn't know shows nothing.
    /// </summary>
    public static string Shown(string tool, string output)
    {
        if (tool != HomeTools.LiveContext || output.StartsWith("Failed", StringComparison.Ordinal))
        {
            return output;
        }
        var text = output;
        try
        {
            if (JsonNode.Parse(output) is JsonObject wrapped)
            {
                text = (string?)wrapped["result"] ?? (string?)wrapped["error"] ?? "";
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Plain text already.
        }
        // A YAML list, one device each: "- names: Small lamp", then its lines indented. The names come first, so the last
        // line saying its kind is the real one, whatever something is called.
        var devices = new List<List<string>>();
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                devices.Add([line]);
            }
            else if (devices.Count > 0)
            {
                devices[^1].Add(line);
            }
        }
        var shown = devices.Where(d => d.Select(l => l[Math.Min(2, l.Length)..]).LastOrDefault(l => l.StartsWith("domain:", StringComparison.Ordinal)) is { } kind
            && Sees.Contains(kind["domain:".Length..].Trim().Trim('\'', '"'))).ToList();
        return shown.Count == 0 ? "No such device (or none a guest may see)." : string.Join('\n', shown.SelectMany(d => d)).TrimEnd();
    }

    /// <summary>
    /// Delta's <c>guest</c> call, answered by whoever holds Home Assistant: <c>tools</c> lists what a guest may use,
    /// <c>run</c> runs one. Only where the house may be changed for Delta (<paramref name="mayAct"/>) do the ones that
    /// change it count.
    /// </summary>
    /// <param name="shopping">The house's shopping list; null where a guest may not add to it.</param>
    public static async Task<(JsonNode? Result, string Problem)> AnswerAsync(HomeTools home, Shopping? shopping, JsonObject call, bool mayAct, CancellationToken ct)
    {
        bool Can(string tool) => tool == ShoppingTool ? shopping is not null : May(tool) && home.Has(tool) && (mayAct || HomeTools.ReadsOnly(tool));
        switch ((string?)call["what"])
        {
            case "tools":
                return (new JsonObject
                {
                    ["tools"] = new JsonArray([.. shopping is null ? Array.Empty<JsonNode>() : [ShoppingDefinition()], .. home.Definitions.Select(t => t.TryPickTool(out var tool) ? tool : null).OfType<Tool>()
                        .Where(t => Can(t.Name)).Select(t => (JsonNode)new JsonObject
                        {
                            ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = JsonSerializer.SerializeToNode(t.InputSchema),
                        })]),
                }, "");
            case "run":
                var name = (string?)call["tool"] ?? "";
                if (!Can(name))
                {
                    return (null, $"A guest has no tool {name}.");
                }
                if (name == ShoppingTool)
                {
                    return (new JsonObject { ["output"] = AddShopping(shopping!, (call["input"] as JsonObject)?["items"]) }, "");
                }
                var input = (call["input"] as JsonObject ?? []).Deserialize<Dictionary<string, JsonElement>>() ?? [];
                string output;
                try
                {
                    output = Limited(name, input) is { } limited ? Shown(name, await home.RunAsync(name, limited, ct))
                        : "Failed: that isn't something a guest may control.";
                }
                catch (Exception ex) when (ex is HttpRequestException or HomeAssistantNotConnectedException)
                {
                    output = "Failed: the house can't be reached right now.";
                }
                return (new JsonObject { ["output"] = output }, "");
            default:
                return (null, $"It doesn't know guest \"{(string?)call["what"]}\".");
        }
    }
}
