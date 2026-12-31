using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>What a workspace keeps in workspace.json (no secrets: those are in <see cref="WorkspaceSecrets"/>).</summary>
public sealed record WorkspaceConfig
{
    /// <summary>Delta's address (the hub), e.g. https://delta.example.com.</summary>
    [JsonPropertyName("hub")] public string? Hub { get; init; }

    /// <summary>The model the workspace's agent answers with.</summary>
    [JsonPropertyName("model")] public string Model { get; init; } = "claude-sonnet-5-5";

    /// <summary>Its Claude is a company's Microsoft Foundry (the key, if any, is in its secrets); null: its own Anthropic key.</summary>
    [JsonPropertyName("foundry")] public Delta.Agent.FoundryAccess? Foundry { get; init; }

    /// <summary>The model that cleans what goes to Delta (a separate call with no tools and no context).</summary>
    [JsonPropertyName("cleanerModel")] public string CleanerModel { get; init; } = "claude-haiku-5-5";

    /// <summary>
    /// Its local model (Ollama), if it has one: for jobs carrying what its cloud model may not see (its settings' "local in").
    /// A Sealed workspace's runs on its own machine.
    /// </summary>
    [JsonPropertyName("localModel")] public LocalModel? LocalModel { get; init; }

    /// <summary>
    /// The owner key (the user's encryption ID), pinned the first time Delta showed it, and only when it matched the owner check
    /// typed at pairing (<see cref="OwnerCheck"/>).
    /// </summary>
    [JsonPropertyName("ownerPub")] public string? OwnerPub { get; init; }

    /// <summary>
    /// The owner check from the pairing code (<see cref="SealFormat.OwnerCheck"/>), made by the user's device from the owner key
    /// it trusts: the owner key Delta shows is pinned only when it gives this check. Null when the code had none.
    /// </summary>
    [JsonPropertyName("ownerCheck")] public string? OwnerCheck { get; init; }

    /// <summary>The settings in force (the JSON text as signed), and who signed them.</summary>
    [JsonPropertyName("settings")] public string? Settings { get; init; }
    [JsonPropertyName("settingsBy")] public string? SettingsBy { get; init; }

    /// <summary>
    /// The settings the user last signed, as signed (the JSON text), with the signature and the approvals it rests on
    /// (<see cref="SealFormat.ChainOf"/>): checked again against the pinned owner key every time the settings are read, so a
    /// change made to this file afterwards isn't taken. <see cref="Settings"/> is these, or tighter ones Delta sent unsigned.
    /// </summary>
    [JsonPropertyName("signedSettings")] public string? SignedSettings { get; init; }
    [JsonPropertyName("settingsSignature")] public KeySignature? SettingsSignature { get; init; }
    [JsonPropertyName("settingsChain")] public List<DirectoryKey>? SettingsChain { get; init; }

    /// <summary>
    /// The version of the newest signed settings it took (<see cref="WorkspaceSettings.Version"/>); signed settings are taken
    /// only when newer. Null: it never took any.
    /// </summary>
    [JsonPropertyName("settingsVersion")] public long? SettingsVersion { get; init; }

    /// <summary>
    /// The others whose Deltas it connects to, when it's shared (docs/architecture/household.md): how each is reached. What
    /// each may see and do is in the signed settings (<see cref="WorkspaceSettings.Members"/>): being here alone gives nothing.
    /// </summary>
    [JsonPropertyName("members")] public List<MemberLink> Members { get; init; } = [];

    /// <summary>Connectors that wait here for one of the members to take into their own workspace (<see cref="HandOver"/>).</summary>
    [JsonPropertyName("handed")] public List<HandedOver> Handed { get; init; } = [];

    /// <summary>Where its data comes from (its own connections: <c>connect-mail</c>, <c>connect-ha</c>).</summary>
    [JsonPropertyName("connectors")] public WorkspaceConnectors Connectors { get; init; } = new();

