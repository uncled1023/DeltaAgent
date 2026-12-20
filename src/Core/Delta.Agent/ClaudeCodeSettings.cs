using System.Text.Json;
using Azure.Core;
using Microsoft.Win32;

namespace Delta.Agent;

/// <summary>Where Claude Code's settings are on a computer: its environment, and its settings files. Tests point it elsewhere.</summary>
/// <param name="Environment">A variable's value as Windows has it now (null: not set).</param>
/// <param name="UserFolder">Claude Code's own folder (CLAUDE_CONFIG_DIR, else %USERPROFILE%\.claude).</param>
/// <param name="ManagedFolder">Where a company puts managed-settings.json (C:\Program Files\ClaudeCode).</param>
/// <param name="Policies">Managed settings kept in the registry (Policies\ClaudeCode, Settings), lowest first.</param>
public sealed record ClaudeCodeSources(Func<string, string?> Environment, string UserFolder, string ManagedFolder, IReadOnlyList<string> Policies)
{
    /// <summary>This computer's, for whoever runs it.</summary>
    public static ClaudeCodeSources ThisComputer()
    {
        static string? Now(string name)
        {
            // As Windows has it now, not as it was when this process started: a value set since (setx, the System dialog) counts.
            if (OperatingSystem.IsWindows())
            {
                using var user = Registry.CurrentUser.OpenSubKey("Environment");
                using var machine = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
                if ((user?.GetValue(name) ?? machine?.GetValue(name)) is string set)
                {
                    return set;
                }
            }
            return System.Environment.GetEnvironmentVariable(name);
        }
        var home = Now("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir ? dir
            : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".claude");
        var policies = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var key = root.OpenSubKey(@"SOFTWARE\Policies\ClaudeCode");
                if (key?.GetValue("Settings") is string json)
                {
                    policies.Add(json);
                }
            }
        }
        return new(Now, home, Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "ClaudeCode"), policies);
    }
}

/// <summary>
/// Claude Code's Microsoft Foundry settings on this computer, read the way Claude Code reads them: Windows' environment, then the
/// env block of its own settings.json, then a company's managed settings (each over the one before; an empty value unsets one).
/// Read again each time a client is made, so a change there needs nothing done here.
/// </summary>
/// <param name="Resource">The Foundry resource's name.</param>
/// <param name="Key">Its API key (ANTHROPIC_FOUNDRY_API_KEY); null when it signs in some other way.</param>
/// <param name="Token">It signs in with a token another program puts there (ANTHROPIC_FOUNDRY_AUTH_TOKEN), else the Azure account.</param>
/// <param name="Haiku">What a model is deployed as (ANTHROPIC_DEFAULT_*_MODEL); null: not said.</param>
public sealed record ClaudeCodeFoundry(string Resource, string? Key, bool Token, string? Haiku, string? Sonnet, string? Opus)
{
    private const string UseFoundry = "CLAUDE_CODE_USE_FOUNDRY", ResourceName = "ANTHROPIC_FOUNDRY_RESOURCE", BaseUrl = "ANTHROPIC_FOUNDRY_BASE_URL",
        ApiKey = "ANTHROPIC_FOUNDRY_API_KEY", AuthToken = "ANTHROPIC_FOUNDRY_AUTH_TOKEN", SkipAuth = "CLAUDE_CODE_SKIP_FOUNDRY_AUTH",
        HaikuModel = "ANTHROPIC_DEFAULT_HAIKU_MODEL", SonnetModel = "ANTHROPIC_DEFAULT_SONNET_MODEL", OpusModel = "ANTHROPIC_DEFAULT_OPUS_MODEL";

    private static readonly string[] Names = [UseFoundry, ResourceName, BaseUrl, ApiKey, AuthToken, SkipAuth, HaikuModel, SonnetModel, OpusModel];

    /// <summary>How it signs in, for the user: never the key or token itself.</summary>
    public string SignIn => Key is not null ? "with the API key in Claude Code's settings"
        : Token ? "with the token in Claude Code's settings" : "with the Azure account signed in on its computer";

