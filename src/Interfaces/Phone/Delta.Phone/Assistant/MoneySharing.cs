using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What the Money page says about accounts shared at home, from what Delta answers (/api/money-shares, /api/cashplan).</summary>
public static class MoneySharing
{
    public static bool AtHome(JsonObject? sharing, string? chosen) => (string?)sharing?["house"] is { Length: > 0 } house && chosen == house;

    /// <summary>Who else at home may see Money.</summary>
    public static List<string> With(JsonObject? sharing) => [.. (sharing?["with"] as JsonArray ?? []).Select(n => (string?)n ?? "").Where(n => n.Length > 0)];

    /// <summary>At home: which accounts count, and whose they are; null anywhere else.</summary>
    public static string? Counted(JsonObject? sharing, JsonObject? plan, string? chosen)
    {
        if (!AtHome(sharing, chosen) || plan?["shared"] is not JsonArray { Count: > 0 } shared)
        {
            return null;
        }
        var others = Workspaces.People(chosen, "money");
        var from = shared.OfType<JsonObject>().GroupBy(a => (string?)a["by"] ?? "")
            .Select(p => $"{Workspaces.And([.. p.Select(a => (string?)a["name"] ?? "")])} (from {others.FirstOrDefault(o => o.Id == p.Key)?.Name ?? "you"})");
        var synced = DateTimeOffset.TryParse((string?)plan["synced"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? $" As of {at.LocalDateTime:ddd MMM d}." : "";
        return $"Only accounts shared at home count here: {string.Join("; ", from)}.{synced}";
    }

    /// <summary>What the user shares from the chosen workspace (at home: from each of theirs), in words; none with nobody to share with.</summary>
    public static List<(JsonObject Workspace, string Title, string Details)> Mine(JsonObject? sharing, string? chosen)
    {
        var list = new List<(JsonObject, string, string)>();
        var all = (sharing?["workspaces"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var with = With(sharing);
        foreach (var w in all.Where(w => AtHome(sharing, chosen) || (string?)w["workspace"] == (chosen ?? (string?)all[0]["workspace"])))
        {
            var accounts = (w["accounts"] as JsonArray ?? []).OfType<JsonObject>().Where(a => (bool?)a["shared"] == true).ToList();
            List<string> picked = [.. accounts.Select(a => (string?)a["name"] ?? ""), .. (bool?)w["budget"]?["shared"] == true ? new[] { "the budget" } : []];
            if (picked.Count == 0 && with.Count == 0)
            {
                continue;
            }
            var twins = accounts.Where(a => (bool?)a["twin"] == true).Select(a => (string?)a["name"] ?? "").ToList();
            var who = with.Count > 0 ? $"Shared with {Workspaces.And(with)}" : "Shared at home, where nobody else may see Money now";
            list.Add((w, picked.Count > 0 ? $"{who}: {Workspaces.And(picked)}" : "None of your accounts are shared at home", string.Join(" ", new[]
            {
                picked.Count > 0 && (string?)sharing!["problem"] is { Length: > 0 } problem ? $"Not up to date there: {problem}" : (bool?)sharing!["moving"] == true ? "On its way…" : null,
                twins.Count > 0 ? $"Another account is called {Workspaces.And(twins)} too, so its transactions aren't shared until one is renamed in Monarch." : null,
                picked.Count > 0 ? "Tap to change it." : $"Tap to pick what {Workspaces.And(with)} can see. Everything else stays yours.",
            }.OfType<string>())));
        }
        return list;
    }
}
