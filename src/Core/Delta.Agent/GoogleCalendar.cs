using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces.Spoke;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// A proactive calendar block created and owned by Delta (<see cref="EngineDb.ManagedCalendarBlocks"/>). Tracking by
/// <see cref="SourceKey"/> lets Delta cleanly move or delete ONLY its own blocks (e.g., when a flight moves or meeting cancels),
/// never mutating user-created events without an explicit request.
/// </summary>
[Microsoft.EntityFrameworkCore.Index(nameof(SourceKey), IsUnique = true)]
[Logged("calendarBlock", "Calendar block", nameof(Title), Quiet = [nameof(Updated)],
    Fixed = "It's on your calendar: change it there.")]
public sealed class ManagedCalendarBlock
{
    public long Id { get; set; }

    /// <summary>Logical source key (e.g. <c>flight:UA123</c>, <c>prep:loop:42</c>, <c>insight:9</c>).</summary>
    public required string SourceKey { get; set; }

    public string CalendarId { get; set; } = "primary";

    public required string GoogleEventId { get; set; }

    public required string Title { get; set; }

    public DateTime Start { get; set; }

    public DateTime End { get; set; }

    public DateTimeOffset Updated { get; set; }
}

/// <summary>
/// Direct personal Google Calendar OAuth connector, modeled on <see cref="GoogleWork"/> (user's own Google Cloud Desktop/Web
/// OAuth client, refresh token in <c>&lt;data&gt;</c> secrets). Supports reading events, creating/updating/deleting events, RSVP,
/// and tracking Delta-managed proactive blocks via <see cref="ManagedCalendarBlock"/> + Google extended properties
/// (<c>deltaManaged=true</c>). Home Assistant calendar remains active as a seamless fallback when not connected.
/// </summary>
public sealed class GoogleCalendar
{
    public const string ClientSecret = "google-calendar-client";
    public const string RefreshSecret = "google-calendar-refresh";
    public const string ApiBase = "https://www.googleapis.com/calendar/v3";

    public static readonly string[] Scopes =
    [
        "openid",
        "email",
        "https://www.googleapis.com/auth/calendar.events",
        "https://www.googleapis.com/auth/calendar.readonly",
    ];

    private readonly DeltaOptions _options;
    private readonly HttpClient _http;
    private readonly TimeZoneInfo _zone;
    private readonly ILogger<GoogleCalendar>? _log;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private (string Token, DateTimeOffset Expires)? _access;

