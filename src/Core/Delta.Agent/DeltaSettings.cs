using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>
/// What the user set on the Settings pages for Delta itself (docs/orchestrator.md, "Settings, as pages"): budgets, the caps and
/// quiet hours, the embedding model, which checks across workspaces run, and how much each workspace may interrupt. Kept in
/// <c>settings.json</c> in Delta's folder; each value set replaces appsettings', in the options every service reads, so a
/// change takes effect at once.
/// </summary>
public sealed class DeltaSettings
{
    public const string FileName = "settings.json";

    /// <summary>What these are called in the change log (<see cref="ChangeLog"/>).</summary>
    public const string LogKind = "settings";

    /// <summary>How much a workspace may interrupt: as it asks, at most a nudge (through the caps), or quietly.</summary>
    public static readonly string[] AttentionLevels = ["interrupt", "nudge", "quiet"];

    /// <summary>Who Delta is for, as whoever runs the install said in the set up guide: only them, or a household.</summary>
    public const string Solo = "solo", Household = "household";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly DeltaOptions _options;
    private readonly Lock _gate = new();

    public DeltaSettings(DeltaOptions options)
    {
        _options = options;
        Apply(options);
    }

    /// <summary>What's saved, as set (unset ones are null: appsettings' value stands).</summary>
    public sealed record Saved
    {
        [JsonPropertyName("dailyTokenBudget")] public long? DailyTokenBudget { get; init; }
        [JsonPropertyName("guestDailyTokenBudget")] public long? GuestDailyTokenBudget { get; init; }
        [JsonPropertyName("backgroundDailyTokenBudget")] public long? BackgroundDailyTokenBudget { get; init; }
        [JsonPropertyName("dailyNudgeBudget")] public int? DailyNudgeBudget { get; init; }
        [JsonPropertyName("quietStart")] public string? QuietStart { get; init; }
        [JsonPropertyName("quietEnd")] public string? QuietEnd { get; init; }
        [JsonPropertyName("embeddingModel")] public string? EmbeddingModel { get; init; }
        /// <summary>Insight kinds by name (<see cref="EnumText.Parse"/> reads older spellings too).</summary>
        [JsonPropertyName("checksOff")] public List<string>? ChecksOff { get; init; }
        [JsonPropertyName("onlyMeHome")] public bool? OnlyMeHome { get; init; }
        [JsonPropertyName("guestsOver")] public bool? GuestsOver { get; init; }
        [JsonPropertyName("guestsSaid")] public DateTimeOffset? GuestsSaid { get; init; }
        [JsonPropertyName("myBodies")] public Dictionary<string, string>? MyBodies { get; init; }
        [JsonPropertyName("attention")] public Dictionary<string, string>? Attention { get; init; }
        [JsonPropertyName("houseWorkspace")] public string? HouseWorkspace { get; init; }
        /// <summary><see cref="Solo"/> or <see cref="DeltaSettings.Household"/>; null until it's said.</summary>
        [JsonPropertyName("usedBy")] public string? UsedBy { get; init; }
    }

