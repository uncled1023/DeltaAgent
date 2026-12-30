using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;

namespace Delta.Agent;

public sealed record ModelChoice(string Provider, string Model, string Label);

/// <summary>
/// Which model Delta thinks with, switchable at runtime from the app and
/// persisted in model.json in the data directory. Claude models go to the
/// Anthropic API (Max plan credit); "ollama" models run on the home server's
/// GPU, through the same Messages API (Ollama implements it at /v1/messages).
/// </summary>
public sealed class ModelSelection
{
    public static readonly ModelChoice[] ClaudeModels =
    [
        new("anthropic", "claude-haiku-5-5", "Claude Haiku 5.5 (fast)"),
        new("anthropic", "claude-sonnet-5-5", "Claude Sonnet 5.5"),
        new("anthropic", "claude-opus-5-5", "Claude Opus 5.5 (strongest, slowest)"),
    ];

    /// <summary>A Claude model's name as people know it.</summary>
    public static string LabelOf(string model) => ClaudeModels.FirstOrDefault(m => m.Model == model)?.Label ?? model;

    private readonly DeltaOptions _options;
    private readonly IHttpClientFactory _http;
    private readonly string _file;
    private readonly Secrets _secrets;
    private (string Key, FoundryAccess? Foundry, ClaudeCodeFoundry? Now, AnthropicClient Client)? _anthropic;
    private readonly Lazy<AnthropicClient> _ollama;
    private readonly Lock _gate = new();
    private ModelChoice _current;

    public ModelSelection(DeltaOptions options, Secrets secrets, IHttpClientFactory http, ILogger<ModelSelection> log)
    {
        _options = options;
        _http = http;
        _file = options.DataPath("model.json");
        _secrets = secrets;
        // The API key is ignored by Ollama.
        _ollama = new(() => new AnthropicClient { ApiKey = "ollama", BaseUrl = options.OllamaUrl.TrimEnd('/') });

        _current = options.UseOllama
            ? new ModelChoice("ollama", options.OllamaModel, LocalLabel(options.OllamaModel))
            : ClaudeModels.FirstOrDefault(m => m.Model == options.Model) ?? new ModelChoice("anthropic", options.Model, options.Model);
        try
        {
            if (File.Exists(_file) && JsonNode.Parse(File.ReadAllText(_file)) is { } saved
                && (string?)saved["provider"] is { } provider && (string?)saved["model"] is { } model)
            {
                _current = Describe(provider, model);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Couldn't read {File}; using the configured model.", _file);
        }
    }

    public ModelChoice Current
    {
        get { lock (_gate) { return _current; } }
    }

    public bool IsLocal => Current.Provider == "ollama";

    /// <summary>The client for the current provider.</summary>
    public AnthropicClient Client => IsLocal ? _ollama.Value : Claude();

    /// <summary>The Claude client regardless of the current selection (e.g. for email triage configured to use Claude).</summary>
    public AnthropicClient ClaudeClient => Claude();

    /// <summary>A client for its Claude account as it is now (made again when the key changes): its Anthropic key, or a company's Foundry.</summary>
    private AnthropicClient Claude()
    {
        // Here, since every call on the install's key gets its client here: nothing can be left out of the limit.
        if (DailyLimit.Reached(_options))
        {
            throw new DailyLimitException();
        }
        var foundry = _options.Foundry;
        var key = (foundry is null ? _secrets.AnthropicApiKey : foundry.Account || foundry.ClaudeCode ? "" : _options.ReadSecret(FoundryAccess.KeySecret))
            ?? throw new InvalidOperationException("Delta has no model key yet: add it on the website, Settings → Delta → Delta's model.");
        // Set up as this computer's Claude Code is: made again when its settings change.
        var now = foundry is { ClaudeCode: true } ? ClaudeCodeFoundry.Read().Found : null;
        lock (_gate)
        {
            if (_anthropic is not { } made || made.Key != key || made.Foundry != foundry || made.Now != now)
            {
                _anthropic = made = (key, foundry, now, foundry is null ? new AnthropicClient { ApiKey = key } : ClaudeAccess.Foundry(foundry, key));
            }
            return made.Client;
        }
    }

    /// <summary>
    /// Model for background jobs (topic checks, packaging): Haiku when on Claude;
    /// the same local model when local (so the 6 GB GPU doesn't swap models).
    /// </summary>
    public string BackgroundModel => IsLocal ? Current.Model : _options.BackgroundModel;

    /// <summary>Claude models plus the chat models installed in Ollama (if it's reachable).</summary>
    public async Task<List<ModelChoice>> AvailableAsync(CancellationToken ct)
    {
        var list = new List<ModelChoice>(ClaudeModels);
        try
        {
            using var response = await _http.CreateClient("ollama").GetAsync("api/tags", ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            list.AddRange(doc.RootElement.GetProperty("models").EnumerateArray()
                .Select(m => m.GetProperty("name").GetString() ?? "")
                .Where(n => n.Length > 0 && !n.Contains("embed", StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n)
                .Select(n => new ModelChoice("ollama", n, LocalLabel(n))));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Ollama down: only Claude models are offered.
        }
        return list;
    }

    public async Task<ModelChoice?> SetAsync(string provider, string model, CancellationToken ct)
    {
        var choice = (await AvailableAsync(ct)).FirstOrDefault(m => m.Provider == provider && m.Model == model);
        if (choice is null)
        {
            return null;
        }
        lock (_gate)
        {
            Save(choice);
        }
        return choice;
    }

    /// <summary>What this is called in the change log (<see cref="ChangeLog"/>).</summary>
    public const string LogKind = "chatModel";

    /// <summary>The current choice, as saved.</summary>
    public JsonObject Raw() => Raw(Current);

    private static JsonObject Raw(ModelChoice choice) => new() { ["provider"] = choice.Provider, ["model"] = choice.Model };

    /// <summary>Puts an earlier choice back (from the change log).</summary>
    public void Restore(JsonObject values)
    {
        lock (_gate)
        {
            Save(Describe((string?)values["provider"] ?? _current.Provider, (string?)values["model"] ?? _current.Model));
        }
    }

    private void Save(ModelChoice choice)
    {
        var before = Raw(_current);
        _current = choice;
        File.WriteAllText(_file, Raw(choice).ToJsonString());
        ChangeLog.Record(_options, LogKind, "chat", "Delta's model", before, Raw(choice));
    }

    private static ModelChoice Describe(string provider, string model) => provider == "ollama"
        ? new ModelChoice("ollama", model, LocalLabel(model))
        : ClaudeModels.FirstOrDefault(m => m.Model == model) ?? new ModelChoice("anthropic", model, model);

    private static string LocalLabel(string model) => $"Local: {model}";
}
