using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Foundry;
using Anthropic.Models.Messages;
using Azure.Core;
using Azure.Identity;
using Delta.Agent.Compartments;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent;

/// <summary>
/// Claude through Microsoft Foundry (a company's Azure) instead of an Anthropic key: the Foundry resource, how it's signed in
/// to, and what each Claude model is deployed as there. The key, when it uses one, is the secret <see cref="KeySecret"/>.
/// </summary>
public sealed partial record FoundryAccess
{
    /// <summary>Its API key's secret: apart from the Anthropic key's, so neither is ever sent to the other service.</summary>
    public const string KeySecret = "foundry-key";

    /// <summary>The resource's name: the first part of https://&lt;resource&gt;.services.ai.azure.com.</summary>
    [JsonPropertyName("resource")] public required string Resource { get; init; }

    /// <summary>
    /// Signed in with the Azure account of whoever runs it (the Azure CLI's or Visual Studio's sign-in on that computer)
    /// instead of an API key.
    /// </summary>
    [JsonPropertyName("account")] public bool Account { get; init; }

    /// <summary>
    /// Set up as this computer's Claude Code is (<see cref="ClaudeCodeFoundry"/>), read again each time a client is made: the
    /// resource, how it signs in and what models are deployed as come from there. What's kept here is what it found then.
    /// </summary>
    [JsonPropertyName("claudeCode")] public bool ClaudeCode { get; init; }

    /// <summary>What each model is deployed as there; null: it isn't deployed (<see cref="Deployment"/> says what's used instead).</summary>
    [JsonPropertyName("haiku")] public string? Haiku { get; init; }
    [JsonPropertyName("sonnet")] public string? Sonnet { get; init; }
    [JsonPropertyName("opus")] public string? Opus { get; init; }

    [JsonIgnore] public IReadOnlyList<string> Deployments => [.. new[] { Haiku, Sonnet, Opus }.OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The deployment for a model as the engine names it (claude-haiku-5-5, …). One that isn't deployed goes to the next one up,
    /// or the next one down when there's none above.
    /// </summary>
    public string Deployment(string model)
    {
        var wanted = model.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? new[] { Haiku, Sonnet, Opus }
            : model.Contains("opus", StringComparison.OrdinalIgnoreCase) ? [Opus, Sonnet, Haiku]
            : model.Contains("sonnet", StringComparison.OrdinalIgnoreCase) ? [Sonnet, Opus, Haiku]
            : [model];
        return wanted.FirstOrDefault(d => d is { Length: > 0 }) ?? model;
    }

    /// <summary>
    /// The resource's name from what was typed: the name, or any address of it copied from the Foundry or Azure portal. Null
    /// when it's neither (the key only ever goes to an address in Azure made from this name).
    /// </summary>
    public static string? ResourceFrom(string? typed)
    {
        var text = typed?.Trim() ?? "";
        if (text.Contains('.') || text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : $"https://{text}", UriKind.Absolute, out var uri))
            {
                return null;
            }
            var suffix = Hosts.FirstOrDefault(h => uri.Host.EndsWith(h, StringComparison.OrdinalIgnoreCase));
            if (suffix is null)
            {
                return null;
            }
            text = uri.Host[..^suffix.Length];
        }
        return Name().IsMatch(text) ? text.ToLowerInvariant() : null;
    }

    private static readonly string[] Hosts = [".services.ai.azure.com", ".cognitiveservices.azure.com", ".openai.azure.com"];

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?$")]
    private static partial Regex Name();
}

/// <summary>Makes the Claude client for an account: an Anthropic key, or a company's Microsoft Foundry.</summary>
public static class ClaudeAccess
{
    /// <param name="key">The Foundry resource's API key; not used (and not needed) when it signs in with an Azure account.</param>
    /// <param name="handler">Its HTTP (tests).</param>
    /// <param name="account">The Azure sign-in (tests); the computer's own when not given.</param>
    /// <param name="sources">Where Claude Code's settings are (tests), for one set up as Claude Code is.</param>
    /// <exception cref="InvalidOperationException">It's set up as Claude Code is, and Claude Code's settings can't be used now.</exception>
    public static AnthropicClient Foundry(FoundryAccess foundry, string? key, HttpMessageHandler? handler = null, TokenCredential? account = null,
        ClaudeCodeSources? sources = null)
    {
        if (foundry.ClaudeCode)
        {
            var (found, problem) = ClaudeCodeFoundry.Read(sources);
            if (found is null)
            {
                throw new InvalidOperationException(problem);
            }
            (foundry, key) = (found.Over(foundry), found.Key);
            if (found.Token)
            {
                account ??= new ClaudeCodeFoundry.Tokens(sources);
            }
        }
        IAnthropicFoundryCredentials credentials = foundry.Account
            ? new AnthropicFoundryIdentityTokenCredentials(new KeptToken(account ?? new DefaultAzureCredential()), foundry.Resource)
            : new AnthropicFoundryApiKeyCredentials(key ?? throw new InvalidOperationException("There's no Foundry API key yet."), foundry.Resource);
        // The client's own time limit applies (an answer can take minutes), not HttpClient's 100 seconds.
        var http = new HttpClient(new DeploymentNames(foundry, handler ?? new SocketsHttpHandler())) { Timeout = Timeout.InfiniteTimeSpan };
        return new AnthropicFoundryClient(credentials) { HttpClient = http };
    }

