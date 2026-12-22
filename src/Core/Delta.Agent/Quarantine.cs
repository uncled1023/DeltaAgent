using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Delta.Agent.Compartments;

namespace Delta.Agent;

/// <summary>Priority tier inside the daily background token budget: learning jobs yield once the live reserve is reached.</summary>
[JsonConverter(typeof(CamelCaseEnum<BackgroundPriority>))]
public enum BackgroundPriority
{
    /// <summary>Live awareness: email triage, texts, watches, packages, bookings, captures, briefs (up to 100% of budget).</summary>
    Live,

    /// <summary>Learning &amp; maintenance: reflection, self-tuning, evals, curation (capped so live triage never starves).</summary>
    Learning,
}

/// <summary>
/// The quarantined model: reads untrusted content (email, meeting notes, texts, voicemail
/// transcripts) and returns only JSON matching a fixed schema. It has no tools and no memory; its
/// output is validated and clipped by the caller before anything else sees it. Runs on the local
/// model or Claude Haiku (MailTriageProvider / LoopExtractionProvider: anthropic).
/// </summary>
public sealed class Quarantine(DeltaOptions options, IHttpClientFactory httpFactory, ModelSelection models, Store store, ModelGate gate,
    ILogger<Quarantine> log)
{
    /// <param name="job">What this read is for (a <see cref="Store.Jobs"/> name), for the per-job usage breakdown.</param>
    /// <param name="provider">"ollama" or "anthropic"; null = <see cref="DeltaOptions.MailTriageProvider"/>.</param>
    /// <exception cref="BackgroundPausedException">
    /// On Claude, once today's background budget (or learning reserve) is used up. Callers must leave the item unread (not mark it
    /// done), so it's read after midnight. The local model is never used as a stand-in: it reads too poorly.
    /// </exception>
    /// <param name="model">On Claude, a model other than <see cref="DeltaOptions.BackgroundModel"/> (the daily review uses Sonnet).</param>
    /// <param name="images">
    /// Pictures to read with the text (base64 and media type), e.g. scanned envelopes; "application/pdf" is a PDF's pages. They're as untrusted as the text
    /// (anyone can print on an envelope). Always read on Claude: the local model can't see.
    /// </param>
    /// <param name="maxTokens">
    /// On Claude, room for the reasoning and the answer together. A job that weighs a lot of material at once (a specialist's
    /// dossier) needs more than the default; kept under ~21k, past which the SDK wants a streaming request.
    /// </param>
    /// <param name="system">The instructions, labelled (the user's name in them is Delta's).</param>
    /// <param name="user">The material, labelled by where it came from. The gate refuses a part this process's model may not see.</param>
    /// <param name="priority">Budget priority tier; inferred from <paramref name="job"/> when omitted.</param>
    public async Task<JsonDocument> JsonAsync(string job, Prompt system, Prompt user, object schema, CancellationToken ct, string? provider = null,
        string? model = null, IReadOnlyList<(string Base64, string MediaType)>? images = null, int maxTokens = 8000, BackgroundPriority? priority = null)
    {
        gate.Check(job, system, user);
        return await ReadAsync(job, system.Text, user.Text, schema, ct, provider, model, images, maxTokens, priority ?? PriorityOf(job));
    }

    private async Task<JsonDocument> ReadAsync(string job, string system, string user, object schema, CancellationToken ct, string? provider,
        string? model, IReadOnlyList<(string Base64, string MediaType)>? images, int maxTokens, BackgroundPriority priority)
    {
        var claude = images is { Count: > 0 } || (provider ?? options.MailTriageProvider).Equals("anthropic", StringComparison.OrdinalIgnoreCase);
        if (claude && OverBudgetFor(priority))
        {
            if (priority == BackgroundPriority.Live && _warnedDay != Today)
            {
                _warnedDay = Today;
                log.LogWarning("Background daily budget reached ({Budget} tokens): reading paused until midnight.",
                    options.BackgroundDailyTokenBudget);
            }
            else if (priority == BackgroundPriority.Learning && _warnedLearningDay != Today)
            {
                _warnedLearningDay = Today;
                log.LogInformation("Background learning budget share ({Ratio:P0} of {Budget} tokens) reached: learning jobs paused to reserve capacity for live triage.",
                    options.BackgroundLearningBudgetRatio, options.BackgroundDailyTokenBudget);
            }
            throw new BackgroundPausedException();
        }
        return claude ? await ClaudeAsync(job, system, user, schema, model ?? options.BackgroundModel, ct, images, Math.Clamp(maxTokens, 1000, 20000))
            : await OllamaAsync(job, system, user, schema, ct);
    }

    /// <summary>Default budget priority for a background job name.</summary>
    public static BackgroundPriority PriorityOf(string job) => job switch
    {
        Store.Jobs.Reflection or Store.Jobs.SelfTune or Store.Jobs.LearningEval or Store.Jobs.Curation or Store.Jobs.SpecialistTune or Store.Jobs.LifeProfile => BackgroundPriority.Learning,
        _ => BackgroundPriority.Live,
    };

    /// <summary>Whether today's background usage has reached the cap for <paramref name="priority"/>.</summary>
    public bool OverBudgetFor(BackgroundPriority priority)
    {
        var used = store.TokensUsed(Today, UsageKind.Background);
        return used >= (priority == BackgroundPriority.Learning ? LearningBudget : options.BackgroundDailyTokenBudget);
    }

    /// <summary>What background reading may have used today before learning pauses, so there's some left for what can't wait.</summary>
    public long LearningBudget => (long)(options.BackgroundDailyTokenBudget * Math.Clamp(options.BackgroundLearningBudgetRatio, 0.1, 1.0));

    /// <summary>Background reading on Claude has used today's budget and is paused until midnight.</summary>
    public bool OverBudget => OverBudgetFor(BackgroundPriority.Live);

    /// <summary>Background reading's tokens today, and its daily budget (what a workspace tells Delta's usage page).</summary>
    public (long Used, long Budget) BackgroundToday => (store.TokensUsed(Today, UsageKind.Background), options.BackgroundDailyTokenBudget);

    /// <summary>Waits until the budget resets (just after local midnight).</summary>
    public static Task UntilResumeAsync(CancellationToken ct) =>
        Task.Delay(DateTime.Today.AddDays(1).AddMinutes(1) - DateTime.Now, ct);

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);
    private DateOnly? _warnedDay;
    private DateOnly? _warnedLearningDay;

    private async Task<JsonDocument> OllamaAsync(string job, string system, string user, object schema, CancellationToken ct)
    {
        var http = httpFactory.CreateClient("ollama");
        var model = string.IsNullOrWhiteSpace(options.MailTriageModel) ? options.OllamaModel : options.MailTriageModel;
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var response = await http.PostAsJsonAsync("api/chat", new
        {
            model,
            stream = false,
            format = schema,
            // Same context size HA uses for this model, so Ollama doesn't reload it between callers.
            options = new { temperature = 0, num_ctx = 16384 },
            messages = new[] { new { role = "system", content = system }, new { role = "user", content = user } },
        }, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        store.AddJobUsage(Today, job, model, OllamaCount(doc.RootElement, "prompt_eval_count"), OllamaCount(doc.RootElement, "eval_count"),
            0, 0, started.ElapsedMilliseconds);
        return JsonDocument.Parse(doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "{}");
    }

    public static long OllamaCount(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;

    private async Task<JsonDocument> ClaudeAsync(string job, string system, string user, object schemaObject, string model, CancellationToken ct,
        IReadOnlyList<(string Base64, string MediaType)>? images = null, int maxTokens = 8000)
    {
        var schema = JsonSerializer.SerializeToElement(schemaObject);
        var message = new Anthropic.Models.Messages.UserMessageParam { Content = user };
        if (images is { Count: > 0 })
        {
            var blocks = new List<Anthropic.Models.Messages.ContentBlockParam>();
            foreach (var (data, mediaType) in images)
            {
                if (mediaType == "application/pdf")
                {
                    blocks.Add(new Anthropic.Models.Messages.DocumentBlockParam { Source = new Anthropic.Models.Messages.Base64PdfSource { Data = data } });
                    continue;
                }
                blocks.Add(new Anthropic.Models.Messages.ImageBlockParam
                {
                    Source = new Anthropic.Models.Messages.Base64ImageSource
                    {
                        Data = data,
                        MediaType = mediaType switch
                        {
                            "image/png" => Anthropic.Models.Messages.MediaType.ImagePng,
                            "image/gif" => Anthropic.Models.Messages.MediaType.ImageGif,
                            "image/webp" => Anthropic.Models.Messages.MediaType.ImageWebP,
                            _ => Anthropic.Models.Messages.MediaType.ImageJpeg,
                        },
                    },
                });
            }
            blocks.Add(new Anthropic.Models.Messages.TextBlockParam { Text = user });
            message = new Anthropic.Models.Messages.UserMessageParam { Content = blocks };
        }
        var started = System.Diagnostics.Stopwatch.StartNew();
        var response = await models.ClaudeClient.Messages.Create(new Anthropic.Models.Messages.MessageCreateParams
        {
            Model = model,
            // Room for the model's reasoning as well as the answer (both count toward this); only what's
            // used is billed. Too low and harder inputs get cut off mid-answer.
            MaxTokens = maxTokens,
            System = system,
            Messages = [message],
            OutputConfig = new Anthropic.Models.Messages.OutputConfig
            {
                Format = new Anthropic.Models.Messages.JsonOutputFormat
                {
                    Schema = schema.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
                },
            },
        }, ct);
        store.AddUsage(Today, response.Usage.InputTokens, response.Usage.OutputTokens,
            response.Usage.CacheReadInputTokens ?? 0, response.Usage.CacheCreationInputTokens ?? 0, UsageKind.Background,
            job, model, started.ElapsedMilliseconds);
        var text = string.Concat(response.Content.Select(b => b.Value).OfType<Anthropic.Models.Messages.TextBlock>().Select(t => t.Text));
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            // Say why (cut off at the token limit, a refusal…) so it can be fixed rather than guessed at.
            throw new InvalidOperationException(
                $"The model's answer wasn't complete JSON (stop: {response.StopReason}, {response.Usage.OutputTokens} output tokens, {text.Length} chars).");
        }
    }

    // ---- helpers for validating output -----------------------------------------

    public static string Clip(string? s, int max) => (s ?? "").Trim() is var t && t.Length > max ? t[..max] : t;

    /// <summary>Null for empty or placeholder answers ("none", "n/a"...).</summary>
    public static string? Meaningful(string? text)
    {
        var t = (text ?? "").Trim();
        return t.Length > 0 && t.ToLowerInvariant().Trim('.') is not ("none" or "n/a" or "no" or "null" or "nothing" or "not applicable" or "unknown") ? t : null;
    }

    public static string? DateOrNull(string? text) => text is { Length: 10 } d && DateOnly.TryParse(d, out _) ? d : null;
}

/// <summary>
/// Background reading on Claude is paused for the rest of the day (budget used up). Whatever was being
/// read must stay unread so it's picked up after midnight. Deliberately not an OperationCanceledException:
/// callers handle it explicitly rather than letting it end a worker.
/// </summary>
public sealed class BackgroundPausedException() : Exception("Background reading is paused until midnight: today's budget is used up.");