    public static Saved Read(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, FileName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), Json) ?? new() : new();
        }
        catch (JsonException)
        {
            return new();  // a broken file: appsettings' values, and the next save writes it whole again
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DeltaOptions, Saved> Unset = [];

    /// <summary>The saved values over appsettings'.</summary>
    public static void Apply(DeltaOptions options)
    {
        var s = Read(options.DataDirectory);
        // As they were before any was set: one that's unset again (put back from the change log) is appsettings' at once.
        var unset = Unset.GetValue(options, o => new Saved
        {
            DailyTokenBudget = o.DailyTokenBudget, GuestDailyTokenBudget = o.GuestDailyTokenBudget, BackgroundDailyTokenBudget = o.BackgroundDailyTokenBudget,
            DailyNudgeBudget = o.DailyNudgeBudget, QuietStart = o.QuietStart, QuietEnd = o.QuietEnd, EmbeddingModel = o.EmbeddingModel, OnlyMeHome = o.OnlyMeHome,
            HouseWorkspace = o.HouseWorkspace,
        });
        options.DailyTokenBudget = (s.DailyTokenBudget ?? unset.DailyTokenBudget)!.Value;
        options.GuestDailyTokenBudget = (s.GuestDailyTokenBudget ?? unset.GuestDailyTokenBudget)!.Value;
        options.BackgroundDailyTokenBudget = (s.BackgroundDailyTokenBudget ?? unset.BackgroundDailyTokenBudget)!.Value;
        options.DailyNudgeBudget = (s.DailyNudgeBudget ?? unset.DailyNudgeBudget)!.Value;
        options.QuietStart = (s.QuietStart ?? unset.QuietStart)!;
        options.QuietEnd = (s.QuietEnd ?? unset.QuietEnd)!;
        options.EmbeddingModel = (s.EmbeddingModel ?? unset.EmbeddingModel)!;
        options.OnlyMeHome = (s.OnlyMeHome ?? unset.OnlyMeHome)!.Value;
        options.GuestsOver = s.GuestsOver ?? false;
        options.GuestsSaid = s.GuestsSaid;
        options.HouseWorkspace = s.HouseWorkspace ?? unset.HouseWorkspace;
        options.MyBodies = new Dictionary<string, string>(s.MyBodies ?? [], StringComparer.Ordinal);
        options.JoiningChecksOff = [.. (s.ChecksOff ?? []).Select(EnumText.Parse<InsightKind>).OfType<InsightKind>()];
        options.WorkspaceAttention = new Dictionary<string, string>(s.Attention ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Who Delta is for. An install that already has a house of its own is a household's, said or not; null: not said yet.</summary>
    public string? UsedBy => _options.HasHouse ? Household : Read(_options.DataDirectory).UsedBy;

    /// <summary>What the Delta page shows: each value as it stands now.</summary>
    public JsonObject Current() => new()
    {
        // Set by whoever runs this server, and not changed here.
        ["dailyLimit"] = DailyLimit.Of(_options),
        ["usedToday"] = _options.RunsInstall ? null : DailyLimit.UsedToday(_options),
        ["dailyTokenBudget"] = _options.DailyTokenBudget,
        ["guestDailyTokenBudget"] = _options.GuestDailyTokenBudget,
        ["backgroundDailyTokenBudget"] = _options.BackgroundDailyTokenBudget,
        ["dailyNudgeBudget"] = _options.DailyNudgeBudget,
        ["quietStart"] = _options.QuietStart,
        ["quietEnd"] = _options.QuietEnd,
        ["embeddingModel"] = _options.EmbeddingModel,
        ["onlyMeHome"] = _options.OnlyMeHome,
        ["guestsOver"] = _options.GuestsOver,
        ["defaultWorkspace"] = _options.DefaultWorkspace,
        ["houseWorkspace"] = _options.House,
        ["usedBy"] = UsedBy,
        ["checks"] = new JsonArray([.. Watchtower.JoiningKinds.OrderBy(k => k.Name(), StringComparer.Ordinal).Select(k => (JsonNode)new JsonObject
        {
            ["kind"] = k.Name(), ["title"] = Watchtower.JoiningTitle(k), ["on"] = !_options.JoiningChecksOff.Contains(k),
        })]),
        ["attention"] = new JsonObject(_options.WorkspaceAttention.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value))),
    };

    /// <summary>A change from the page: the fields it names, checked; the rest as they were. Null when it's fine, else why not.</summary>
    public string? Change(JsonObject change)
    {
        lock (_gate)
        {
            var s = Read(_options.DataDirectory);
            long? Tokens(string name, long? was) => change.ContainsKey(name) ? Whole(change[name]) is { } v and >= 0 ? v : throw new ArgumentException($"{name} must be 0 or more") : was;
            string? Time(string name, string? was) => change.ContainsKey(name)
                ? TimeOnly.TryParse((string?)change[name], System.Globalization.CultureInfo.InvariantCulture, out var t) ? t.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                    : throw new ArgumentException($"{name} must be a time like 21:30")
                : was;
            try
            {
                s = s with
                {
                    DailyTokenBudget = Tokens("dailyTokenBudget", s.DailyTokenBudget),
                    GuestDailyTokenBudget = Tokens("guestDailyTokenBudget", s.GuestDailyTokenBudget),
                    BackgroundDailyTokenBudget = Tokens("backgroundDailyTokenBudget", s.BackgroundDailyTokenBudget),
                    DailyNudgeBudget = change.ContainsKey("dailyNudgeBudget")
                        ? Whole(change["dailyNudgeBudget"]) is { } n and >= 0 and <= 20 ? (int)n : throw new ArgumentException("dailyNudgeBudget must be 0 to 20")
                        : s.DailyNudgeBudget,
                    QuietStart = Time("quietStart", s.QuietStart),
                    QuietEnd = Time("quietEnd", s.QuietEnd),
                    EmbeddingModel = change.ContainsKey("embeddingModel")
                        ? (string?)change["embeddingModel"] is { Length: > 0 and <= 100 } m && m.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '/')
                            ? m : throw new ArgumentException("embeddingModel must be an Ollama model's name")
                        : s.EmbeddingModel,
                    OnlyMeHome = change.ContainsKey("onlyMeHome") ? (bool?)change["onlyMeHome"] : s.OnlyMeHome,
                    GuestsOver = change.ContainsKey("guestsOver") ? (bool?)change["guestsOver"] : s.GuestsOver,
                    GuestsSaid = change.ContainsKey("guestsOver") ? DateTimeOffset.UtcNow : s.GuestsSaid,
                    ChecksOff = change["checksOff"] is JsonArray off
                        ? [.. off.Select(k => EnumText.Parse<InsightKind>((string?)k)).OfType<InsightKind>().Where(Watchtower.JoiningKinds.Contains)
                            .Distinct().Select(k => k.Name())]
                        : s.ChecksOff,
                    // The default's name says so too: the house isn't apart from it (kept, so it overrides appsettings').
                    HouseWorkspace = change.ContainsKey("houseWorkspace")
                        ? (string?)change["houseWorkspace"] is not { Length: > 0 } house ? _options.DefaultWorkspace
                            : Delta.Workspaces.WorkspaceHub.NamePattern().IsMatch(house) ? house : throw new ArgumentException("houseWorkspace must be a workspace's name")
                        : s.HouseWorkspace,
                    UsedBy = change.ContainsKey("usedBy")
                        ? (string?)change["usedBy"] is Solo or Household ? (string?)change["usedBy"] : throw new ArgumentException($"usedBy must be {Solo} or {Household}")
                        : s.UsedBy,
                    Attention = change["attention"] is JsonObject levels ? Merge(s.Attention, levels) : s.Attention,
                };
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
            {
                return ex is ArgumentException ? ex.Message : $"Couldn't read that: {ex.Message}";
            }
            Save(s);
            return null;
        }
    }

    /// <summary>Someone else who shares the house said whether guests are over: it counts here too when it was said later.</summary>
    public void HeardOfGuests(bool over, DateTimeOffset said)
    {
        lock (_gate)
        {
            var s = Read(_options.DataDirectory);
            if (s.GuestsSaid is null || said > s.GuestsSaid)
            {
                Save(s with { GuestsOver = over, GuestsSaid = said });
            }
        }
    }

    /// <summary>A shared body is always yours from now on (<paramref name="name"/>: what it's called), or, null, no more.</summary>
    public void SetMyBody(string key, string? name)
    {
        lock (_gate)
        {
            var s = Read(_options.DataDirectory);
            var mine = new Dictionary<string, string>(s.MyBodies ?? [], StringComparer.Ordinal);
            if (name is null)
            {
                mine.Remove(key);
            }
            else
            {
                mine[key] = name;
            }
            Save(s with { MyBodies = mine });
        }
    }

    private void Save(Saved s)
    {
        var before = Raw();
        File.WriteAllText(Path.Combine(_options.DataDirectory, FileName), JsonSerializer.Serialize(s, Json));
        Apply(_options);
        ChangeLog.Record(_options, LogKind, "delta", "Delta's settings", before, Raw());
    }

    /// <summary>What's saved, as its JSON: only what was set.</summary>
    public JsonObject Raw() => JsonSerializer.SerializeToNode(Read(_options.DataDirectory), Json) as JsonObject ?? [];

    /// <summary>Puts saved values back as they were (from the change log): null for one that wasn't set.</summary>
    public void Restore(JsonObject values)
    {
        lock (_gate)
        {
            var now = Raw();
            foreach (var (name, value) in values)
            {
                now[name] = value?.DeepClone();
            }
            if (values.ContainsKey("guestsOver"))
            {
                now["guestsSaid"] = DateTimeOffset.UtcNow;  // putting it back is saying it anew: for the others at home too
            }
            Save(now.Deserialize<Saved>(Json) ?? new());
        }
    }

    /// <summary>A whole number, however the JSON holds it; null when it isn't one.</summary>
    private static long? Whole(JsonNode? node) =>
        node is not null && long.TryParse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;

    private static Dictionary<string, string> Merge(Dictionary<string, string>? was, JsonObject levels)
    {
        var merged = new Dictionary<string, string>(was ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in levels)
        {
            if ((string?)value is not { } level || level == "interrupt")
            {
                merged.Remove(name);  // as it asks: the default
            }
            else if (AttentionLevels.Contains(level))
            {
                merged[name] = level;
            }
            else
            {
                throw new ArgumentException($"attention must be one of {string.Join(", ", AttentionLevels)}");
            }
        }
        return merged;
    }
}
