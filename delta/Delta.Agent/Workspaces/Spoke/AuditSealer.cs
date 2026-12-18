using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The audit log on the user's devices (docs/orchestrator.md, "Enforcement"): each day's entries (what Delta asked and what
/// crossed back, every job and what it sent, what came in) sealed as one item for the approved devices, which list and
/// open them; Delta keeps them and can't read them. A day is sealed again when it changes, or when the devices do.
/// </summary>
public sealed class AuditSealer(WorkspaceInstance instance, WorkspaceStore store, CardSealer cards)
{
    /// <summary>The days kept up to date: today and yesterday (an older one doesn't change).</summary>
    public const int Days = 2;

    /// <summary>The most entries a day's item holds (the newest).</summary>
    public const int MaxEntries = 300;

    public static string Ref(string workspace, DateOnly day) => $"{workspace}:audit-{day:yyyyMMdd}";

    /// <summary>The days whose log changed (or whose devices did), sealed; send each, then <see cref="WorkspaceStore.MarkAuditSealed"/>.</summary>
    public List<(DateOnly Day, string Hash, SealedEnvelope Envelope)> Changed(DateTimeOffset now)
    {
        var list = new List<(DateOnly, string, SealedEnvelope)>();
        if (cards.Recipients is not { } recipients)
        {
            return list;
        }
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        for (var i = 0; i < Days; i++)
        {
            var day = today.AddDays(-i);
            var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), now.Offset);
            var entries = store.AuditBetween(from, from.AddDays(1));
            if (entries.Count == 0)
            {
                continue;
            }
            var plaintext = Card(day, entries);
            var hash = Convert.ToHexString(SHA256.HashData([.. plaintext, .. Encoding.UTF8.GetBytes(recipients)]))[..32];
            if (store.AuditSealed(day) == hash || cards.Seal(Ref(instance.Name, day), plaintext) is not { } envelope)
            {
                continue;
            }
            list.Add((day, hash, envelope));
        }
        return list;
    }

    /// <summary>A day's log as a card: what Delta asked and exactly what crossed back, and what came in, each with its time.</summary>
    public static byte[] Card(DateOnly day, IReadOnlyList<AuditEntry> entries)
    {
        var lines = new List<string>();
        foreach (var e in entries.TakeLast(MaxEntries))
        {
            var at = e.At.ToLocalTime().ToString("h:mm tt", CultureInfo.InvariantCulture);
            if (e.AskId is null)
            {
                lines.Add($"- **{at}** came in: {e.Question}: {Clip(e.ForDelta)}");
                continue;
            }
            var crossed = e.ForDelta.Length > 0 ? $"\"{Clip(e.ForDelta)}\"" : "nothing";
            lines.Add($"- **{at}** Delta asked: \"{Clip(e.Question)}\"\n  To Delta ({e.Outcome.Text()}): {crossed}"
                + (e.Reasons.Count > 0 ? $"\n  Held for: {Clip(string.Join("; ", e.Reasons))}" : "")
                + (e.Ref is not null ? "\n  The full answer went to your devices." : ""));
        }
        var asked = entries.Count(e => e.AskId is not null);
        return Encoding.UTF8.GetBytes(new JsonObject
        {
            ["title"] = $"What crossed on {day.ToString("ddd MMM d", CultureInfo.InvariantCulture)}",
            ["body"] = string.Join("\n", lines),
            ["fields"] = new JsonArray(
                new JsonObject { ["label"] = "Asked", ["value"] = asked.ToString(CultureInfo.InvariantCulture) },
                new JsonObject { ["label"] = "Came in", ["value"] = (entries.Count - asked).ToString(CultureInfo.InvariantCulture) }),
        }.ToJsonString());
    }

    private static string Clip(string text) => text.Length <= 600 ? text : text[..600] + "…";
}