    /// <summary>What Claude Code's settings say there, or why they can't be used.</summary>
    public static (ClaudeCodeFoundry? Found, string? Problem) Read(ClaudeCodeSources? sources = null)
    {
        var values = Values(sources ?? ClaudeCodeSources.ThisComputer());
        string? Value(string name) => values.TryGetValue(name, out var v) && v.Trim() is { Length: > 0 } t ? t : null;
        string? resource;
        if (Value(ResourceName) is { } name)
        {
            resource = FoundryAccess.ResourceFrom(name);
            if (resource is null)
            {
                return (null, $"Claude Code's {ResourceName} here is {name}, which isn't a Foundry resource's name.");
            }
        }
        else if (Value(BaseUrl) is { } url)
        {
            // Only Foundry's own address: anything else is a company's gateway in front of it, which this doesn't reach yet.
            resource = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                && uri.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.TrimEnd('/') is "" or "/anthropic" ? FoundryAccess.ResourceFrom(uri.Host) : null;
            if (resource is null)
            {
                return (null, $"Claude Code here reaches Foundry through {url}, a gateway and not Foundry's own address: Delta can't use that yet.");
            }
        }
        else
        {
            return (null, Value(UseFoundry) is null
                ? "Claude Code on this computer isn't set up for Microsoft Foundry: there's no ANTHROPIC_FOUNDRY_RESOURCE in Windows or in its settings."
                : "Claude Code here is set to use Foundry, but its settings don't say which resource (ANTHROPIC_FOUNDRY_RESOURCE).");
        }
        var key = Value(ApiKey);
        var token = Value(AuthToken) is not null;
        if (key is null && !token && Value(SkipAuth) is { } skip && skip is not ("0" or "false"))
        {
            return (null, $"Claude Code here skips signing in to Azure ({SkipAuth}), for a gateway that signs in for it: Delta can't use that yet.");
        }
        // A token comes before a key, as in Claude Code.
        return (new ClaudeCodeFoundry(resource, token ? null : key, token, Value(HaikuModel), Value(SonnetModel), Value(OpusModel)), null);
    }

    /// <summary>
    /// The access to use now: what Claude Code's settings say over what was kept when it was set up (the models deployed under
    /// their own names, which Claude Code's settings don't need to say).
    /// </summary>
    public FoundryAccess Over(FoundryAccess kept) => new()
    {
        Resource = Resource, Account = Key is null, Haiku = Haiku ?? kept.Haiku, Sonnet = Sonnet ?? kept.Sonnet, Opus = Opus ?? kept.Opus,
    };

    /// <summary>The settings' values for Foundry, highest last: Windows, Claude Code's own file, then the company's.</summary>
    private static Dictionary<string, string> Values(ClaudeCodeSources sources)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Names)
        {
            if (sources.Environment(name) is { } value)
            {
                values[name] = value;
            }
        }
        Over(values, FromFile(Path.Combine(sources.UserFolder, "settings.json")));
        foreach (var policy in sources.Policies)
        {
            Over(values, policy);
        }
        Over(values, FromFile(Path.Combine(sources.ManagedFolder, "managed-settings.json")));
        var dropIns = Path.Combine(sources.ManagedFolder, "managed-settings.d");
        if (Directory.Exists(dropIns))
        {
            foreach (var file in Directory.GetFiles(dropIns, "*.json").Order(StringComparer.Ordinal))
            {
                Over(values, FromFile(file));
            }
        }
        return values;
    }

    private static string? FromFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A settings file's env block over what's there: an empty value set there unsets one from below.</summary>
    private static void Over(Dictionary<string, string> values, string? json)
    {
        if (json is null)
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("env", out var env) || env.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            foreach (var name in Names)
            {
                if (env.TryGetProperty(name, out var value))
                {
                    values[name] = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
                }
            }
        }
        catch (JsonException)
        {
            // Claude Code doesn't use a file it can't read either.
        }
    }

    /// <summary>The token in Claude Code's settings, read again each time one is needed: the program that puts it there renews it.</summary>
    public sealed class Tokens(ClaudeCodeSources? sources) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) =>
            Read(sources).Found is { Token: true } && Values(sources ?? ClaudeCodeSources.ThisComputer()).GetValueOrDefault(AuthToken) is { Length: > 0 } token
                ? new AccessToken(token.Trim(), DateTimeOffset.UtcNow.AddMinutes(1))
                : throw new Azure.Identity.CredentialUnavailableException($"Claude Code's settings here no longer have a token ({AuthToken}).");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) => new(GetToken(context, ct));
    }
}
