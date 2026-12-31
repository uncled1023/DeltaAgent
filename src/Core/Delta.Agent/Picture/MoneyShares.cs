using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>An account, or the budget, the user shares with the house: chosen by them on the Money page, never by the model.</summary>
[Logged("moneyShare", "Money shared at home", nameof(Name))]
[Index(nameof(Workspace), nameof(AccountId), IsUnique = true)]
public sealed class StoredMoneyShare
{
    [Key]
    public long Id { get; set; }

    /// <summary>The user's own workspace that has it.</summary>
    public string Workspace { get; set; } = "";

    /// <summary>The account's id in Monarch; "" for the budget.</summary>
    public string AccountId { get; set; } = "";

    /// <summary>What it was called when it was shared.</summary>
    public string Name { get; set; } = "";
}

/// <summary>What's shared from one workspace from now on, all of it.</summary>
public sealed record MoneyShareRequest(string? Workspace, List<string>? Accounts, bool Budget = false);

/// <summary>
/// The user's accounts shared with the house (docs/architecture/household.md, "Money"): their Monarch stays in their own
/// workspace, and the house has a copy of each account they picked that follows it. This is their Delta's side: it keeps what
/// they picked, and carries what's new from the one to the other, a month of an account at a time. Neither workspace knows of the other.
/// </summary>
public sealed class MoneyShares(DeltaOptions options, WorkspaceHub hub, EngineForward forward, SharingView sharing, ILogger<MoneyShares> log) : Job
{
    /// <summary>How often the user's own is looked at for something new (Monarch is synced daily, hourly on payday).</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(30);

