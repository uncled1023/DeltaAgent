using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;

namespace Delta.Agent;

/// <summary>
/// The house, through Home Assistant's own tools for language models: its Model Context Protocol server (the
/// <c>mcp_server</c> integration, set to the Assist API). They're what HA's own AI agents use: live state with areas and
/// aliases (<c>homeGetLiveContext</c>), turning things on and off, light brightness and color, thermostats, media, and
/// the scripts exposed to Assist. HA resolves names and areas, and only what's exposed to Assist can be reached, so the
/// exposure list in HA is what Delta may touch.
/// <para>
/// The list comes from HA itself and is reloaded every few minutes, so a new kind of device (a thermostat added to HA brings
/// the climate tools) shows up without a change here. HA's tools Delta already has its own of (calendars, lists, the phone
/// scripts, the time, satellite timers) are left out, and so is HA's one-temperature thermostat intent (see
/// <see cref="DeltaName"/>): the house's <c>thermostat_set</c> and <c>thermostat_preset</c> scripts handle a range. Each keeps HA's description and input schema, named
/// <c>home</c> + its intent (<c>HassLightSet</c> → <c>homeLightSet</c>, the <c>thermostat_set</c> script → <c>homeThermostatSet</c>).
/// </para>
/// </summary>
public sealed class HomeTools(HomeAssistant ha, ILogger<HomeTools> log, DeltaOptions? options = null) : BackgroundService
{
    public const string Prefix = "home";

    public const string LiveContext = "homeGetLiveContext";

    /// <summary>
    /// Tools that only read (dry runs let them through, and they aren't habits worth recording): HA's live context, and
    /// the thermostat's status (the range it keeps isn't in the live context).
    /// </summary>
    public static bool ReadsOnly(string name) => name is LiveContext or "homeThermostatStatus";

    /// <summary>
    /// One of HA's tools by its name: <c>home</c> and then its intent (<c>homeTurnOn</c>); Delta's own <c>homeControl</c> isn't.
    /// </summary>
    public static bool IsHaName(string name) =>
        name.Length > Prefix.Length && name.StartsWith(Prefix, StringComparison.Ordinal) && char.IsUpper(name[Prefix.Length]) && name != "homeControl";

