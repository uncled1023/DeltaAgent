using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>Someone Home Assistant tracks, and whether they're home (null: it can't say).</summary>
public sealed record HomePerson(string Name, bool? Home);

/// <summary>Whether you're the only one home, and why (said on the Devices page).</summary>
public sealed record HomeAlone(bool Alone, string Why);

/// <summary>
/// Whether you're the only one home (docs/presence.md, "Who's asking"), from Home Assistant's people. Only when it's sure:
/// it knows you're home, and knows of everyone else it tracks that they aren't. Anything it can't say counts as not alone.
/// A visitor it doesn't track can't be seen: that's what "guests are over" is for (<see cref="DeltaOptions.GuestsOver"/>).
/// </summary>
public sealed class AtHome(Home house, DeltaOptions options, ILogger<AtHome> log, TimeProvider? time = null)
{
    /// <summary>How long an answer is used: someone coming home counts within this (and what Home Assistant itself takes to notice).</summary>
    public static readonly TimeSpan GoodFor = TimeSpan.FromSeconds(20);

    /// <summary>A question waits at most this long for it; then it's a guest's.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private volatile Tuple<DateTimeOffset, HomeAlone>? _last;

    public async Task<HomeAlone> NowAsync(CancellationToken ct)
    {
        if (_last is { } last && _time.GetUtcNow() - last.Item1 < GoodFor)
        {
            return last.Item2;
        }
        IReadOnlyList<HomePerson>? people = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Wait);
            people = await house.PeopleAsync(limit.Token).WaitAsync(Wait, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TimeoutException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            log.LogInformation("Who's home can't be told: {Error}", ex.Message);
        }
        var now = people is null ? new HomeAlone(false, "Home Assistant can't be reached, so Delta can't tell who's home.")
            : Judge(people, [options.You.Name, options.You.FullName, .. options.You.Nicknames]);
        _last = Tuple.Create(_time.GetUtcNow(), now);
        return now;
    }

    /// <param name="names">What you're called.</param>
    public static HomeAlone Judge(IReadOnlyList<HomePerson> people, IReadOnlyList<string> names)
    {
        var you = people.Where(p => names.Any(n => n.Length > 0 && n.Equals(p.Name.Trim(), StringComparison.OrdinalIgnoreCase))).ToList();
        if (you.Count != 1)
        {
            return new HomeAlone(false, you.Count == 0 ? "Nobody in Home Assistant goes by your name, so Delta can't tell which one is you."
                : "More than one person in Home Assistant goes by your name, so Delta can't tell which one is you.");
        }
        if (you[0].Home != true)
        {
            return new HomeAlone(false, you[0].Home is null ? "Home Assistant can't tell whether you're home." : "You aren't home.");
        }
        var others = people.Where(p => p != you[0]).ToList();
        if (others.Where(p => p.Home == true).Select(p => p.Name).ToList() is { Count: > 0 } here)
        {
            return new HomeAlone(false, $"{string.Join(" and ", here)} {(here.Count == 1 ? "is" : "are")} home too.");
        }
        return others.Where(p => p.Home is null).Select(p => p.Name).ToList() is { Count: > 0 } unsure
            ? new HomeAlone(false, $"Home Assistant can't tell whether {string.Join(" or ", unsure)} {(unsure.Count == 1 ? "is" : "are")} home.")
            : new HomeAlone(true, others.Count == 0 ? "You're home, and Home Assistant tracks nobody else." : "Only you are home.");
    }

    /// <summary>The people in Home Assistant's states, as the <c>home</c> call sends them.</summary>
    public static JsonArray FromStates(JsonArray states) => new([.. states
        .Where(s => ((string?)s?["entity_id"])?.StartsWith("person.", StringComparison.Ordinal) == true)
        .Select(s => (JsonNode)new JsonObject
        {
            ["name"] = (string?)s!["attributes"]?["friendly_name"] ?? ((string)s["entity_id"]!)["person.".Length..],
            ["home"] = (string?)s["state"] switch { "home" => true, null or "" or "unknown" or "unavailable" => null, _ => (JsonNode?)false },
        })]);
}