    /// <summary>
    /// The embedding model, as Delta set it for every workspace (so search scores compare across them); null until Delta
    /// first says (this machine's default till then).
    /// </summary>
    [JsonPropertyName("embeddingModel")] public string? EmbeddingModel { get; init; }

    /// <summary>Who the user is, as Delta last said (its setup): null until Delta first says (this machine's defaults till then).</summary>
    [JsonPropertyName("you")] public Delta.Agent.You? You { get; init; }

    /// <summary>The desks it runs (specialists by name: finance, people, travel, review), on its own data; none until chosen.</summary>
    [JsonPropertyName("desks")] public List<string> Desks { get; init; } = [];

    /// <summary>Its background reading's daily token budget on its own key (Settings → Workspaces → Model); null: Delta's.</summary>
    [JsonPropertyName("budget")] public long? Budget { get; init; }
}

/// <summary>
/// A member's Delta: where it is, and whose encryption ID it must show, as <see cref="WorkspaceConfig.Hub"/>,
/// <see cref="WorkspaceConfig.OwnerPub"/> and <see cref="WorkspaceConfig.OwnerCheck"/> are for the one whose workspace it is.
/// The token is a secret (<see cref="WorkspaceSecrets.HubTokenOf"/>).
/// </summary>
public sealed record MemberLink([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("hub")] string Hub)
{
    [JsonPropertyName("ownerPub")] public string? OwnerPub { get; init; }
    [JsonPropertyName("ownerCheck")] public string? OwnerCheck { get; init; }
}

