using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// Notes: what the user saves to keep (Delta's Captures): meetings, conversations, notes, documents, photos and recordings.
/// Files go up in 4 MB pieces (the reverse proxy takes 5 MB a request), each piece retried, then saved; Delta reads them.
/// They're a workspace's: the chosen one's (<see cref="ChosenWorkspace"/>), or the one named (a note another workspace's item
/// came from).
/// </summary>
public sealed partial class DeltaClient
{
    private const int UploadPiece = 4 * 1024 * 1024;

    /// <summary>A notes page's path, in <paramref name="workspace"/> or else the chosen one.</summary>
    private async Task<string> NotesAsync(string path, string? workspace, CancellationToken ct) =>
        workspace is not null ? In(path, workspace) : await EngineAsync(path, ct);

    /// <summary>Newest first; kind (meeting, conversation, note, document, photo) or a few words narrow it.</summary>
    public async Task<JsonArray> GetNotesAsync(string? kind = null, string? q = null, CancellationToken ct = default)
    {
        var query = $"/api/captures?max=200{(kind is { Length: > 0 } ? $"&kind={kind}" : "")}{(q is { Length: > 0 } ? $"&q={Uri.EscapeDataString(q)}" : "")}";
        var all = await WithHouseNotesAsync(async w => await SendAsync(HttpMethod.Get, await NotesAsync(query, w, ct), null, ct) as JsonArray ?? [], ct);
        return Sorted(all, c => DateTimeOffset.TryParse((string?)c["at"], System.Globalization.CultureInfo.InvariantCulture, out var at) ? at.ToUnixTimeSeconds() : 0);
    }

    /// <summary>Passages matching by meaning, best first ({captureId, kind, title, at, start, text, score}).</summary>
    public async Task<JsonArray> SearchNotesAsync(string q, CancellationToken ct = default) =>
        Sorted(await WithHouseNotesAsync(async w =>
            await SendLiveAsync(HttpMethod.Get, await NotesAsync($"/api/captures/search?q={Uri.EscapeDataString(q)}", w, ct), null, ct) as JsonArray ?? [], ct),
            hit => (double?)hit["score"] ?? 0);

    private static JsonArray Sorted(JsonArray notes, Func<JsonNode, double> by) =>
        [.. notes.OfType<JsonNode>().OrderByDescending(by).Select(n => n.DeepClone())];

    /// <summary>One note: {capture, text, items}.</summary>
    public async Task<JsonObject?> GetNoteAsync(long id, string? workspace = null, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Get, await NotesAsync($"/api/captures/{id}", workspace, ct), null, ct) as JsonObject;

    /// <summary>Saves typed or spoken text (a note, or a transcript copied from Zoom).</summary>
    public async Task<JsonObject> AddNoteTextAsync(string text, string? note = null, CancellationToken ct = default) =>
        (JsonObject)(await SendLiveAsync(HttpMethod.Post, await NotesAsync("/api/captures", null, ct),
            new JsonObject { ["text"] = text, ["note"] = note, ["source"] = "phone", ["at"] = DateTimeOffset.Now.ToString("o") }, ct))!;

    /// <summary>
    /// Sends a file in pieces and saves it. <paramref name="at"/>: when it happened (a recording: when it started).
    /// <paramref name="progress"/> gets the share sent so far (0–1). <paramref name="workspace"/>: whose notes; none: the chosen one's.
    /// </summary>
    public async Task<JsonObject> AddNoteFileAsync(Stream file, long length, string fileName, string? mediaType, string? note = null,
        DateTimeOffset? at = null, IProgress<double>? progress = null, string? workspace = null, CancellationToken ct = default)
    {
        await GetPagePlacesAsync(false, ct);
        var where = workspace ?? ChosenWorkspace;
        var upload = await UploadAsync("/api/captures/uploads", file, length, progress, ct, where);
        return (JsonObject)(await SendLiveAsync(HttpMethod.Post, In("/api/captures", where), new JsonObject
        {
            ["upload"] = upload, ["fileName"] = fileName, ["mediaType"] = mediaType, ["note"] = note, ["source"] = "phone",
            ["at"] = (at ?? DateTimeOffset.Now).ToString("o"),
        }, ct))!;
    }

    /// <summary>A note sealed for a workspace (Sealed.SendNoteAsync), with its encrypted file's upload when it has one.</summary>
    public Task SendToWorkspaceAsync(string workspace, JsonNode envelope, string? upload, CancellationToken ct = default) =>
        SendLiveAsync(HttpMethod.Post, $"/api/workspaces/{Uri.EscapeDataString(workspace)}/inbound",
            new JsonObject { ["envelope"] = envelope, ["upload"] = upload }, ct);

    /// <summary>Sends a file in pieces to <paramref name="path"/> (Delta's notes, or a workspace's queue); returns the upload's id.</summary>
    /// <param name="workspace">For a workspace's notes: the one it goes to (none: Delta's default, or a queue on Delta).</param>
    public async Task<string> UploadAsync(string path, Stream file, long length, IProgress<double>? progress = null, CancellationToken ct = default,
        string? workspace = null)
    {
        var upload = (string?)(await SendLiveAsync(HttpMethod.Post, In(path, workspace), null, ct))?["id"]
            ?? throw new HttpRequestException("Delta didn't start the upload.");
        var buffer = new byte[UploadPiece];
        long sent = 0;
        while (true)
        {
            var read = 0;
            while (read < buffer.Length && await file.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct) is var n and > 0)
            {
                read += n;
            }
            if (read == 0)
            {
                break;
            }
            var piece = buffer[..read];
            var offset = sent;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var response = await SendRawAsync(baseUrl => new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}{In($"{path}/{upload}?offset={offset}", workspace)}")
                    {
                        Content = new ByteArrayContent(piece) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } },
                    }, ct);
                    break;
                }
                catch (Exception ex) when (attempt < 4 && ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);  // a dropped connection: the same piece again (Delta ignores a repeat)
                }
            }
            sent += read;
            progress?.Report(length > 0 ? Math.Min(1, (double)sent / length) : 0);
        }
        return upload;
    }

    /// <summary>Changes: title, kind, me (which speaker is the user), eventTitle/eventStart or noEvent, note. Some make Delta read it again.</summary>
    public async Task<JsonObject?> EditNoteAsync(long id, JsonObject changes, string? workspace = null, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Put, await NotesAsync($"/api/captures/{id}", workspace, ct), changes, ct) as JsonObject;

    public async Task RereadNoteAsync(long id, string? workspace = null, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Post, await NotesAsync($"/api/captures/{id}/reread", workspace, ct), null, ct);

    public async Task DeleteNoteAsync(long id, string? workspace = null, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Delete, await NotesAsync($"/api/captures/{id}", workspace, ct), null, ct);

    /// <summary>Calendar events around a time, to say which one a meeting was ({title, start, end}).</summary>
    public async Task<JsonArray> NoteEventsAsync(DateTimeOffset at, string? workspace = null, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Get, await NotesAsync($"/api/captures/events?at={Uri.EscapeDataString(at.ToString("o"))}", workspace, ct), null, ct)
            as JsonArray ?? [];

    /// <summary>The note's file (a photo, a recording), downloaded.</summary>
    public async Task<byte[]> GetNoteFileAsync(long id, string? workspace = null, CancellationToken ct = default)
    {
        var path = await NotesAsync($"/api/captures/{id}/file", workspace, ct);
        using var response = await SendRawAsync(baseUrl => new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{path}"), ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }
}
