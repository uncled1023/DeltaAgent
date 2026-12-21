using System.Net;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What the History screen shows: an item's own history (with <see cref="Item"/>), or everything that fits.</summary>
public sealed record ChangeFilter(string By = "", string Kind = "", string Item = "", string? Place = null, string Text = "", DateOnly? Until = null)
{
    /// <summary>Whether whole groups are shown: with anything left out, undoing a group would undo what isn't shown too.</summary>
    public bool Whole => Kind.Length == 0 && Item.Length == 0 && Text.Length == 0 && Place is null && Until is null;
}

/// <summary>A page of changes; <see cref="Edge"/>: what to ask for the page before (null: there's none); Lost: places that didn't answer.</summary>
public sealed record ChangePage(IReadOnlyList<ChangePart> Parts, string? Edge, IReadOnlyList<string> Lost);

/// <summary>Delta said no, with more than words: what it answered (what changed since, for an undo).</summary>
public sealed class DeltaRefusedException(string message, HttpStatusCode status, JsonObject answer) : HttpRequestException(message, null, status)
{
    public JsonObject Answer { get; } = answer;
}

/// <summary>
/// The change log (the website's History page): Delta's own ("" as the place) and each workspace's, read together. Only live:
/// what changed is no use from memory when it's to be undone.
/// </summary>
public sealed partial class DeltaClient
{
    private const int ChangePageSize = 30;

    public async Task<ChangePage> GetChangesAsync(ChangeFilter filter, string? before = null, CancellationToken ct = default)
    {
        IReadOnlyList<string> places = filter.Place is { } one ? [one]
            : ["", .. (await GetPagePlacesAsync(true, ct))?.List.Select(p => p.Name) ?? []];
        before ??= filter.Until is { } last ? new DateTimeOffset(last.AddDays(1).ToDateTime(TimeOnly.MinValue)).ToUniversalTime().ToString("O") : "";
        var query = string.Join("&", new[]
        {
            ("take", $"{ChangePageSize}"), ("by", filter.By), ("kind", filter.Kind), ("item", filter.Item), ("q", filter.Text), ("before", before),
        }.Where(p => p.Item2.Length > 0).Select(p => $"{p.Item1}={Uri.EscapeDataString(p.Item2)}"));
        var pages = await Task.WhenAll(places.Select(async place =>
        {
            try
            {
                var answer = await SendLiveAsync(HttpMethod.Get, ChangePath(place, $"/changes?{query}"), null, ct);
                return (Place: place, Parts: (List<ChangePart>?)[.. GoalForm.Items(answer?["groups"]).Select(g => new ChangePart(place, g))]);
            }
            catch (Exception ex) when (ex is (HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested && places.Count > 1 && place.Length > 0)
            {
                return (Place: place, Parts: (List<ChangePart>?)null);  // out of touch: the rest is shown, and it's said
            }
        }));
        var edge = ChangeForm.Edge(pages.Select(p => (IReadOnlyList<ChangePart>)(p.Parts ?? [])), ChangePageSize);
        return new ChangePage([.. pages.SelectMany(p => p.Parts ?? [])], edge, [.. pages.Where(p => p.Parts is null).Select(p => p.Place)]);
    }

    /// <summary>The kinds of item the logs have (kind and title), by title; a place that doesn't answer isn't asked again.</summary>
    public async Task<IReadOnlyList<(string Key, string Title)>> GetChangeKindsAsync(CancellationToken ct = default)
    {
        var found = await Task.WhenAll(new[] { "" }.Concat((await GetPagePlacesAsync(false, ct))?.List.Select(p => p.Name) ?? []).Select(async place =>
        {
            try
            {
                return GoalForm.Items(await SendLiveAsync(HttpMethod.Get, ChangePath(place, "/changes/kinds"), null, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return [];
            }
        }));
        return [.. found.SelectMany(k => k).Select(k => ((string?)k["kind"] ?? "", (string?)k["title"] ?? "")).DistinctBy(k => k.Item1).OrderBy(k => k.Item2, StringComparer.CurrentCulture)];
    }

    /// <summary>What was asked, for the groups that came from a chat.</summary>
    public async Task<JsonObject> GetAskedAsync(IEnumerable<string> groups, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Get, $"/api/delta/changes/asked?groups={string.Join(',', groups.Take(200))}", null, ct) as JsonObject ?? [];

    /// <summary>
    /// Puts one change back, or a whole group's in one place. Answers how many, and what couldn't be. Throws
    /// <see cref="DeltaRefusedException"/> with <c>conflicts</c> when something changed since, unless <paramref name="force"/>.
    /// </summary>
    public async Task<JsonObject> UndoChangeAsync(string place, long id, bool force, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Post, ChangePath(place, $"/changes/{id}/revert"), new JsonObject { ["force"] = force }, ct) as JsonObject ?? [];

    public async Task<JsonObject> UndoChangesAsync(string place, string group, bool force, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Post, ChangePath(place, $"/changes/groups/{Uri.EscapeDataString(group)}/revert"), new JsonObject { ["force"] = force }, ct) as JsonObject ?? [];

    /// <summary>Erases an item's history for good, and the item too unless <paramref name="keepItem"/>.</summary>
    public Task EraseAsync(string place, string kind, string item, bool keepItem, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, ChangePath(place, "/changes/erase"), new JsonObject { ["kind"] = kind, ["item"] = item, ["keepItem"] = keepItem }, ct);

    private static string ChangePath(string place, string path) => place.Length == 0 ? $"/api/delta{path}" : In($"/api{path}", place);
}
