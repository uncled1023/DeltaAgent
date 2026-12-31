using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Delta.Agent.Compartments;

namespace Delta.Agent;

/// <summary>What a guest may use (<see cref="GuestAgent"/>): tests have their own.</summary>
public interface IGuestTools
{
    Task<IReadOnlyList<Tool>> ListAsync(CancellationToken ct);

    /// <summary>Runs one for a guest at <paramref name="body"/>. What it says carries its label, which the gate checks.</summary>
    Task<Labelled<string>> RunAsync(string name, IReadOnlyDictionary<string, JsonElement> input, string? body, CancellationToken ct);
}

/// <summary>
/// A guest's tools, all of them: the house (<see cref="GuestHouse"/>, from whoever holds Home Assistant: the default
/// workspace, or Delta's own engine), adding to its shopping list, the weather at the house, and asking the phones of those who live here whether it's them. None of
/// Delta's other tools is reachable from here, and nothing a guest does is kept as one of your habits.
/// </summary>
public sealed class GuestTools(Home house, HomeTools own, Weather weather, Geo geo, Delta.Door.RoomPhones phones, Shopping shopping, DeltaOptions options,
    ILogger<GuestTools> log)
    : IGuestTools
{
    public const string WeatherTool = "getWeather";
    public const string AskOwnerTool = "askIfOwner";

    private static readonly TimeSpan ListedFor = TimeSpan.FromMinutes(10);

    private volatile Tuple<DateTimeOffset, IReadOnlyList<Tool>>? _listed;

    private static readonly Tool Forecast = new()
    {
        Name = WeatherTool,
        Description = "The weather at the house: now, the next hours, and each day's forecast for the week.",
        InputSchema = new InputSchema { Properties = new Dictionary<string, JsonElement>() },
    };

    private static readonly Tool AskOwner = new()
    {
        Name = AskOwnerTool,
        Description = "Asks the owner's phone whether it's them talking here. Use it when they ask for something only the owner can have "
            + "(mail, messages, calendar, what's on a list, reminders, money, notes, anything about the owner, locks and doors) or say they are the owner or live here. "
            + "Then tell them in a sentence what to do, as it says.",
        InputSchema = new InputSchema { Properties = new Dictionary<string, JsonElement>() },
    };

    public async Task<IReadOnlyList<Tool>> ListAsync(CancellationToken ct) => [.. await HouseToolsAsync(ct), Forecast, AskOwner];

    private async Task<IReadOnlyList<Tool>> HouseToolsAsync(CancellationToken ct)
    {
        if (_listed is { } listed && DateTimeOffset.UtcNow - listed.Item1 < ListedFor)
        {
            return listed.Item2;
        }
        if ((await CallAsync(new JsonObject { ["what"] = "tools" }, ct))?["tools"] is not JsonArray given)
        {
            return _listed?.Item2 ?? [];  // not reached: what it had before, and it's asked again next time
        }
        var tools = new List<Tool>();
        foreach (var t in given.OfType<JsonObject>())
        {
            // Checked here too: what a workspace offers is only ever narrowed.
            if ((string?)t["name"] is { } name && GuestHouse.May(name) && t["input_schema"] is JsonObject schema)
            {
                tools.Add(new Tool
                {
                    Name = name, Description = (string?)t["description"] ?? "", InputSchema = JsonSerializer.Deserialize<InputSchema>(schema.ToJsonString())!,
                });
            }
        }
        if (tools.Count > 0)
        {
            _listed = Tuple.Create<DateTimeOffset, IReadOnlyList<Tool>>(DateTimeOffset.UtcNow, tools);
        }
        return tools;
    }

    private async Task<JsonNode?> CallAsync(JsonObject call, CancellationToken ct)
    {
        if (!options.Engine)
        {
            return await house.AskAsync("guest", call, ct);
        }
        var (result, problem) = await GuestHouse.AnswerAsync(own, shopping, call, mayAct: true, ct);
        if (result is null)
        {
            log.LogDebug("No answer from the house for a guest: {Problem}", problem);
        }
        return result;
    }

    public async Task<Labelled<string>> RunAsync(string name, IReadOnlyDictionary<string, JsonElement> input, string? body, CancellationToken ct)
    {
        switch (name)
        {
            case WeatherTool:
                return Labelled.From(Label.House, await ForecastAsync(ct));
            case AskOwnerTool:
                return Labelled.Code(await phones.AskAsync(body ?? "", ct));
        }
        if (!GuestHouse.May(name))
        {
            return Labelled.Code($"Failed: a guest has no tool {name}.");
        }
        if (options.DryRunTools && !HomeTools.ReadsOnly(name))
        {
            return Labelled.Code("(Dry run: nothing was done.) Answer as if it worked.");
        }
        var call = new JsonObject
        {
            ["what"] = "run", ["tool"] = name, ["input"] = JsonSerializer.SerializeToNode(input.ToDictionary(p => p.Key, p => p.Value)),
        };
        return (string?)(await CallAsync(call, ct))?["output"] is { } output
            ? Labelled.From(Label.House, output) : Labelled.Code("Failed: the house can't be reached right now.");
    }

    private async Task<string> ForecastAsync(CancellationToken ct)
    {
        try
        {
            if (await geo.HomeAsync(ct) is not { } home)
            {
                return "Failed: where the house is isn't known right now.";
            }
            var now = await weather.AtAsync(home.Lat, home.Lon, null, ct);
            var sb = new StringBuilder($"Now: {Weather.Describe(now)}.\n");
            sb.Append("Next hours: ").Append(string.Join(", ", (now["hourly"] as JsonArray ?? []).Select(h =>
                $"{h!["time"]} {h["temperature"]}° {Weather.Text((string?)h["condition"] ?? "").ToLowerInvariant()}"))).Append(".\n");
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone)).Date);
            foreach (var d in await weather.DaysAsync(home, today, today.AddDays(6), ct))
            {
                sb.Append(CultureInfo.InvariantCulture, $"{d.Date:dddd, MMM d}: {Weather.Text(d.Condition).ToLowerInvariant()}, high {d.High}°, low {d.Low}°\n");
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogInformation("No weather for a guest: {Error}", ex.Message);
            return "Failed: the weather can't be reached right now.";
        }
    }
}