/// <summary>A local model: Ollama's address and the model's name there.</summary>
public sealed record LocalModel([property: JsonPropertyName("url")] string Url, [property: JsonPropertyName("model")] string Model)
{
    /// <summary>Whether <paramref name="url"/> is on this machine (the only place a Sealed workspace's content may be processed).</summary>
    public static bool OnThisMachine(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A workspace's own connections to its data (docs/workspaces.md). Each workspace has its own: its mailboxes, and its own Home
/// Assistant token when its calendar is in Home Assistant. Nothing here is a secret; the passwords and tokens are in
/// <see cref="WorkspaceSecrets"/> (<c>mail-&lt;name&gt;</c>, <c>ha-token</c>).
/// </summary>
public sealed record WorkspaceConnectors
{
    [JsonPropertyName("mail")] public List<MailConnector> Mail { get; init; } = [];

    /// <summary>Home Assistant's address, when this workspace reads calendars there.</summary>
    [JsonPropertyName("homeAssistant")] public string? HomeAssistantUrl { get; init; }

    /// <summary>Its calendars (Home Assistant entities, e.g. calendar.jordan_hillsidegardens_org).</summary>
    [JsonPropertyName("calendars")] public List<string> Calendars { get; init; } = [];

    /// <summary>
    /// Other people's or groups' calendars there, by whose ({ "Pat": ["calendar.pat"] }): read for planning with them, never
    /// as the user's own plans.
    /// </summary>
    [JsonPropertyName("sharedCalendars")] public Dictionary<string, List<string>> SharedCalendars { get; init; } = [];

    /// <summary>
    /// Which of its calendars (Home Assistant's, or an iCal one by <see cref="IcalConnector.Id"/>) are one person's: over what
    /// each is otherwise, which it is again when it's taken back.
    /// </summary>
    [JsonPropertyName("given")] public Dictionary<string, CalendarFor> Given { get; init; } = [];

    /// <summary><see cref="Given"/>, less what it doesn't read any more.</summary>
    [JsonIgnore] public IEnumerable<KeyValuePair<string, CalendarFor>> GivenNow => Given.Where(g => Reads(g.Key));

    /// <summary>Whether it's one of its calendars.</summary>
    public bool Reads(string calendar) => Calendars.Contains(calendar) || SharedCalendars.Values.Any(s => s.Contains(calendar)) || Birthdays.Contains(calendar)
        || Ical.Any(i => i.Id == calendar);

    /// <summary>Calendars of contacts' birthdays there.</summary>
    [JsonPropertyName("birthdays")] public List<string> Birthdays { get; init; } = [];

    /// <summary>To-do lists there it reads, adds to and checks off, by the name its model uses ({ "errands": "todo.errands" }).</summary>
    [JsonPropertyName("todoLists")] public Dictionary<string, string> TodoLists { get; init; } = [];

    /// <summary>
    /// A to-do list there that feeds its shopping list (what's added by voice or in Home Assistant's app moves onto it, then
    /// off the list there); null: none.
    /// </summary>
    [JsonPropertyName("shoppingInbox")] public string? ShoppingInbox { get; init; }

    /// <summary>The people there (<c>person.*</c>) whose coming and going it follows.</summary>
    [JsonPropertyName("people")] public List<string> People { get; init; } = [];

    /// <summary>Whether it runs the house there (what's exposed to Assist) and checks on it (batteries, doors, lights).</summary>
    [JsonPropertyName("homeControl")] public bool HomeControl { get; init; }

    /// <summary>Whether Monarch is connected (signed in from a device; its tokens are in <c>monarch.json</c> in its folder).</summary>
    [JsonPropertyName("monarch")] public bool Monarch { get; init; }

    /// <summary>The Monarch accounts it reads, by id; null: all of them.</summary>
    [JsonPropertyName("monarchAccounts")] public List<string>? MonarchAccounts { get; init; }

    /// <summary>Whether it has the message bridge on its machine (Google Messages, Messenger): it fetches their messages itself.</summary>
    [JsonPropertyName("bridge")] public bool Bridge { get; init; }

    /// <summary>The user's other addresses (mail from them is the user's own; mail to them isn't waiting on someone).</summary>
    [JsonPropertyName("ownAddresses")] public List<string> OwnAddresses { get; init; } = [];

    /// <summary>Calendars read from their secret iCal address (no Home Assistant needed), each address a secret.</summary>
    [JsonPropertyName("ical")] public List<IcalConnector> Ical { get; init; } = [];

    /// <summary>
    /// Its Google account (a company's Google Workspace), signed in read only and read live through Google's MCP servers
    /// (<see cref="GoogleWork"/>): whose it is. The client and the sign-in are secrets.
    /// </summary>
    [JsonPropertyName("google")] public string? GoogleAccount { get; init; }

    /// <summary>Direct personal Google Calendar OAuth account (read/write + managed time blocking; <see cref="Delta.Agent.GoogleCalendar"/>).</summary>
    [JsonPropertyName("googleCalendar")] public string? GoogleCalendarAccount { get; init; }

    /// <summary>Garmin Connect account (sleep, HRV, Body Battery, resting HR, stress, steps and workouts; tokens live in <c>&lt;data&gt;/garmin</c>).</summary>
    [JsonPropertyName("garmin")] public string? GarminAccount { get; init; }

    [JsonIgnore] public bool Any => Mail.Count > 0 || Calendars.Count > 0 || Ical.Count > 0 || GoogleAccount is not null || GoogleCalendarAccount is not null
        || GarminAccount is not null || SharedCalendars.Count > 0 || TodoLists.Count > 0 || People.Count > 0
        || HomeControl || Monarch || Bridge;
}

/// <summary>Whose one calendar is (<see cref="WorkspaceConnectors.Given"/>).</summary>
/// <param name="Person">A member's id; "" for whoever runs the workspace.</param>
/// <param name="Seen">Whether the others see it, as that person's calendar.</param>
public sealed record CalendarFor([property: JsonPropertyName("person")] string Person, [property: JsonPropertyName("seen")] bool Seen);

/// <summary>
/// A calendar read from its secret iCal address (Google Calendar → Settings → the calendar → Integrate calendar → Secret
/// address in iCal format). Read only. The address is its secret <c>ical-&lt;name&gt;</c>.
/// </summary>
/// <param name="Whose">Whose it is: <see cref="Mine"/> (the user's own plans), <see cref="Birthdays"/>, or someone's name
/// (shared with the user: read for planning with them, never as the user's plans).</param>
public sealed record IcalConnector([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("whose")] string Whose = IcalConnector.Mine)
{
    public const string Mine = "mine";
    public const string Birthdays = "birthdays";

    public string Secret => $"ical-{Name}";

    /// <summary>How the engine names it among its calendars.</summary>
    public string Id => Delta.Agent.DeltaOptions.IcalPrefix + Name;
}

/// <summary>One mailbox the workspace reads over IMAP with an app password (its secret is <c>mail-&lt;name&gt;</c>).</summary>
public sealed record MailConnector(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("address")] string Address,
    [property: JsonPropertyName("imapHost")] string ImapHost = "imap.gmail.com",
    [property: JsonPropertyName("imapPort")] int ImapPort = 993)
{
    public string Secret => $"mail-{Name}";

    /// <summary>The folders it reads (Gmail labels are folders); none: the Inbox.</summary>
    [JsonPropertyName("folders")] public List<string> Folders { get; init; } = [];

    /// <summary>
    /// Each folder read, as its own mailbox entry: the first keeps the mailbox's name and reads Sent too; the others are
    /// <c>name-folder</c>.
    /// </summary>
    public IEnumerable<(string Name, string Folder, bool ReadsSent)> Mailboxes()
    {
        var folders = Folders.Count > 0 ? Folders : ["INBOX"];
        for (var i = 0; i < folders.Count; i++)
        {
            yield return (i == 0 ? Name : $"{Name}-{Slug(folders[i])}", folders[i], i == 0);
        }
    }

    private static string Slug(string folder)
    {
        var slug = new string([.. folder.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-')]).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }
        return slug.Length == 0 ? "folder" : slug[..Math.Min(slug.Length, 24)].TrimEnd('-');
    }
}

/// <summary>
/// One named workspace instance on this machine (docs/workspaces.md, "Running workspaces"): its data folder, its
/// workspace.json and its secrets. Any number run side by side; each has only its own folder. On the server the folder is
/// workspaces\&lt;name&gt; in Delta's folder (made by install-workspace.ps1 or Delta Host, readable by its own
/// service account only);
/// elsewhere %LOCALAPPDATA%\DeltaWorkspace\&lt;name&gt;.
/// </summary>
public sealed class WorkspaceInstance
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();

    public string Name { get; }
    public string DataDirectory { get; }

    /// <summary>Secrets are protected for the machine (a service's folder) rather than the signed-in user.</summary>
    public bool MachineScope { get; }

    /// <summary>
    /// Whose it is, when it's on somebody else's server (docs/architecture/household.md, "A workspace of your own on their
    /// server"): the person's id. Null for whoever runs the install, and for any on a machine of its owner's.
    /// </summary>
    public string? Of { get; }

    /// <summary>The install's data folder, for one that's somebody's on it (<see cref="Of"/>): its folder is workspaces\&lt;of&gt;.&lt;name&gt; in it.</summary>
    public string? Install => Of is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(DataDirectory))));

    public WorkspaceInstance(string name, string dataDirectory, bool machineScope, string? of = null)
    {
        if (of is not null && !Delta.Door.PersonId.IsValid(of))
        {
            throw new ArgumentException("--of is a person's id on this server.");
        }
        if (!WorkspaceHub.NamePattern().IsMatch(name))
        {
            throw new ArgumentException("A workspace's name is lowercase letters, digits and dashes (up to 32).");
        }
        Name = name;
        DataDirectory = dataDirectory;
        MachineScope = machineScope;
        Of = of;
        Directory.CreateDirectory(DataDirectory);
    }

    /// <summary>Under Delta's folder on this server (<see cref="Delta.Agent.DeltaOptions.ServerDataDirectory"/>): workspaces\&lt;name&gt;.</summary>
    public static string ServerDirectory(string name) => Path.Combine(Delta.Agent.DeltaOptions.ServerDataDirectory(), "workspaces", name);

    /// <summary>A folder in Delta's on this server (or in the machine's shared data folder): its secrets are the machine's.</summary>
    private static bool OnServer(string full) =>
        new[] { Delta.Agent.DeltaOptions.ServerDataDirectory(), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) }
            .Any(root => full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    public static string UserDirectory(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaWorkspace", name);

    /// <summary>The server's folder when install-workspace.ps1 made one, else the signed-in user's.</summary>
    /// <param name="of">Whose it is, on somebody else's server.</param>
    public static WorkspaceInstance Resolve(string name, string? dataOverride, string? of = null)
    {
        if (of is not null)
        {
            return new WorkspaceInstance(name, dataOverride is { Length: > 0 } ? Path.GetFullPath(dataOverride)
                : ServerDirectory(Delta.Installing.WorkspaceServices.On(of, name)), machineScope: true, of);
        }
        if (dataOverride is { Length: > 0 })
        {
            var full = Path.GetFullPath(dataOverride);
            return new WorkspaceInstance(name, full, OnServer(full));
        }
        var server = ServerDirectory(name);
        return Directory.Exists(server) ? new WorkspaceInstance(name, server, machineScope: true) : new WorkspaceInstance(name, UserDirectory(name), machineScope: false);
    }

    public string PathOf(string file) => Path.Combine(DataDirectory, file);

    /// <summary>Where a member's link keeps its own databases (what their Delta asked, what was sent to it), in the workspace's folder.</summary>
    public static string MemberFolder(string member) => Path.Combine("members", member);

    public WorkspaceConfig Config => Read().Config;

    /// <summary>workspace.json as it is on disk now, and its text (what the settings were last checked against).</summary>
    private (WorkspaceConfig Config, string Text) Read()
    {
        lock (_gate)
        {
            var path = PathOf("workspace.json");
            var text = File.Exists(path) ? File.ReadAllText(path) : "";
            return (text.Length > 0 ? JsonSerializer.Deserialize<WorkspaceConfig>(text, Json) ?? new() : new(), text);
        }
    }

    /// <summary>The last check (<see cref="Checked"/>), and the file's text it was for: checked again whenever the file changes.</summary>
    private (string Text, WorkspaceSettings Settings, string? Problem)? _checked;

    private (WorkspaceSettings Settings, string? Problem) Current()
    {
        var (config, text) = Read();
        if (_checked is { } last && last.Text == text)
        {
            return (last.Settings, last.Problem);
        }
        var (settings, problem) = Checked(Name, config);
        _checked = (text, settings, problem);
        return (settings, problem);
    }

    public void Update(Func<WorkspaceConfig, WorkspaceConfig> change)
    {
        lock (_gate)
        {
            var next = change(Config);
            var path = PathOf("workspace.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(next, Json));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }

    /// <summary>
    /// The settings in force, as workspace.json holds them now, checked (<see cref="Checked"/>) whenever the file is different
    /// from the last time they were read.
    /// </summary>
    public WorkspaceSettings Settings => Current().Settings;

    /// <summary>Why the settings kept here weren't taken as they are (logged), or null when they check out.</summary>
    public string? SettingsProblem => Current().Problem;

    /// <summary>
    /// The settings workspace.json holds, checked against the owner key it pinned and the version rule, every time they're
    /// read: the settings the user signed last, when their signature still checks out through the approvals kept with them and
    /// they're no older than the newest it took, or tighter ones Delta sent unsigned on top of those. A workspace that never
    /// took signed settings has the defaults as its basis (what one freshly paired has; unsigned settings are taken only when
    /// tighter). One whose file says it took signed settings that don't check out (changed on its disk since, or kept before
    /// signatures were kept with them) has the tightest (<see cref="WorkspaceSettings.Tightest"/>) until Delta sends signed
    /// ones again, which it does when it next connects.
    /// </summary>
    public static (WorkspaceSettings Settings, string? Problem) Checked(string name, WorkspaceConfig config)
    {
        var claimsSigned = config.SignedSettings is not null || config.SettingsSignature is not null || config.SettingsVersion is not null
            || config.SettingsBy is { } by && by != UnsignedBy;
        WorkspaceSettings basis;
        string? why = null;
        if (!claimsSigned)
        {
            basis = WorkspaceSettings.Default;
        }
        else if (VerifiedSigned(name, config, out var problem) is { } signed)
        {
            basis = signed;
        }
        else
        {
            (basis, why) = (WorkspaceSettings.Tightest, problem);
        }
        if (config.Settings is not { } json || json == config.SignedSettings)
        {
            return (basis, why);
        }
        if (WorkspaceSettings.Parse(json) is { } tighter && !tighter.LooserThan(basis))
        {
            return (tighter, why);
        }
        return (basis, why ?? "they let more through than the settings the user signed last, and aren't signed");
    }

    /// <summary>What <see cref="WorkspaceConfig.SettingsBy"/> says when the settings in force are tighter ones Delta sent unsigned.</summary>
    public const string UnsignedBy = "unsigned (tighter)";

    /// <summary>The settings the user signed last, when they still check out; else null and why not.</summary>
    private static WorkspaceSettings? VerifiedSigned(string name, WorkspaceConfig c, out string why)
    {
        why = "";
        if (c.SignedSettings is not { } json || c.SettingsSignature is not { } signature)
        {
            why = "they aren't kept with a signature (from before signatures were kept, or changed on this disk)";
            return null;
        }
        if (c.OwnerPub is not { } owner || !SealFormat.SettingsSigned(name, json, signature, SealFormat.ValidKeys(c.SettingsChain ?? [], owner), owner))
        {
            why = "their signature doesn't check out against the encryption ID this workspace trusts";
            return null;
        }
        if (WorkspaceSettings.Parse(json) is not { } settings)
        {
            why = "they aren't readable";
            return null;
        }
        if (c.SettingsVersion is { } held && settings.Version < held)
        {
            why = $"they're older (version {settings.Version}) than the newest it took (version {held})";
            return null;
        }
        return settings;
    }
}

/// <summary>
/// A workspace's secrets (the hub token, the model key, its identity key, later the sources' passwords and tokens): files
/// in its own folder protected with DPAPI, with the workspace's name as extra entropy so one instance can't open another's by
/// accident.
/// </summary>
public sealed class WorkspaceSecrets(WorkspaceInstance instance)
{
    public const string HubToken = "hub-token";

    /// <summary>The token of the link to a member's Delta; to the workspace's own when null.</summary>
    public static string HubTokenOf(string? member) => member is null ? HubToken : $"{HubToken}-{member}";

    public const string Anthropic = "anthropic";
    public const string Identity = "identity";
    public const string HomeAssistant = "ha-token";
    public const string GoogleMaps = "google-maps";
    public const string Receiving = "identity-agree";

    private byte[] Entropy => Encoding.UTF8.GetBytes($"delta-workspace-v1:{instance.Name}");

    private DataProtectionScope Scope => instance.MachineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;

    private string FileOf(string key) => instance.PathOf($"{key}.secret");

    /// <summary>
    /// Whether its Claude is the server's (docs/architecture/household.md: everyone there uses the key of whoever runs it): it's
    /// somebody's on their server, and has no account of its own. Its use counts in that person's daily limit.
    /// </summary>
    public bool OnServersKey => instance.Of is not null && instance.Config.Foundry is null && !Has(Anthropic) && ServersKey() is not null;

    /// <summary>The server's key, for one that's somebody's there. Read when it's used, never kept here or shown.</summary>
    private string? ServersKey()
    {
        if (instance.Install is not { } install)
        {
            return null;
        }
        try
        {
            var path = Path.Combine(install, Delta.Agent.DeltaOptions.OfThisApp().AnthropicKeyFile);
            return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } key ? key : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;  // not let in yet: Delta Host does that as it starts
        }
    }

    public string? Get(string key)
    {
        var path = FileOf(key);
        if (!File.Exists(path))
        {
            return key == Anthropic ? ServersKey() : null;
        }
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, Scope));
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"Couldn't open {Path.GetFileName(path)}: it was saved by another account or for another workspace. Set it again.", ex);
        }
    }

    public void Set(string key, string value) => File.WriteAllBytes(FileOf(key), ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, Scope));

    public void Remove(string key) => File.Delete(FileOf(key));

    public bool Has(string key) => File.Exists(FileOf(key));

    /// <summary>Whether it can reach its Claude account: its Anthropic key, or its company's Foundry (with a key, or signed in).</summary>
    public bool HasModel => instance.Config.Foundry is { } foundry
        ? foundry.ClaudeCode ? Delta.Agent.ClaudeCodeFoundry.Read().Found is not null : foundry.Account || Has(Delta.Agent.FoundryAccess.KeySecret)
        : Has(Anthropic) || OnServersKey;

    public void Delete(string key) => File.Delete(FileOf(key));
}