    /// <summary>What one of HA's tools does, in words: <c>homeLightSet</c> is "light set".</summary>
    public static string Words(string name) =>
        string.Join(' ', System.Text.RegularExpressions.Regex.Split(name[Prefix.Length..], "(?<=[a-z0-9])(?=[A-Z])").Select(w => w.ToLowerInvariant()));

    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);

    private sealed record Entry(string HaName, ToolUnion Definition);

    private volatile Snapshot _current = new([], new Dictionary<string, Entry>());

    private sealed record Snapshot(IReadOnlyList<ToolUnion> Definitions, IReadOnlyDictionary<string, Entry> ByName);

    /// <summary>HA's tools as Delta's, sorted by name (the list stays the same between reloads, so the prompt cache holds).</summary>
    public IReadOnlyList<ToolUnion> Definitions => _current.Definitions;

    /// <summary>Whether HA's tools are loaded (then they, not <c>homeControl</c>, are how the chat model runs the house).</summary>
    public bool Loaded => _current.ByName.Count > 0;

    public bool Has(string name) => _current.ByName.ContainsKey(name);

    /// <summary>
    /// Delta's name for one of HA's MCP tools, or null if Delta leaves it out. HA names them domain__Tool
    /// (<c>intent__HassTurnOn</c>, <c>light__HassLightSet</c>, <c>script__thermostat_preset</c>).
    /// </summary>
    public static string? DeltaName(string haName)
    {
        var split = haName.IndexOf("__", StringComparison.Ordinal);
        var domain = split > 0 ? haName[..split] : "";
        var tool = split > 0 ? haName[(split + 2)..] : haName;
        if (domain is "calendar" or "todo" or "llm"                 // Delta's own calendar, list and time tools
            || tool.Contains("Timer", StringComparison.Ordinal)     // timers on voice satellites; Delta's are on the phone
            || (domain == "script" && tool.StartsWith("phone_", StringComparison.Ordinal))  // Delta runs those itself
            // One temperature only: a thermostat running heat and AC as a range (the Nest, in heat-cool) ignores it and
            // reports success. script.thermostat_set (homeThermostatSet) sets the range, or one setpoint in heat or cool.
            || tool == "HassClimateSetTemperature"
            || tool.Length == 0)
        {
            return null;
        }
        if (tool.StartsWith("Hass", StringComparison.Ordinal) && tool.Length > 4 && char.IsUpper(tool[4]))
        {
            tool = tool[4..];
        }
        // Its words, each capitalized: an intent's are already (LightSet), a script's are split at what isn't a letter or digit
        // (thermostat_set is ThermostatSet).
        var sb = new StringBuilder(Prefix);
        var upper = true;
        foreach (var c in tool)
        {
            if (!char.IsLetterOrDigit(c))
            {
                upper = true;
                continue;
            }
            sb.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        var name = sb.ToString();
        return name.Length <= 64 ? name : name[..64];
    }

    /// <summary>Delta's definitions for HA's tool list (an MCP tools/list result), skipping what <see cref="DeltaName"/> leaves out.</summary>
    public static IReadOnlyDictionary<string, (string HaName, ToolUnion Definition)> FromMcp(JsonArray tools)
    {
        var result = new SortedDictionary<string, (string, ToolUnion)>(StringComparer.Ordinal);
        foreach (var t in tools)
        {
            if ((string?)t?["name"] is not { Length: > 0 } haName || DeltaName(haName) is not { } name || result.ContainsKey(name))
            {
                continue;
            }
            var schema = t["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            var raw = schema.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
            raw.TryAdd("type", JsonSerializer.SerializeToElement("object"));
            var description = ((string?)t["description"] ?? "").Trim();
            result[name] = (haName, new ToolUnion(new Tool
            {
                Name = name,
                Description = $"The house (Home Assistant): {description}",
                InputSchema = InputSchema.FromRawUnchecked(raw),
            }));
        }
        return result;
    }

    /// <summary>Runs one of HA's tools. HA's own errors come back starting "Failed" (so they aren't recorded as done).</summary>
    public async Task<string> RunAsync(string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!_current.ByName.TryGetValue(name, out var entry))
        {
            return $"Unknown tool {name}.";
        }
        var arguments = new JsonObject();
        foreach (var (key, value) in input)
        {
            arguments[key] = JsonNode.Parse(value.GetRawText());
        }
        var (text, isError) = await ha.McpCallAsync(entry.HaName, arguments, ct);
        if (isError)
        {
            if (text.Contains("not found", StringComparison.OrdinalIgnoreCase) && text.Contains("tool", StringComparison.OrdinalIgnoreCase))
            {
                _ = Task.Run(() => RefreshAsync(CancellationToken.None), CancellationToken.None);  // HA's list changed
            }
            return $"Failed: Home Assistant said: {text}";
        }
        return text.Length > 0 ? text : "Done.";
    }

    /// <summary>Reloads HA's tool list. False (and the old list kept) when HA can't be reached.</summary>
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        if (options is { HomeControl: false } or { Engine: false })
        {
            return true;  // the house isn't run from here (Delta without an engine: its home tools are the default workspace's)
        }
        if (!ha.Connected)
        {
            return false;
        }
        try
        {
            var loaded = FromMcp(await ha.McpToolsAsync(ct));
            var before = _current.ByName.Keys.ToHashSet();
            _current = new Snapshot(
                loaded.Values.Select(v => v.Definition).ToList(),
                loaded.ToDictionary(p => p.Key, p => new Entry(p.Value.HaName, p.Value.Definition)));
            if (!before.SetEquals(loaded.Keys))
            {
                log.LogInformation("Home Assistant tools: {Tools}", string.Join(", ", loaded.Keys));
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Couldn't load Home Assistant's tools ({Error}); keeping {Count} from before.", ex.Message, _current.ByName.Count);
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var ok = await RefreshAsync(stoppingToken);
            await Task.Delay(ok ? Refresh : Retry, stoppingToken);
        }
    }
}