    /// <summary>The check below carries nobody's data: its gate lets through only text from the code.</summary>
    private static readonly Clearance Nothing = new("the Foundry check", []);

    /// <summary>
    /// Asks every deployment for a word, so a wrong name, key or role shows now and not at the first question. Null when they
    /// all answered, else what's wrong, for the user.
    /// </summary>
    public static async Task<string?> ProblemAsync(FoundryAccess foundry, string? key, HttpMessageHandler? handler, CancellationToken ct, TokenCredential? account = null) =>
        (await CheckAsync(foundry, key, handler, ct, account)).Problem;

    /// <summary>
    /// <see cref="ProblemAsync"/>, where a deployment that's only <paramref name="guessed"/> (a model under its own name) may be
    /// missing: those are in <c>Missing</c> instead. It's a problem when none is there.
    /// </summary>
    public static async Task<(string? Problem, IReadOnlyList<string> Missing)> CheckAsync(FoundryAccess foundry, string? key, HttpMessageHandler? handler,
        CancellationToken ct, TokenCredential? account = null, IReadOnlyCollection<string>? guessed = null)
    {
        var client = Foundry(foundry, key, handler, account);
        var word = Prompt.Code("Say ok.");
        ModelGate.Require(Nothing, "foundry-check", word.Label, NullLogger.Instance);
        var missing = new List<string>();
        foreach (var deployment in foundry.Deployments)
        {
            try
            {
                await client.Messages.Create(new MessageCreateParams
                {
                    Model = deployment, MaxTokens = 16, Messages = [new UserMessageParam { Content = word.Text }],
                }, ct);
            }
            catch (AuthenticationFailedException ex)  // CredentialUnavailableException too: nobody is signed in to Azure there
            {
                return (ex.Message.Contains("Claude Code", StringComparison.Ordinal) ? ex.Message
                    : "It couldn't sign in to Azure with the account on its computer: sign in there (az login, or Visual Studio), then try again.", missing);
            }
            catch (AnthropicApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // It's there, and busy: on to the next.
            }
            catch (AnthropicApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && guessed?.Contains(deployment) == true)
            {
                missing.Add(deployment);
            }
            catch (AnthropicApiException ex)
            {
                return (ex.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => foundry.Account ? "Foundry didn't accept the Azure account signed in on its computer." : "Foundry didn't accept that key.",
                    HttpStatusCode.Forbidden => "Foundry refused: the account needs the Cognitive Services User or Foundry User role on this resource.",
                    HttpStatusCode.NotFound => $"There's no deployment called {deployment} on {foundry.Resource}: use its name as Foundry's Deployments page shows it.",
                    var status => $"Foundry answered {(int)status} for {deployment}.",
                }, missing);
            }
            catch (Exception ex) when (ex is HttpRequestException or AnthropicIOException)
            {
                return ($"Couldn't reach {foundry.Resource}.services.ai.azure.com: check the resource's name, and that its computer is online.", missing);
            }
        }
        return (missing.Count == foundry.Deployments.Count && missing.Count > 0
            ? $"None of {string.Join(", ", missing)} is deployed on {foundry.Resource}: say what the models are deployed as (Claude Code's ANTHROPIC_DEFAULT_SONNET_MODEL, and the Haiku and Opus ones)."
            : null, missing);
    }

    /// <summary>
    /// The engine names models as Anthropic does; Foundry knows them by what they were deployed as. Changed here, on the way
    /// out, so every call is covered and usage is still counted by model.
    /// </summary>
    private sealed class DeploymentNames(FoundryAccess foundry, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is { } content
                && JsonNode.Parse(await content.ReadAsByteArrayAsync(ct)) is JsonObject body && (string?)body["model"] is { } model
                && foundry.Deployments.Contains(model, StringComparer.Ordinal) is false)
            {
                body["model"] = foundry.Deployment(model);
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
            }
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>Keeps a token until shortly before it ends: the Azure CLI's sign-in starts a program for each one asked for.</summary>
    private sealed class KeptToken(TokenCredential inner) : TokenCredential
    {
        private readonly Lock _gate = new();
        private AccessToken? _token;

        public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct)
        {
            lock (_gate)
            {
                if (_token is not { } kept || kept.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(5))
                {
                    _token = kept = inner.GetToken(context, ct);
                }
                return kept;
            }
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) => new(GetToken(context, ct));
    }
}