    public GoogleCalendar(DeltaOptions options, HttpClient? http = null, ILogger<GoogleCalendar>? log = null)
    {
        _options = options;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);
        _log = log;
    }

    /// <summary>True when both OAuth client config and refresh token are present.</summary>
    public bool Connected =>
        GoogleWork.Client.From(_options.ReadSecret(ClientSecret)) is not null
        && _options.ReadSecret(RefreshSecret) is { Length: > 0 };

    /// <summary>Lists events in <c>[from, to)</c> (local time) from the user's primary (or specified) Google Calendar.</summary>
    public async Task<List<CalendarEvent>> ListEventsAsync(DateTime from, DateTime to, CancellationToken ct, string calendarId = "primary")
    {
        var token = await AccessTokenAsync(ct);
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(from, DateTimeKind.Unspecified), _zone);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(to, DateTimeKind.Unspecified), _zone);
        var url = $"{ApiBase}/calendars/{Uri.EscapeDataString(calendarId)}/events"
            + $"?singleEvents=true&orderBy=startTime"
            + $"&timeMin={Uri.EscapeDataString(fromUtc.ToString("o", CultureInfo.InvariantCulture))}"
            + $"&timeMax={Uri.EscapeDataString(toUtc.ToString("o", CultureInfo.InvariantCulture))}";

        var list = new List<CalendarEvent>();
        for (string? page = null; ;)
        {
            using var req = Authorized(HttpMethod.Get, page is null ? url : $"{url}&pageToken={Uri.EscapeDataString(page)}", token);
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(ct);
            list.AddRange(ParseEventList(body, calendarId, _zone));
            // Google gives so many at a time: a busy half year is several pages.
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("nextPageToken", out var next) || next.GetString() is not { Length: > 0 } more || more == page)
            {
                return CalendarReader.Distinct(list);
            }
            page = more;
        }
    }

    /// <summary>Creates a Google Calendar event and returns its Google Event ID.</summary>
    public async Task<string> CreateEventAsync(string summary, DateTime start, DateTime end, string? location = null,
        string? description = null, string calendarId = "primary", string? managedSourceKey = null, CancellationToken ct = default)
    {
        var token = await AccessTokenAsync(ct);
        var payload = BuildEventBody(summary, start, end, location, description, _zone, managedSourceKey);
        var url = $"{ApiBase}/calendars/{Uri.EscapeDataString(calendarId)}/events";
        using var req = Authorized(HttpMethod.Post, url, token, payload);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("id").GetString() ?? throw new InvalidOperationException("Google Calendar returned no event id.");
    }

    /// <summary>Updates an existing Google Calendar event via PATCH.</summary>
    public async Task<bool> UpdateEventAsync(string eventId, string? summary = null, DateTime? start = null, DateTime? end = null,
        string? location = null, string? description = null, string calendarId = "primary", CancellationToken ct = default)
    {
        var token = await AccessTokenAsync(ct);
        var body = new JsonObject();
        if (summary is { Length: > 0 })
        {
            body["summary"] = summary;
        }
        if (start is { } s)
        {
            body["start"] = TimedPoint(s, _zone);
        }
        if (end is { } e)
        {
            body["end"] = TimedPoint(e, _zone);
        }
        if (location is not null)
        {
            body["location"] = location;
        }
        if (description is not null)
        {
            body["description"] = description;
        }
        var url = $"{ApiBase}/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}";
        using var req = Authorized(HttpMethod.Patch, url, token, body);
        using var resp = await _http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    /// <summary>Deletes a Google Calendar event by ID.</summary>
    public async Task<bool> DeleteEventAsync(string eventId, string calendarId = "primary", CancellationToken ct = default)
    {
        var token = await AccessTokenAsync(ct);
        var url = $"{ApiBase}/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}";
        using var req = Authorized(HttpMethod.Delete, url, token);
        using var resp = await _http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.NotFound;
    }

    /// <summary>RSVPs to an event ("accepted", "declined", or "tentative") for the signed-in attendee.</summary>
    public async Task<bool> RespondToEventAsync(string eventId, string responseStatus, string? selfEmail = null,
        string calendarId = "primary", CancellationToken ct = default)
    {
        var status = responseStatus.Trim().ToLowerInvariant();
        if (status is not ("accepted" or "declined" or "tentative"))
        {
            throw new ArgumentException("responseStatus must be accepted, declined, or tentative.");
        }
        var email = selfEmail ?? _options.You.Emails.FirstOrDefault() ?? _options.MailAccounts.FirstOrDefault()?.Address ?? "";
        if (email.Length == 0)
        {
            return false;
        }
        var token = await AccessTokenAsync(ct);
        var body = new JsonObject
        {
            ["attendees"] = new JsonArray(new JsonObject { ["email"] = email, ["responseStatus"] = status }),
        };
        var url = $"{ApiBase}/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}";
        using var req = Authorized(HttpMethod.Patch, url, token, body);
        using var resp = await _http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    // ---- Delta-managed proactive calendar blocks (travel buffers, prep, recovery) ---------------------------

    /// <summary>
    /// Creates or moves a Delta-managed calendar block identified by <paramref name="sourceKey"/>. Tagged with
    /// <c>extendedProperties.private.deltaManaged=true</c> so Delta only ever updates or deletes its own blocks.
    /// </summary>
    public async Task<ManagedCalendarBlock?> UpsertManagedBlockAsync(string sourceKey, string title, DateTime start, DateTime end,
        string? location = null, string? description = null, CancellationToken ct = default, string calendarId = "primary")
    {
        if (!_options.Engine)
        {
            return null;
        }
        ManagedCalendarBlock? existing;
        using (var db = EngineDb.Open(_options))
        {
            existing = db.ManagedCalendarBlocks.AsNoTracking().FirstOrDefault(b => b.SourceKey == sourceKey);
        }

        if (existing is not null)
        {
            var updated = await UpdateEventAsync(existing.GoogleEventId, title, start, end, location, description, existing.CalendarId, ct);
            if (updated)
            {
                using var db = EngineDb.Open(_options);
                var row = db.ManagedCalendarBlocks.Find(existing.Id)!;
                (row.Title, row.Start, row.End, row.Updated) = (title, start, end, DateTimeOffset.Now);
                db.SaveChanges();
                return row;
            }
        }

        var eventId = await CreateEventAsync(title, start, end, location, description ?? "Managed by Delta", calendarId, sourceKey, ct);
        using (var db = EngineDb.Open(_options))
        {
            var row = db.ManagedCalendarBlocks.FirstOrDefault(b => b.SourceKey == sourceKey);
            if (row is null)
            {
                row = new ManagedCalendarBlock
                {
                    SourceKey = sourceKey,
                    CalendarId = calendarId,
                    GoogleEventId = eventId,
                    Title = title,
                    Start = start,
                    End = end,
                    Updated = DateTimeOffset.Now,
                };
                db.ManagedCalendarBlocks.Add(row);
            }
            else
            {
                (row.CalendarId, row.GoogleEventId, row.Title, row.Start, row.End, row.Updated) = (calendarId, eventId, title, start, end, DateTimeOffset.Now);
            }
            db.SaveChanges();
            return row;
        }
    }

    /// <summary>Removes ONLY Delta's own tracked calendar block for <paramref name="sourceKey"/>.</summary>
    public async Task<bool> RemoveManagedBlockAsync(string sourceKey, CancellationToken ct = default)
    {
        if (!_options.Engine)
        {
            return false;
        }
        ManagedCalendarBlock? existing;
        using (var db = EngineDb.Open(_options))
        {
            existing = db.ManagedCalendarBlocks.AsNoTracking().FirstOrDefault(b => b.SourceKey == sourceKey);
        }
        if (existing is null)
        {
            return false;
        }
        var deleted = await DeleteEventAsync(existing.GoogleEventId, existing.CalendarId, ct);
        if (deleted)
        {
            using var db = EngineDb.Open(_options);
            db.ManagedCalendarBlocks.Where(b => b.Id == existing.Id).ExecuteDelete();
        }
        return deleted;
    }

    public List<ManagedCalendarBlock> ManagedBlocks()
    {
        if (!_options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(_options);
        return [.. db.ManagedCalendarBlocks.AsNoTracking().OrderBy(b => b.Start)];
    }

    // ---- helpers (pure & unit-testable) ---------------------------------------------------------------------

    public static JsonObject BuildEventBody(string summary, DateTime start, DateTime end, string? location, string? description,
        TimeZoneInfo zone, string? managedSourceKey = null)
    {
        var obj = new JsonObject
        {
            ["summary"] = summary,
            ["start"] = TimedPoint(start, zone),
            ["end"] = TimedPoint(end, zone),
        };
        if (!string.IsNullOrWhiteSpace(location))
        {
            obj["location"] = location;
        }
        if (!string.IsNullOrWhiteSpace(description))
        {
            obj["description"] = description;
        }
        if (!string.IsNullOrWhiteSpace(managedSourceKey))
        {
            obj["extendedProperties"] = new JsonObject
            {
                ["private"] = new JsonObject
                {
                    ["deltaManaged"] = "true",
                    ["deltaSourceKey"] = managedSourceKey,
                },
            };
        }
        return obj;
    }

    public static List<CalendarEvent> ParseEventList(string json, string calendarId, TimeZoneInfo zone)
    {
        var list = new List<CalendarEvent>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return list;
        }
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("status", out var st) && st.GetString() == "cancelled")
            {
                continue;
            }
            if (!item.TryGetProperty("start", out var startEl) || !item.TryGetProperty("end", out var endEl))
            {
                continue;
            }
            var (start, allDay) = ParseGoogleTime(startEl, zone);
            var (end, _) = ParseGoogleTime(endEl, zone);
            if (start is null)
            {
                continue;
            }
            var summary = item.TryGetProperty("summary", out var sumEl) ? sumEl.GetString() ?? "" : "";
            var location = item.TryGetProperty("location", out var locEl) ? (locEl.GetString() ?? "").Trim() : "";
            var description = item.TryGetProperty("description", out var descEl) ? (descEl.GetString() ?? "").Trim() : "";
            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            list.Add(new CalendarEvent(summary, start.Value, end ?? start.Value, allDay, location, description, $"google:{calendarId}")
            {
                Gid = id,
            });
        }
        return CalendarReader.Distinct(list);
    }

    private static (DateTime? Time, bool AllDay) ParseGoogleTime(JsonElement el, TimeZoneInfo zone)
    {
        if (el.TryGetProperty("date", out var dEl) && DateOnly.TryParse(dEl.GetString(), CultureInfo.InvariantCulture, out var d))
        {
            return (d.ToDateTime(TimeOnly.MinValue), true);
        }
        if (el.TryGetProperty("dateTime", out var dtEl) && DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return (TimeZoneInfo.ConvertTime(dto, zone).DateTime, false);
        }
        return (null, false);
    }

    private static JsonObject TimedPoint(DateTime local, TimeZoneInfo zone)
    {
        var dto = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone.GetUtcOffset(local));
        return new JsonObject
        {
            ["dateTime"] = dto.ToString("o", CultureInfo.InvariantCulture),
            ["timeZone"] = zone.Id,
        };
    }

    private async Task<string> AccessTokenAsync(CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_access is { } cached && cached.Expires > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return cached.Token;
            }
            var client = GoogleWork.Client.From(_options.ReadSecret(ClientSecret))
                ?? throw new InvalidOperationException("Google Calendar OAuth client is not configured.");
            var refresh = _options.ReadSecret(RefreshSecret)
                ?? throw new InvalidOperationException("Google Calendar is not signed in.");

            using var req = new HttpRequestMessage(HttpMethod.Post, GoogleWork.TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = client.Id,
                    ["client_secret"] = client.Secret,
                    ["refresh_token"] = refresh,
                    ["grant_type"] = "refresh_token",
                }),
            };
            using var resp = await _http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var err = GoogleWork.ErrorOf(text, resp.StatusCode);
                _log?.LogWarning("Google Calendar token refresh failed: {Error}", err);
                throw new HttpRequestException($"Google Calendar token refresh failed: {err}");
            }
            using var doc = JsonDocument.Parse(text);
            var token = doc.RootElement.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("No access_token returned.");
            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3600;
            _access = (token, DateTimeOffset.UtcNow.AddSeconds(expiresIn));
            return token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string url, string token, JsonObject? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        return req;
    }
}
