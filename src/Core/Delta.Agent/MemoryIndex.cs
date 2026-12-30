using System.Net.Http.Json;
using System.Text.Json;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Semantic retrieval over the Notebook: "About you" facts and packaged topics
/// are embedded with a local embedding model on Ollama (embeddinggemma: free,
/// ~0.2 s per query once loaded) and stored in SQLite; each question pulls in
/// only what's relevant. Falls back to keyword search if Ollama is down.
/// </summary>
public sealed class MemoryIndex(IHttpClientFactory httpFactory, ThreadStore thread, DeltaOptions options, Store store, ILogger<MemoryIndex> log,
    Picture.HouseFactsView? house = null)
{
    private readonly SemaphoreSlim _embedGate = new(1, 1);

    /// <summary>The house's facts by their text: they're its workspace's, so what's worked out for them here isn't kept.</summary>
    private Dictionary<string, float[]> _houseVectors = [];

    /// <param name="House">The house's facts that matter, for everyone it's shared with.</param>
    public sealed record Relevant(List<(ProfileFact Fact, double Score)> Facts, List<(Topic Topic, double Score)> Topics,
        List<(HouseFact Fact, double Score)> House);

    private async Task<Dictionary<string, float[]>> HouseVectorsAsync(IReadOnlyList<HouseFact> facts, CancellationToken ct)
    {
        var had = _houseVectors;
        var missing = facts.Select(f => f.Text).Distinct().Where(t => !had.ContainsKey(t)).ToList();
        var made = new Dictionary<string, float[]>(had.Where(v => facts.Any(f => f.Text == v.Key)));
        foreach (var batch in missing.Chunk(32))
        {
            foreach (var (text, vector) in batch.Zip(await EmbedAsync([.. batch.Select(t => $"title: none | text: {t}")], ct)))
            {
                made[text] = vector;
            }
        }
        return _houseVectors = made;
    }

    /// <summary>
    /// Unpinned facts and topics relevant to <paramref name="query"/> (pinned facts are always in context anyway).
    /// </summary>
    public async Task<Relevant> FindAsync(string query, int maxFacts, int maxTopics, IReadOnlyCollection<long> excludeTopics,
        double minScore, CancellationToken ct)
    {
        var ofHouse = house?.All().Where(f => !f.Pinned).ToList() ?? [];
        try
        {
            await EnsureEmbeddedAsync(ct);
            var q = (await EmbedAsync([$"task: search result | query: {query}"], ct))[0];

            var facts = thread.ProfileFacts().Where(f => !f.Pinned).ToDictionary(f => f.Id);
            var factHits = thread.Embeddings(MemoryKind.Fact)
                .Where(e => facts.ContainsKey(e.Id))
                .Select(e => (Fact: facts[e.Id], Score: Dot(q, e.Vector)))
                .Where(x => x.Score >= minScore)
                .OrderByDescending(x => x.Score).Take(maxFacts).ToList();

            var topicScores = thread.Embeddings(MemoryKind.Topic)
                .Where(e => !excludeTopics.Contains(e.Id))
                .Select(e => (e.Id, Score: Dot(q, e.Vector)))
                .Where(x => x.Score >= minScore)
                .OrderByDescending(x => x.Score).Take(maxTopics).ToList();
            var topics = thread.TopicsByIds(topicScores.Select(t => t.Id)).ToDictionary(t => t.Id);
            var topicHits = topicScores.Where(t => topics.ContainsKey(t.Id)).Select(t => (topics[t.Id], t.Score)).ToList();

            var vectors = await HouseVectorsAsync(ofHouse, ct);
            var houseHits = ofHouse.Select(f => (Fact: f, Score: Dot(q, vectors[f.Text]))).Where(x => x.Score >= minScore)
                .OrderByDescending(x => x.Score).Take(maxFacts).ToList();

            return new Relevant(factHits, topicHits, houseHits);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Semantic search unavailable ({Message}); using keyword search.", ex.Message);
            var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 3).ToList();
            var facts = thread.ProfileFacts()
                .Where(f => !f.Pinned && words.Any(w => f.Text.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .Take(maxFacts).Select(f => (f, 0.0)).ToList();
            var topics = thread.SearchTopics(query, maxTopics).Where(t => !excludeTopics.Contains(t.Id)).Select(t => (t, 0.0)).ToList();
            return new Relevant(facts, topics,
                [.. ofHouse.Where(f => words.Any(w => f.Text.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(maxFacts).Select(f => (f, 0.0))]);
        }
    }

    // ---- what was retrieved (for tuning MemoryMinScore, SelfTuning) --------------------------------------------

    /// <summary>How far under the threshold a memory counts as a near miss (logged, not used).</summary>
    public const double NearMiss = 0.1;

    /// <summary>One memory considered for a reply: pulled into the context, or just under the threshold.</summary>
    /// <param name="Question">What was asked (context rows; for judging whether what came up was relevant).</param>
    public sealed record Retrieved(DateTimeOffset At, RetrievalPhase Phase, MemoryKind Kind, long Id, double Score, bool Included, string Question = "");

    /// <summary>How long what was considered is kept.</summary>
    private static readonly TimeSpan RetrievalsKept = TimeSpan.FromDays(90);

    /// <summary>
    /// Records what a request considered: each reply's automatic retrieval (near misses included), or what searchMemory
    /// found when the model had to look. Kept 90 days.
    /// </summary>
    /// <param name="question">What was asked (for a reply's context: kept so a later pass can judge whether what came up was relevant).</param>
    public void Log(RetrievalPhase phase, IEnumerable<(MemoryKind Kind, long Id, double Score, bool Included)> items, string question = "")
    {
        var at = DateTimeOffset.Now;
        var old = at - RetrievalsKept;
        using var db = LocalDb.Open(options);
        using var tx = db.Database.BeginTransaction();
        db.MemoryRetrievals.Where(r => r.At < old).ExecuteDelete();
        db.MemoryRetrievals.AddRange(items.Select(i => new MemoryRetrieval
        {
            At = at, Phase = phase, Kind = i.Kind, ItemId = i.Id, Score = Math.Round(i.Score, 4), Included = i.Included,
            Question = question.Length > 300 ? question[..300] : question,
        }));
        db.SaveChanges();
        tx.Commit();
    }

    /// <summary>Everything logged in the last <paramref name="days"/> days, oldest first.</summary>
    public List<Retrieved> Logged(int days)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        using var db = LocalDb.Open(options);
        return [.. db.MemoryRetrievals.Where(r => r.At >= since).OrderBy(r => r.At).ThenBy(r => r.Id)
            .Select(r => new Retrieved(r.At, r.Phase, r.Kind, r.ItemId, r.Score, r.Included, r.Question))];
    }

    /// <summary>Whether a memory that came up for a question was relevant to it (judged later, <see cref="SelfTuning"/>).</summary>
    public sealed record Judgement(DateTimeOffset At, MemoryKind Kind, long Id, bool Relevant);

    /// <summary>The judgements of the last <paramref name="days"/> days.</summary>
    public List<Judgement> Judgements(int days)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        using var db = LocalDb.Open(options);
        return [.. db.MemoryJudgements.Where(j => j.At >= since).Select(j => new Judgement(j.At, j.Kind, j.ItemId, j.Relevant))];
    }

    public void Judge(DateTimeOffset at, MemoryKind kind, long id, bool relevant)
    {
        using var db = LocalDb.Open(options);
        if (db.MemoryJudgements.Find(at, kind, id) is { } judged)
        {
            judged.Relevant = relevant;
        }
        else
        {
            db.MemoryJudgements.Add(new MemoryJudgement { At = at, Kind = kind, ItemId = id, Relevant = relevant });
        }
        db.SaveChanges();
    }

    /// <summary>
    /// What was asked when memories were retrieved at <paramref name="at"/>: the user's message saved just after (within 3
    /// minutes; it's saved once the reply is done). For retrievals logged before the question was.
    /// </summary>
    public string? QuestionAt(DateTimeOffset at) => thread.UserMessageAfter(at, TimeSpan.FromMinutes(3));

    /// <summary>A memory's text as it goes into a reply's context (a Notebook fact, or a topic's title and summary); null if gone.</summary>
    public string? Text(MemoryKind kind, long id) => kind == MemoryKind.Fact
        ? thread.ProfileFacts().FirstOrDefault(f => f.Id == id)?.Text
        : thread.TopicsByIds([id]).FirstOrDefault() is { } t ? $"{t.Title}: {t.Summary}" : null;

    /// <summary>Embeds any facts/topics that are new or were edited (their embedding was cleared).</summary>
    public async Task EnsureEmbeddedAsync(CancellationToken ct)
    {
        await _embedGate.WaitAsync(ct);
        try
        {
            var missing = thread.MissingEmbeddings();
            foreach (var batch in missing.Chunk(32))
            {
                var vectors = await EmbedAsync(batch.Select(m => $"title: none | text: {m.Text}").ToList(), ct);
                for (var i = 0; i < batch.Length; i++)
                {
                    thread.SetEmbedding(batch[i].Kind, batch[i].Id, vectors[i]);
                }
            }
            if (missing.Count > 0)
            {
                log.LogInformation("Embedded {Count} Notebook item(s).", missing.Count);
            }
        }
        finally
        {
            _embedGate.Release();
        }
    }

    /// <summary>
    /// Vectors for comparing items with each other (both sides embedded the same way, embeddinggemma's
    /// "sentence similarity" prompt), e.g. a new email against loops the user has judged.
    /// </summary>
    public Task<List<float[]>> EmbedForSimilarityAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        EmbedAsync(texts.Select(t => $"task: sentence similarity | query: {t}").ToList(), ct);

    /// <summary>Vectors for passages of what the user saved (<see cref="Captures"/>), embedded as documents with their title.</summary>
    public Task<List<float[]>> EmbedPassagesAsync(IReadOnlyList<(string Title, string Text)> passages, CancellationToken ct) =>
        EmbedAsync(passages.Select(p => $"title: {(p.Title.Length > 0 ? p.Title : "none")} | text: {p.Text}").ToList(), ct);

    /// <summary>A question's vector, to compare with <see cref="EmbedPassagesAsync"/>'s.</summary>
    public async Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) =>
        (await EmbedAsync([$"task: search result | query: {query}"], ct))[0];

    /// <summary>Cosine similarity of two unit vectors (0 if they came from different models).</summary>
    public static double Similarity(float[] a, float[] b) => Dot(a, b);

    public static byte[] ToBytes(float[] v)
    {
        var bytes = new byte[v.Length * sizeof(float)];
        Buffer.BlockCopy(v, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public static float[] FromBytes(byte[] bytes)
    {
        var v = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, v, 0, bytes.Length);
        return v;
    }

    /// <summary>Unit-length vectors from Ollama's /api/embed (so similarity is a dot product).</summary>
    private async Task<List<float[]>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken ct)
    {
        var http = httpFactory.CreateClient("ollama");
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var response = await http.PostAsJsonAsync("api/embed",
            new { model = options.EmbeddingModel, input = inputs, keep_alive = "30m" }, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        store.AddUsage(DateTime.Now, ModelCall.Ollama(Store.Jobs.Embeddings, options.EmbeddingModel, doc.RootElement, started.ElapsedMilliseconds));
        return doc.RootElement.GetProperty("embeddings").EnumerateArray().Select(e =>
        {
            var v = e.EnumerateArray().Select(x => x.GetSingle()).ToArray();
            var norm = MathF.Sqrt(v.Sum(x => x * x));
            if (norm > 0)
            {
                for (var i = 0; i < v.Length; i++)
                {
                    v[i] /= norm;
                }
            }
            return v;
        }).ToList();
    }

    private static double Dot(float[] a, float[] b)
    {
        if (a.Length != b.Length)
        {
            return 0;  // embedded with a different model; re-embed by clearing
        }
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
        {
            sum += a[i] * b[i];
        }
        return sum;
    }
}
