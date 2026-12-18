using Delta.Agent.Compartments;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Anthropic.Models.Messages;

namespace Delta.Agent;

/// <summary>
/// Serializes work on a conversation: one question (or topic change) at a time in each. Conversations don't wait for each
/// other: a notice's chat is answered while the main one is, and so is anyone else's.
/// </summary>
public sealed class ThreadLock
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>The conversation's gate, by its name (a side thread's is its key).</summary>
    public SemaphoreSlim For(string conversation) => _gates.GetOrAdd(conversation, _ => new SemaphoreSlim(1, 1));

    /// <summary>The main conversation's: what briefs, reminders and the phone's sync write to.</summary>
    public SemaphoreSlim Gate => For(ThreadStore.Main);
}

/// <summary>
/// Keeps the one continuous conversation tidy, off the reply path:
/// after each exchange it asks a small model whether the subject changed and,
/// if so, splits the new exchange into a fresh topic. Closed topics are
/// packaged into a memory (title, summary, lasting facts, open items).
/// </summary>
public sealed class TopicManager(ModelSelection models, IHttpClientFactory httpFactory, ThreadStore thread, ThreadLock threadLock,
    Store store, MemoryIndex index, Feedback feedback, DeltaOptions options, ModelGate gate, ILogger<TopicManager> log) : BackgroundService
{
    private readonly Channel<Func<CancellationToken, Task>> _jobs = Channel.CreateUnbounded<Func<CancellationToken, Task>>();

    /// <summary>Check the conversation's latest exchange for a topic shift (call after storing it).</summary>
    public void QueueShiftCheck(string conversation = ThreadStore.Main) => _jobs.Writer.TryWrite(ct => CheckShiftAsync(conversation, ct));

    public void QueuePackage(long topicId) => _jobs.Writer.TryWrite(ct => PackageAsync(topicId, ct));

    /// <summary>What a memory can be about (the Notebook shows an icon for each).</summary>
    public static readonly string[] Categories = [.. Enum.GetValues<TopicCategory>().Select(c => c.Name())];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var id in thread.UnpackagedClosedTopics())
        {
            QueuePackage(id);
        }
        // Embed anything not yet indexed (new Notebook entries, or a fresh install).
        _jobs.Writer.TryWrite(index.EnsureEmbeddedAsync);
        // Give memories filed before categories existed one (a batch at a time).
        _jobs.Writer.TryWrite(CategorizeBacklogAsync);
        await foreach (var job in _jobs.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await job(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Topic job failed.");
            }
        }
    }

    private async Task CheckShiftAsync(string conversation, CancellationToken ct)
    {
        var turn = threadLock.For(conversation);
        await turn.WaitAsync(ct);
        long? closed = null;
        try
        {
            var all = thread.TopicMessages(thread.OpenTopicId(conversation));
            var messages = all.TakeLast(14).ToList();
            if (all.Count >= options.TopicMaxMessages)
            {
                // Very long topic: package it all and start fresh.
                closed = thread.CloseOpenTopic(conversation);
            }
            else if (messages.Count >= 4)
            {
                var earlier = messages.Take(messages.Count - 2).ToList();
                var latest = messages.Skip(messages.Count - 2).ToList();
                var verdict = await JsonAsync(Store.Jobs.TopicCheck,
                    "You track topics in a conversation between a user and their assistant. Decide whether the latest exchange " +
                    "starts a NEW, unrelated topic, or continues / follows up on the current one (a follow-up question, a " +
                    "correction, a related request, 'and tomorrow?', 'thanks' etc. all continue it). " +
                    "userCorrected: true if the user's latest message says the assistant's previous reply or action was wrong, or " +
                    "asks for it again differently ('no, I meant…', 'that's not right', 'not that one', 'you forgot…'); not for a new " +
                    "request or a follow-up. whatWasWrong: what the assistant got wrong, in at most 20 words, else an empty string.",
                    $"Current topic so far:\n{Transcript(earlier, 300)}\n\nLatest exchange:\n{Transcript(latest, 600)}",
                    new
                    {
                        type = "object",
                        properties = new
                        {
                            newTopic = new { type = "boolean" },
                            userCorrected = new { type = "boolean" },
                            whatWasWrong = new { type = "string" },
                        },
                        required = new[] { "newTopic", "userCorrected", "whatWasWrong" },
                        additionalProperties = false,
                    },
                    ct);
                var root = verdict.RootElement;
                if (root.GetProperty("newTopic").GetBoolean())
                {
                    closed = thread.SplitOffLatest(2, conversation);
                    log.LogInformation("Topic shift detected; closed topic {Topic}.", closed);
                }
                else if (root.TryGetProperty("userCorrected", out var corrected) && corrected.ValueKind == JsonValueKind.True
                    && latest.FirstOrDefault(m => m.Role == MessageRole.User) is { } correction)
                {
                    // For the learning jobs: what Delta got wrong in chat, by the message that said so.
                    var note = root.TryGetProperty("whatWasWrong", out var w) ? Quarantine.Meaningful(w.GetString()) : null;
                    feedback.Record(FeedbackKind.Chat, correction.Id.ToString(), FeedbackSignal.Correction, note ?? Quarantine.Clip(correction.Text, 200), "topic-check");
                    log.LogInformation("The user corrected Delta (message {Id}): {Note}", correction.Id, note);
                }
            }
        }
        finally
        {
            turn.Release();
        }
        if (closed is long id)
        {
            await PackageAsync(id, ct);
        }
    }

    private async Task PackageAsync(long topicId, CancellationToken ct)
    {
        var messages = thread.TopicMessages(topicId);
        if (messages.Count == 0)
        {
            return;
        }
        var result = await JsonAsync(Store.Jobs.TopicPackage,
            $"You file away finished conversation topics as memories for Delta, {options.You.Name}'s personal assistant. " +
            $"Write in the third person, calling the user \"{options.You.Name}\" and the assistant \"Delta\". " +
            $"Never use he/she/his/her for {options.You.Name}: repeat the name or rephrase. Be concise and factual; don't invent anything.",
            $"Conversation ({messages[0].Time:yyyy-MM-dd}):\n{Transcript(messages, 800)}\n\n" +
            "Return: title (at most 6 words); summary (1-3 sentences of what was discussed or done, with absolute dates/times); " +
            $"facts (only lasting personal facts {options.You.Name} stated: people in their life, preferences, plans, routines, " +
            "with absolute dates; NOT trivia, NOT what was asked, NOT things already shown by tools like calendar events; usually empty); " +
            "openItems (unfinished things or follow-ups Delta offered or promised; usually empty); " +
            "category (what it was mostly about; general if nothing fits).",
            new
            {
                type = "object",
                properties = new
                {
                    title = new { type = "string" },
                    summary = new { type = "string" },
                    facts = new { type = "array", items = new { type = "string" } },
                    openItems = new { type = "array", items = new { type = "string" } },
                    category = new { type = "string", @enum = Categories },
                },
                required = new[] { "title", "summary", "facts", "openItems", "category" },
                additionalProperties = false,
            },
            ct);
        var root = result.RootElement;
        var facts = root.GetProperty("facts").EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();
        var open = root.GetProperty("openItems").EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();
        thread.SavePackage(topicId, root.GetProperty("title").GetString() ?? "Untitled", root.GetProperty("summary").GetString() ?? "", facts, open);
        if (root.TryGetProperty("category", out var category) && EnumText.Parse<TopicCategory>(category.GetString()) is { } c)
        {
            thread.SetTopicCategory(topicId, c);
        }
        log.LogInformation("Packaged topic {Topic}: {Title}", topicId, root.GetProperty("title").GetString());
        await index.EnsureEmbeddedAsync(ct);
    }

    /// <summary>Categorizes memories filed before categories existed, 25 per call, until none are left.</summary>
    private async Task CategorizeBacklogAsync(CancellationToken ct)
    {
        for (var batch = 0; batch < 40; batch++)
        {
            var topics = thread.UncategorizedTopics(25);
            if (topics.Count == 0)
            {
                return;
            }
            var list = string.Join("\n", topics.Select(t => $"{t.Id}: {t.Title} - {t.Summary}"));
            var result = await JsonAsync(Store.Jobs.TopicCategorize,
                "You sort memories (short summaries of conversations between a user and their assistant) by what each was mostly " +
                "about. Pick one category per memory; general if nothing fits.",
                $"Memories (id: title - summary):\n{list}",
                new
                {
                    type = "object",
                    properties = new
                    {
                        items = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new { id = new { type = "integer" }, category = new { type = "string", @enum = Categories } },
                                required = new[] { "id", "category" },
                                additionalProperties = false,
                            },
                        },
                    },
                    required = new[] { "items" },
                    additionalProperties = false,
                },
                ct);
            var ids = topics.Select(t => t.Id).ToHashSet();
            var done = 0;
            foreach (var item in result.RootElement.GetProperty("items").EnumerateArray())
            {
                var id = item.GetProperty("id").GetInt64();
                if (ids.Remove(id) && EnumText.Parse<TopicCategory>(item.GetProperty("category").GetString()) is { } c)
                {
                    thread.SetTopicCategory(id, c);
                    done++;
                }
            }
            foreach (var id in ids)
            {
                thread.SetTopicCategory(id, TopicCategory.General);  // skipped by the model: don't ask again forever
            }
            log.LogInformation("Categorized {Count} memories.", done);
        }
    }

    /// <summary>One structured-output call to the background model.</summary>
    private async Task<JsonDocument> JsonAsync(string job, string system, string user, object schema, CancellationToken ct)
    {
        // The conversation: Delta's own, and whatever the chat read (everything this process reads).
        gate.Check(job, Label.Delta | Owners.For(options).All);
        var schemaElement = JsonSerializer.SerializeToElement(schema);
        var started = System.Diagnostics.Stopwatch.StartNew();
        if (models.IsLocal)
        {
            return await OllamaJsonAsync(job, system, user, schemaElement, ct);
        }
        var response = await models.Client.Messages.Create(new MessageCreateParams
        {
            Model = models.BackgroundModel,
            MaxTokens = 1024,
            System = system,
            Messages = [new UserMessageParam { Content = user }],
            OutputConfig = new OutputConfig
            {
                Format = new JsonOutputFormat
                {
                    Schema = schemaElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
                },
            },
        }, ct);
        store.AddUsage(DateOnly.FromDateTime(DateTime.Now), response.Usage.InputTokens, response.Usage.OutputTokens,
            response.Usage.CacheReadInputTokens ?? 0, response.Usage.CacheCreationInputTokens ?? 0, UsageKind.Chat,
            job, models.BackgroundModel, started.ElapsedMilliseconds);
        var text = string.Concat(response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
        return JsonDocument.Parse(text);
    }

    /// <summary>
    /// Ollama's Messages-API endpoint ignores output_config.format, so background
    /// JSON jobs use its native /api/chat, whose "format" enforces the schema.
    /// </summary>
    private async Task<JsonDocument> OllamaJsonAsync(string job, string system, string user, JsonElement schema, CancellationToken ct)
    {
        var http = httpFactory.CreateClient("ollama");
        var started = System.Diagnostics.Stopwatch.StartNew();
        var body = new
        {
            model = models.BackgroundModel,
            stream = false,
            format = schema,
            options = new { temperature = 0 },
            messages = new[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user + "\n\nAnswer with JSON only." },
            },
        };
        using var response = await http.PostAsJsonAsync("api/chat", body, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        store.AddJobUsage(DateOnly.FromDateTime(DateTime.Now), job, models.BackgroundModel,
            Quarantine.OllamaCount(doc.RootElement, "prompt_eval_count"), Quarantine.OllamaCount(doc.RootElement, "eval_count"),
            0, 0, started.ElapsedMilliseconds);
        var content = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "{}";
        return JsonDocument.Parse(content);
    }

    private static string Transcript(IEnumerable<ThreadMessage> messages, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            var text = m.Text.Length > maxChars ? m.Text[..maxChars] + "…" : m.Text;
            sb.Append(m.Role == MessageRole.User ? "User: " : "Assistant: ").AppendLine(text);
        }
        return sb.ToString();
    }
}
