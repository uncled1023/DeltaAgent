using System.ComponentModel.DataAnnotations;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A local model address that isn't answering, and since when (the first check it failed, kept across restarts).</summary>
public sealed record LocalModelDown([property: Key] string Url, DateTimeOffset Since);

/// <summary>
/// Whether the local models this process depends on (<see cref="DeltaOptions.LocalModels"/>: Ollama, for embeddings and a
/// workspace's local model) answer. When one stops, search falls back to words and a local model's work waits, quietly: so
/// this checks each every few minutes and keeps when it stopped answering. Delta says so itself (Today, Settings → Check), and
/// a workspace's goes in its health record (<see cref="Picture.HealthProjector"/>) for Delta to say. No local model, nothing
/// to check.
/// </summary>
public sealed class LocalModelWatch(DeltaOptions options, IHttpClientFactory http, ILogger<LocalModelWatch> log) : BackgroundService
{
    /// <summary>
    /// How often each address is checked, how long one may take to answer, and how long it must go unanswered before it's
    /// said: a workspace busy catching up can miss one check without the model being out (it once said so of a model that
    /// answered in a tenth of a second), and an outage worth telling the user about lasts far longer.
    /// </summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(2), Timeout = TimeSpan.FromSeconds(15), DownAfter = TimeSpan.FromMinutes(6);

    private readonly Lock _gate = new();
    private Dictionary<string, DateTimeOffset>? _down;

    /// <summary>The addresses already said to be down in the log (once each, until they answer again).</summary>
    private readonly HashSet<string> _said = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The addresses checked now that haven't answered for <see cref="DownAfter"/> or longer, with since when.
    /// </summary>
    /// <param name="now">The time to judge by (the tests' clock; else now).</param>
    public IReadOnlyList<LocalModelDown> Down(DateTimeOffset? now = null)
    {
        var watched = options.LocalModels();
        var at = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            return [.. Load().Where(d => watched.Contains(d.Key, StringComparer.OrdinalIgnoreCase) && at - d.Value >= DownAfter)
                .OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => new LocalModelDown(d.Key, d.Value))];
        }
    }

    /// <summary>
    /// Checks every address once: one that answers is cleared, one that doesn't keeps the first time it didn't, and is said
    /// in the log once it has gone <see cref="DownAfter"/> without answering.
    /// </summary>
    /// <param name="now">The time of this check (the tests' clock; else now).</param>
    public async Task CheckAsync(CancellationToken ct, DateTimeOffset? now = null)
    {
        foreach (var url in options.LocalModels())
        {
            var why = await WhyNotAsync(url, ct);
            var at = now ?? DateTimeOffset.UtcNow;
            lock (_gate)
            {
                var down = Load();
                if (why is null)
                {
                    if (down.Remove(url))
                    {
                        using var db = LocalDb.Open(options);
                        db.LocalModelsDown.Where(d => d.Url == url).ExecuteDelete();
                        if (_said.Remove(url))
                        {
                            log.LogInformation("The local model at {Url} answers again.", url);
                        }
                    }
                    continue;
                }
                if (!down.TryGetValue(url, out var since))
                {
                    down[url] = at;
                    using var db = LocalDb.Open(options);
                    db.LocalModelsDown.Add(new LocalModelDown(url, at));
                    db.SaveChanges();
                    log.LogInformation("The local model at {Url} didn't answer ({Why}); it's said if that lasts {Minutes} minutes.", url, why,
                        DownAfter.TotalMinutes);
                }
                else if (at - since >= DownAfter && _said.Add(url))
                {
                    log.LogWarning("The local model at {Url} isn't answering ({Why}), since {Since:t}.", url, why, since.ToLocalTime());
                }
            }
        }
    }

    /// <summary>
    /// Why Ollama at <paramref name="url"/> didn't answer within <see cref="Timeout"/>; null when it did. It's asked its version,
    /// which it answers at once whatever it's doing: its list of models (api/tags) reads every model's files, and while a
    /// model of several GB loads that took minutes, with Ollama answering all along, so it was said to be down when it wasn't.
    /// </summary>
    private async Task<string?> WhyNotAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await http.CreateClient().GetAsync($"{url.TrimEnd('/')}/api/version", timeout.Token);
            return response.IsSuccessStatusCode ? null : $"it answered {(int)response.StatusCode}";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or UriFormatException)
        {
            return ex.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"no answer within {Timeout.TotalSeconds:0} seconds";
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Checking the local models failed: {Message}", ex.Message);
                }
                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    // ---- storage (delta.db) --------------------------------------------------------------------

    /// <summary>What's down, read once and kept up to date as it changes.</summary>
    private Dictionary<string, DateTimeOffset> Load()
    {
        if (_down is not null)
        {
            return _down;
        }
        using var db = LocalDb.Open(options);
        return _down = db.LocalModelsDown.AsNoTracking().ToDictionary(d => d.Url, d => d.Since, StringComparer.OrdinalIgnoreCase);
    }
}