    /// <summary>The house is told again after this even when nothing is new: it may have been put back to an earlier day.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromHours(6);

    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _told;
    private string? _chosen;
    private DateTimeOffset _toldAt;
    private DateTimeOffset _looked;
    private string? _problem;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/money-shares", async (MoneyShares shares, CancellationToken ct) => Results.Ok(await shares.StateAsync(ct)));
        api.MapPut("/money-shares", async (MoneyShareRequest request, MoneyShares shares, CancellationToken ct) =>
        {
            var (error, moving) = await shares.ChooseAsync(request, ct);
            return error is null ? Results.Ok(new { ok = true, moving }) : Results.BadRequest(new { error });
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Keeping shared accounts the same failed; trying again shortly.");
            }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    public List<StoredMoneyShare> All()
    {
        using var db = DeltaDb.Open(options);
        return [.. db.MoneyShares.AsNoTracking().OrderBy(s => s.Name)];
    }

    /// <summary>Who else at home would see it.</summary>
    private List<HousePerson> With => options.HasHouse ? sharing.Among(options.House, Areas.Money) : [];

    /// <summary>Why nothing more can be shared now; null when it can.</summary>
    private string? WhyNot() => !options.HasHouse ? "The house needs a workspace of its own first."
        : With.Count == 0 ? "Nobody else at home may see Money yet. Turn it on for them in Settings, under People."
        : !sharing.MayChange(options.House, Areas.Money) ? "You may see Money at home, but not change it." : null;

    private List<string> Sources() => [.. hub.Linked().Where(w => w.Open && w.Name != options.House).Select(w => w.Name)
        .OrderBy(w => WhereThingsGo.Order(options, w)).ThenBy(w => w, StringComparer.Ordinal)];

    /// <summary>What there is to share, and what's shared, for the page that asks.</summary>
    public async Task<JsonObject> StateAsync(CancellationToken ct)
    {
        var chosen = All();
        var workspaces = new JsonArray();
        foreach (var name in Sources())
        {
            var mine = chosen.Where(s => s.Workspace == name).ToList();
            var body = hub.Online(name) ? (await forward.SendAsync(name, "GET", "/api/money-source", null, ct)) is { Status: 200, Body: JsonObject b } ? b : null : null;
            var ready = (bool?)body?["ready"] == true;
            var accounts = new JsonArray();
            foreach (var a in ready ? (body!["accounts"] as JsonArray ?? []).OfType<JsonObject>() : [])
            {
                var row = (JsonObject)a.DeepClone();
                row["shared"] = mine.Any(s => s.AccountId == (string?)a["id"]);
                accounts.Add(row);
            }
            // Shared, and not there now (Monarch was disconnected, the account closed, the workspace is off): it can still be stopped.
            foreach (var s in mine.Where(s => s.AccountId.Length > 0 && accounts.All(a => (string?)a!["id"] != s.AccountId)))
            {
                accounts.Add(new JsonObject { ["id"] = s.AccountId, ["name"] = s.Name, ["shared"] = true, ["missing"] = true });
            }
            var budget = mine.Any(s => s.AccountId.Length == 0);
            if (accounts.Count > 0 || budget)
            {
                workspaces.Add(new JsonObject
                {
                    ["workspace"] = name, ["online"] = body is not null, ["accounts"] = accounts,
                    ["budget"] = new JsonObject { ["available"] = budget || (bool?)body?["budget"] == true, ["shared"] = budget },
                });
            }
        }
        return new JsonObject
        {
            ["house"] = options.HasHouse ? options.House : null, ["with"] = new JsonArray([.. With.Select(p => (JsonNode)p.Said)]), ["why"] = WhyNot(),
            ["workspaces"] = workspaces, ["problem"] = _problem, ["moving"] = options.HasHouse && Key(chosen) != _chosen && (chosen.Count > 0 || _chosen is not null),
        };
    }

    /// <summary>The user picked what's shared from one of their workspaces. <c>Moving</c>: it's on its way.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(MoneyShareRequest request, CancellationToken ct)
    {
        if (request.Workspace is not { } workspace || !Sources().Contains(workspace))
        {
            return ("That isn't one of your own workspaces.", false);
        }
        var had = All().Where(s => s.Workspace == workspace).ToList();
        var want = (request.Accounts ?? []).Where(a => a is { Length: > 0 }).Concat(request.Budget ? [""] : []).Distinct().ToList();
        var fresh = want.Where(id => had.All(s => s.AccountId != id)).ToList();
        var names = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = "The budget" };
        if (fresh.Count > 0)
        {
            if (WhyNot() is { } why)
            {
                return (why, false);
            }
            var (status, body, problem) = await forward.SendAsync(workspace, "GET", "/api/money-source", null, ct);
            if (status != 200)
            {
                return (problem ?? "The accounts can't be read right now.", false);
            }
            foreach (var a in (body?["accounts"] as JsonArray ?? []).OfType<JsonObject>())
            {
                names[(string)a["id"]!] = (string?)a["name"] ?? "";
                if ((bool?)a["twin"] == true && fresh.Contains((string)a["id"]!))
                {
                    return ($"Two of your accounts are called \"{(string?)a["name"]}\", and Monarch's transactions only say the name, so one can't be shared without the other. Rename one in Monarch first.", false);
                }
            }
            if (fresh.Any(id => !names.ContainsKey(id)))
            {
                return ("That account isn't there any more.", false);
            }
        }
        using (var db = DeltaDb.Open(options))
        {
            db.MoneyShares.RemoveRange(db.MoneyShares.Where(s => s.Workspace == workspace).AsEnumerable().Where(s => !want.Contains(s.AccountId)));
            db.MoneyShares.AddRange(fresh.Select(id => new StoredMoneyShare { Workspace = workspace, AccountId = id, Name = names[id] }));
            db.SaveChanges();
        }
        var run = Task.Run(() => PassAsync(CancellationToken.None), CancellationToken.None);
        _ = run.ContinueWith(t => log.LogWarning(t.Exception, "Sharing accounts stopped; it's carried on with shortly."), TaskContinuationOptions.OnlyOnFaulted);
        var done = await Task.WhenAny(run, Task.Delay(Shares.Patience, ct)) == run && run.IsCompletedSuccessfully;
        return (null, !done || Key(All()) != _chosen);
    }

    private static string Key(IEnumerable<StoredMoneyShare> shares) => string.Join("\n", shares.Select(s => $"{s.Workspace}|{s.AccountId}").Order(StringComparer.Ordinal));

