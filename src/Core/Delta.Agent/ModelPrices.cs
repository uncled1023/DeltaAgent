using System.Text.Json;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>What runs a model: Claude (Anthropic, or a company's Foundry), or Ollama on the user's own machine.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<ModelEngine>))]
public enum ModelEngine
{
    Claude,
    Ollama,
}

/// <summary>How hard a call told its model to think.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<CallEffort>))]
public enum CallEffort
{
    /// <summary>Counted before efforts were.</summary>
    Unknown,

    /// <summary>A local model: it has none.</summary>
    None,

    /// <summary>The call didn't say, so the model used its own default.</summary>
    Default,

    Low,
    Medium,
    High,
}

/// <summary>One call to a model, as it's counted (<see cref="Store.AddUsage"/>).</summary>
/// <param name="Job">What it was for (<see cref="Store.Jobs"/>).</param>
public sealed record ModelCall(string Job, ModelEngine Engine, string Model, CallEffort Effort, long Input, long Output, long CacheRead, long CacheWrite,
    long Searches, long ElapsedMs)
{
    /// <summary>What it cost, in billionths of a dollar; null when its model has no known price.</summary>
    public long? Cost => ModelPrices.Of(Engine, Model, Input, Output, CacheRead, CacheWrite, Searches);

    public static ModelCall Claude(string job, string model, CallEffort effort, Anthropic.Models.Messages.Usage usage, long elapsedMs) =>
        new(job, ModelEngine.Claude, model, effort, usage.InputTokens, usage.OutputTokens, usage.CacheReadInputTokens ?? 0,
            usage.CacheCreationInputTokens ?? 0, usage.ServerToolUse?.WebSearchRequests ?? 0, elapsedMs);

    public static ModelCall Local(string job, string model, long input, long output, long elapsedMs) =>
        new(job, ModelEngine.Ollama, model, CallEffort.None, input, output, 0, 0, 0, elapsedMs);

    /// <summary>A call to Ollama's own API, from what it answered.</summary>
    public static ModelCall Ollama(string job, string model, JsonElement answer, long elapsedMs)
    {
        long Count(string name) => answer.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
        return Local(job, model, Count("prompt_eval_count"), Count("eval_count"), elapsedMs);
    }

    /// <summary>An effort as the settings and the routes say it; anything else isn't sent, so the model's default is used.</summary>
    public static CallEffort EffortOf(string? effort) => effort?.ToLowerInvariant() switch
    {
        "low" => CallEffort.Low,
        "medium" => CallEffort.Medium,
        "high" => CallEffort.High,
        _ => CallEffort.Default,
    };
}

/// <summary>
/// Anthropic's list prices (https://platform.claude.com/docs/en/about-claude/pricing, read 2026-12-22), the same on Foundry. A
/// local model costs nothing. A new Claude model needs a line here: until it has one its cost is unknown, never zero.
/// </summary>
public static partial class ModelPrices
{
    /// <summary>Dollars for a million tokens, as the price list has them.</summary>
    /// <param name="LongFrom">Prompts over this many tokens cost <paramref name="LongTimes"/> as much, on every token of the call.</param>
    private sealed record Price(decimal Input, decimal Output, decimal CacheRead, long LongFrom = long.MaxValue, int LongTimes = 1);

    private static readonly Dictionary<string, Price> Prices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-fable-5-2"] = new(8, 40, 0.20m),
        ["claude-mythos-5-2"] = new(8, 40, 0.20m),
        ["claude-fable-5-1"] = new(10, 50, 0.25m),
        ["claude-mythos-5-1"] = new(10, 50, 0.25m),
        ["claude-fable-5"] = new(10, 50, 1),
        ["claude-mythos-5"] = new(10, 50, 1),
        ["claude-opus-5-6"] = new(4, 20, 0.20m),
        ["claude-opus-5-5"] = new(4, 20, 0.20m),
        ["claude-opus-5"] = new(5, 25, 0.50m),
        ["claude-opus-4-8"] = new(5, 25, 0.50m),
        ["claude-opus-4-7"] = new(5, 25, 0.50m),
        ["claude-opus-4-6"] = new(5, 25, 0.50m),
        ["claude-opus-4-5"] = new(5, 25, 0.50m),
        ["claude-opus-4-1"] = new(15, 75, 1.50m),
        ["claude-opus-4"] = new(15, 75, 1.50m),
        ["claude-sonnet-5-6"] = new(2, 10, 0.10m),
        ["claude-sonnet-5-5"] = new(2, 10, 0.10m),
        ["claude-sonnet-5"] = new(2, 10, 0.20m),
        ["claude-sonnet-4-6"] = new(3, 15, 0.30m),
        ["claude-sonnet-4-5"] = new(3, 15, 0.30m),
        ["claude-sonnet-4"] = new(3, 15, 0.30m),
        ["claude-haiku-5-5"] = new(0.10m, 0.50m, 0.01m, LongFrom: 100_000, LongTimes: 5),
        ["claude-haiku-4-5"] = new(1, 5, 0.10m),
    };

    /// <summary>A 5-minute cache write (the only kind Delta makes) costs this much of the input price.</summary>
    private const decimal CacheWrite = 1.25m;

    /// <summary>$10 for a thousand web searches, in billionths of a dollar each.</summary>
    private const long Search = 10_000_000;

    /// <summary>
    /// What a call cost, in billionths of a dollar; null for a Claude model with no known price. For several calls together it's
    /// the least they cost: which had a long prompt isn't known, so none is taken to.
    /// </summary>
    public static long? Of(ModelEngine engine, string model, long input, long output, long cacheRead, long cacheWrite, long searches, bool together = false)
    {
        if (engine != ModelEngine.Claude || input + output + cacheRead + cacheWrite + searches == 0)
        {
            return 0;
        }
        if (!Prices.TryGetValue(Dated().Replace(model, ""), out var p))
        {
            return null;
        }
        var times = !together && input + cacheRead + cacheWrite > p.LongFrom ? p.LongTimes : 1;
        // Dollars a million tokens is thousands of billionths a token.
        return (long)Math.Round((input * p.Input + output * p.Output + cacheRead * p.CacheRead + cacheWrite * p.Input * CacheWrite) * times * 1000)
            + searches * Search;
    }

    /// <summary>A model named with its release date is priced as the model.</summary>
    [GeneratedRegex(@"-20\d{6}$")]
    private static partial Regex Dated();
}