/// <summary>The workspace's own P-256 signing key: it signs what it sends Delta and every sealed item.</summary>
public sealed class WorkspaceIdentity : IDisposable
{
    private readonly ECDsa _key;
    private readonly ECDiffieHellman _receiving;

    public string SignPub { get; }

    /// <summary>Its receiving key (ECDH P-256): what devices seal notes for it with. Signed by <see cref="SignPub"/>.</summary>
    public string AgreePub { get; }

    private WorkspaceIdentity(ECDsa key, ECDiffieHellman receiving)
    {
        _key = key;
        _receiving = receiving;
        SignPub = SealFormat.B64u(key.ExportSubjectPublicKeyInfo());
        AgreePub = SealFormat.B64u(receiving.ExportSubjectPublicKeyInfo());
    }

    /// <summary>The identity in the secrets, made the first time (each key separately, so an older workspace gets its receiving key).</summary>
    public static WorkspaceIdentity Load(WorkspaceSecrets secrets)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (secrets.Get(WorkspaceSecrets.Identity) is { } saved)
        {
            key.ImportPkcs8PrivateKey(SealFormat.FromB64u(saved), out _);
        }
        else
        {
            secrets.Set(WorkspaceSecrets.Identity, SealFormat.B64u(key.ExportPkcs8PrivateKey()));
        }
        var receiving = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        if (secrets.Get(WorkspaceSecrets.Receiving) is { } savedReceiving)
        {
            receiving.ImportPkcs8PrivateKey(SealFormat.FromB64u(savedReceiving), out _);
        }
        else
        {
            secrets.Set(WorkspaceSecrets.Receiving, SealFormat.B64u(receiving.ExportPkcs8PrivateKey()));
        }
        return new WorkspaceIdentity(key, receiving);
    }

    /// <summary>Its signature on its receiving key, so a device knows the key is this (approved) workspace's.</summary>
    public string AgreeSig(string name) => Sign(SealFormat.WorkspaceAgreeStatement(name, AgreePub));

    /// <summary>The receiving key as a wrap's recipient, for opening what devices sealed for it.</summary>
    public IDeviceKey Receiving(string name) => new ReceivingKey(_receiving, SealFormat.WorkspaceKeyId(name));

    private sealed class ReceivingKey(ECDiffieHellman key, string keyId) : IDeviceKey
    {
        public string KeyId => keyId;

        public byte[] Agree(byte[] peerSpki)
        {
            using var peer = ECDiffieHellman.Create();
            peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
            return key.DeriveRawSecretAgreement(peer.PublicKey);
        }

        public byte[] Sign(byte[] data) => throw new NotSupportedException("A receiving key only receives.");
    }

    public byte[] SignBytes(byte[] data) => _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public string Sign(byte[] data) => SealFormat.B64u(SignBytes(data));

    public string Fingerprint(string name) => SealFormat.WorkspaceFingerprint(name, SignPub);

    public void Dispose()
    {
        _key.Dispose();
        _receiving.Dispose();
    }
}