    /// <summary>One round: what's shared is what's picked, and as it is now. With nothing new, only a look now and then.</summary>
    public async Task PassAsync(CancellationToken ct, bool force = false)
    {
        await _one.WaitAsync(ct);
        try
        {
            var shares = options.HasHouse ? All() : [];
            var now = DateTimeOffset.UtcNow;
            var key = Key(shares);
            if (!options.HasHouse || !hub.Online(options.House) || !force && key == _chosen && now - _looked < Every)
            {
                return;
            }
            if (shares.Count == 0)
            {
                // Told once each time Delta starts too: what was stopped while the house was off goes.
                if (_chosen != key)
                {
                    var (gone, _, _) = await forward.SendAsync(options.House, "DELETE", MemberAccess.SharedMoneyPage, null, ct);
                    (_chosen, _told, _looked, _problem) = gone is 200 or 404 ? (key, null, now, null) : (_chosen, _told, _looked, _problem);
                }
                return;
            }
            await CarryAsync(shares, key, now, force, ct);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task CarryAsync(List<StoredMoneyShare> shares, string key, DateTimeOffset now, bool force, CancellationToken ct)
    {
        var accounts = new List<SharedAccountRequest>();
        var from = new Dictionary<string, string>(StringComparer.Ordinal);
        var keep = new List<string>();
        List<MonarchBudgetLine>? budget = null;
        DateTimeOffset? budgetSynced = null;
        var keepBudget = false;
        foreach (var source in shares.GroupBy(s => s.Workspace))
        {
            var ids = source.Select(s => s.AccountId).Where(id => id.Length > 0).ToList();
            var withBudget = source.Any(s => s.AccountId.Length == 0);
            var read = hub.Online(source.Key) ? await forward.SendAsync(source.Key, "POST", "/api/money-source", JsonSerializer.SerializeToNode(new MoneySourceRequest(ids, withBudget), Web), ct) : default;
            if (read is not { Status: 200, Body: JsonObject body } || body.Deserialize<HandedMoney>(Web) is not { Ready: true } money)
            {
                keep.AddRange(ids);  // out of touch, or Monarch isn't connected now: what the house has stays
                keepBudget |= withBudget;
                continue;
            }
            foreach (var a in money.Accounts.Where(a => ids.Contains(a.Id) && from.TryAdd(a.Id, source.Key)))
            {
                accounts.Add(new SharedAccountRequest(a, money.Synced ?? now));
            }
            if (withBudget && budget is null)
            {
                (budget, budgetSynced) = (money.Budget, money.Synced);
            }
        }
        var request = new SharedMoneyRequest(options.You.Name, accounts, [.. keep.Where(id => !from.ContainsKey(id))], budget, budgetSynced, keepBudget && budget is null);
        var sent = JsonSerializer.SerializeToNode(request, Web)!;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sent.ToJsonString())));
        if (!force && hash == _told && now - _toldAt < Again)
        {
            (_chosen, _looked) = (key, now);
            return;
        }
        var (status, answer, problem) = await forward.SendAsync(options.House, "PUT", MemberAccess.SharedMoneyPage, sent, ct);
        if (status != 200)
        {
            _problem = problem ?? (string?)(answer as JsonObject)?["error"] ?? (status == 404 ? "The house's workspace doesn't know how to do this yet: update it first." : $"The house wouldn't take it (HTTP {status}).");
            log.LogInformation("Shared accounts aren't up to date at home: {Why}", _problem);
            return;
        }
        // What was stopped is gone from there now. The rest of it is the history, a month at a time.
        foreach (var month in answer?["needed"]?.Deserialize<List<MonthNeeded>>(Web) ?? [])
        {
            if (!from.TryGetValue(month.Account, out var source) || !await CarryMonthAsync(source, month, ct))
            {
                _problem = "Some of the history isn't there yet. It's tried again shortly.";
                return;
            }
        }
        (_told, _toldAt, _chosen, _looked, _problem) = (hash, now, key, now, null);
    }

    private async Task<bool> CarryMonthAsync(string source, MonthNeeded month, CancellationToken ct)
    {
        string? stamp = null;
        for (var skip = 0; ;)
        {
            var (status, body, _) = await forward.SendAsync(source, "POST", "/api/money-source/month", JsonSerializer.SerializeToNode(new MoneyMonthRequest(month.Account, month.Month, skip), Web), ct);
            if (status != 200 || body.Deserialize<HandedMonth>(Web) is not { } part || (stamp ??= part.Stamp) != part.Stamp)
            {
                return false;  // synced meanwhile: from the start next time
            }
            if ((await forward.SendAsync(options.House, "PUT", $"{MemberAccess.SharedMoneyPage}/month", body, ct)).Status != 200)
            {
                return false;
            }
            if (part.Last)
            {
                return true;
            }
            skip += part.Transactions.Count;
        }
    }
}
