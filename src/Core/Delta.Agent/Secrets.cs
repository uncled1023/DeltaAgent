namespace Delta.Agent;

/// <summary>
/// Secrets are read from files in the data directory (ACL'd to SYSTEM and
/// Administrators), never from appsettings or the environment, and never logged.
/// </summary>
public sealed class Secrets
{
    private readonly DeltaOptions _options;

    public Secrets(DeltaOptions options) => _options = options;

    /// <summary>
    /// Delta's model key, or null before it has one: a new Delta starts without it, and the setup guide (or Settings →
    /// Delta) saves it. Read when used, so a saved key works without a restart.
    /// </summary>
    public string? AnthropicApiKey => _options.ReadSecret(_options.AnthropicKeyFile);

    public bool HasAnthropicKey => AnthropicApiKey is not null;

    /// <summary>Saves Delta's own model key (typed by the user on the website), in Delta's folder beside its other secrets.</summary>
    public void SetAnthropicKey(string key)
    {
        var path = _options.DataPath(_options.AnthropicKeyFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, key.Trim());
    }

    /// <summary>
    /// The Home Assistant token, or null when there isn't one: Home Assistant is a connection Delta uses when it has it, not
    /// something it needs to start. Read when used, so adding the file works without a restart.
    /// </summary>
    public string? HomeAssistantToken => _options.ReadSecret(_options.HomeAssistantTokenFile);

    /// <summary>Where the Home Assistant token goes (for saying so when it's missing).</summary>
    public string HomeAssistantTokenPath => _options.SecretWhere(_options.HomeAssistantTokenFile);
}
