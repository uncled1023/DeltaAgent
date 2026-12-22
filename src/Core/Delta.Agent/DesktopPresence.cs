using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace Delta.Agent;

/// <summary>Coarse ambient focus state reported by Windows Desktop (<c>POST /api/presence/desktop</c>; never window titles or screen contents).</summary>
[JsonConverter(typeof(CamelCaseEnum<DesktopFocusState>))]
public enum DesktopFocusState
{
    Available,
    InMeeting,
    Presenting,
    DeepFocus,
    Away,
}

public sealed record DesktopPresenceRequest(string? Device, string? State);

/// <summary>Latest ambient focus snapshot for one desktop device.</summary>
public sealed record DesktopPresenceSnapshot(string Device, DesktopFocusState State, DateTimeOffset Updated);

/// <summary>
/// Tracks coarse desktop focus/meeting presence so <see cref="Proactive"/> can hold non-urgent nudges while the user is
/// <see cref="DesktopFocusState.InMeeting"/> or <see cref="DesktopFocusState.Presenting"/> and deliver them once free.
/// Expires stale signals after 5 minutes without a heartbeat.
/// </summary>
public sealed class DesktopPresence
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, DesktopPresenceSnapshot> _devices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The hub's routes: what a PC reports, and what Today and the sidebar show.</summary>
    public static void Map(RouteGroupBuilder api)
    {
        // No PC has said anything lately: the state is null, not "available", which nothing knows.
        api.MapGet("/presence/desktop", (DesktopPresence presence) => Results.Ok(new
        {
            state = presence.All() is { Count: > 0 } ? presence.CurrentState() : (DesktopFocusState?)null,
            holdingNonUrgent = presence.ShouldHoldNonUrgent(),
            devices = presence.All(),
        }));

        api.MapPost("/presence/desktop", (DesktopPresenceRequest req, DesktopPresence presence) =>
        {
            var state = EnumText.Parse<DesktopFocusState>(req.State) ?? DesktopFocusState.Available;
            var snap = presence.Report(req.Device ?? "desktop", state);
            return Results.Ok(new { ok = true, snap.Device, snap.State, holdingNonUrgent = presence.ShouldHoldNonUrgent() });
        });
    }

    public DesktopPresenceSnapshot Report(string device, DesktopFocusState state, DateTimeOffset? now = null)
    {
        var key = string.IsNullOrWhiteSpace(device) ? "desktop" : device.Trim();
        var snap = new DesktopPresenceSnapshot(key, state, now ?? DateTimeOffset.Now);
        _devices[key] = snap;
        return snap;
    }

    /// <summary>Strongest active non-stale desktop focus state across connected PCs.</summary>
    public DesktopFocusState CurrentState(DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.Now;
        var active = _devices.Values.Where(v => currentTime - v.Updated <= StaleAfter).ToList();
        if (active.Count == 0)
        {
            return DesktopFocusState.Available;
        }
        if (active.Any(a => a.State == DesktopFocusState.Presenting))
        {
            return DesktopFocusState.Presenting;
        }
        if (active.Any(a => a.State == DesktopFocusState.InMeeting))
        {
            return DesktopFocusState.InMeeting;
        }
        if (active.Any(a => a.State == DesktopFocusState.DeepFocus))
        {
            return DesktopFocusState.DeepFocus;
        }
        if (active.All(a => a.State == DesktopFocusState.Away))
        {
            return DesktopFocusState.Away;
        }
        return DesktopFocusState.Available;
    }

    /// <summary>True when non-urgent nudges should be held until the user finishes a meeting or presentation.</summary>
    public bool ShouldHoldNonUrgent(DateTimeOffset? now = null) =>
        CurrentState(now) is DesktopFocusState.InMeeting or DesktopFocusState.Presenting;

    public List<DesktopPresenceSnapshot> All(DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.Now;
        return [.. _devices.Values.Where(v => currentTime - v.Updated <= StaleAfter).OrderBy(v => v.Device)];
    }
}
