using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// What the phone keeps so it can still answer when it can't reach Delta: the Notebook (facts and
/// memories, and the lessons kept), open loops, the schedule, the lists, people and upcoming birthdays. The phone fetches
/// it after each sync and every so often; its on-device model (or Claude, called directly) answers
/// from it. Each part is read on its own, so one failing source (say, Home Assistant) doesn't lose the rest.
/// </summary>
public sealed class OfflineData(DeltaOptions options, Shopping shopping, ThreadStore thread, Suggestions suggestions, Loops loops, Contacts contacts, ScheduleView schedule,
    TripPlanner trips, HomeAssistant ha, ILogger<OfflineData> log, Delta.Agent.Picture.LoopsView? view = null,
    Delta.Agent.Picture.PeopleIndex? index = null, Delta.Workspaces.WorkspaceHub? hub = null, Delta.Workspaces.EngineForward? forward = null,
    ListPlaces? places = null, Delta.Agent.Picture.HouseFactsView? houseFacts = null,
    Delta.Agent.Picture.Others? others = null)
{
    /// <summary>How long the snapshot waits for a workspace's lists.</summary>
    public static readonly TimeSpan ListsWait = TimeSpan.FromSeconds(20);

    /// <summary>Changes when the snapshot's shape does, so an older app knows to ignore parts it can't read.</summary>
    public const int Version = 1;

    public async Task<JsonObject> SnapshotAsync(CancellationToken ct)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, tz).Date;
        var snapshot = new JsonObject
        {
            ["version"] = Version,
            ["generated"] = DateTimeOffset.Now.ToString("o"),
            ["userName"] = options.You.Name,
            ["timeZone"] = options.You.TimeZone,
            ["fahrenheit"] = options.Fahrenheit,
            ["facts"] = new JsonArray(thread.ProfileFacts()
                .Select(f => (JsonNode)new JsonObject { ["id"] = f.Id, ["text"] = f.Text, ["pinned"] = f.Pinned })
                // The house's too, so answers given offline know them. Without an id: a phone's offline change to a fact is to the user's own.
                .Concat((houseFacts?.All() ?? []).Select(f => (JsonNode)new JsonObject { ["text"] = f.Text, ["pinned"] = f.Pinned, ["house"] = true })).ToArray()),
            // The lessons the user kept (How I work), so answers given offline follow them too.
            ["lessons"] = new JsonArray(suggestions.Lessons().Select(l => (JsonNode)new JsonObject { ["id"] = l.Id, ["text"] = l.Text }).ToArray()),
            ["memories"] = new JsonArray(thread.RecentTopics(80).Where(t => t.Summary is not null)
                .Select(t => (JsonNode)new JsonObject
                {
                    ["id"] = t.Id, ["started"] = t.Started.ToString("o"), ["title"] = t.Title, ["summary"] = t.Summary,
                    ["facts"] = new JsonArray(t.Facts.Select(x => (JsonNode)x).ToArray()),
                    ["openItems"] = new JsonArray(t.OpenItems.Select(x => (JsonNode)x).ToArray()),
                    ["category"] = t.Category?.Name(),
                }).ToArray()),
            // Every workspace's open loops, each with its global id (what the phone's changes name).
            ["loops"] = new JsonArray(loops.List().Select(l => (Loop: l, Gid: view?.Gid(l)))
                .Concat((view?.Others(null) ?? []).Select(o => (o.Loop, Gid: (Delta.Agent.Picture.ItemId?)o.Gid)))
                .Select(x => (JsonNode)new JsonObject
                {
                    ["id"] = x.Loop.Id == 0 ? null : x.Loop.Id, ["gid"] = x.Gid?.ToString(), ["workspace"] = x.Gid?.Owner,
                    ["direction"] = x.Loop.Direction.Name(), ["person"] = x.Loop.Person, ["what"] = x.Loop.What, ["due"] = x.Loop.Due.Iso(),
                    ["deadline"] = x.Loop.Deadline.Iso(), ["since"] = x.Loop.Since.ToString("o"), ["context"] = x.Loop.Context, ["source"] = x.Loop.Source.Name(),
                }).ToArray()),
            ["people"] = People(today),
        };
        snapshot["schedule"] = await Part("schedule", () => schedule.DaysAsync(21, 40, ct));
        snapshot["trips"] = await Part("trips", () => trips.ListAsync(ct));
        snapshot["lists"] = await Part("lists", () => EveryListAsync(ct));
        return snapshot;
    }

    private JsonArray People(DateTime today)
    {
        var birthdays = contacts.UpcomingBirthdays(today, 60).ToDictionary(b => b.Person.ResourceName, b => b);
        var people = new JsonArray();
        foreach (var (person, relation) in AllPeople())
        {
            var hasBirthday = birthdays.TryGetValue(person.ResourceName, out var b);
            // Only people the model could be asked about by relation, or who have something to say.
            if (relation is null && !hasBirthday && string.IsNullOrWhiteSpace(person.Notes))
            {
                continue;
            }
            people.Add(new JsonObject
            {
                ["name"] = person.Name,
                ["nicknames"] = new JsonArray(person.Nicknames.Select(n => (JsonNode)n).ToArray()),
                ["relation"] = relation,
                ["birthday"] = person.BirthMonth is { } m && person.BirthDay is { } d ? $"{m:D2}-{d:D2}" : null,
                ["nextBirthdayDays"] = hasBirthday ? b.Days : null,
                ["city"] = person.City,
                ["notes"] = person.Notes is { Length: > 300 } n ? n[..300] : person.Notes,
            });
            if (people.Count >= 300)
            {
                break;
            }
        }
        // And the people the other workspaces' contacts have (Personal's, once Delta holds none of its own), the same way.
        var named = people.Select(p => (string?)p?["name"]).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in index?.Everyone() ?? [])
        {
            if (people.Count >= 300 || p.Me || p.Name is not { } name || p.Names.Any(named.Contains))
            {
                continue;
            }
            string? Field(string key) => p.Named.Select(r => (string?)r.Content![key]).FirstOrDefault(v => v is { Length: > 0 });
            var relation = Field("relation");
            var birthday = p.Birthday;
            int? days = birthday is { Length: 5 } && int.TryParse(birthday[..2], out var month) && int.TryParse(birthday[3..], out var day)
                && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(2024, month)
                ? DaysUntil(today, month, day) : null;
            var notes = Field("notes");
            if (relation is null && days is not <= 60 && notes is null)
            {
                continue;
            }
            named.Add(name);
            people.Add(new JsonObject
            {
                ["name"] = name,
                ["nicknames"] = new JsonArray([.. p.Nicknames.Select(n => (JsonNode)n)]),
                ["relation"] = relation,
                ["birthday"] = birthday,
                ["nextBirthdayDays"] = days <= 60 ? days : null,
                ["city"] = Field("city"),
                ["notes"] = notes is { Length: > 300 } n ? n[..300] : notes,
            });
        }
        // And those that others at home share with the user. What they are is in the notes: "relation" is what someone is to the user.
        foreach (var p in (others?.PeopleOfOthers() ?? []).Take(300))
        {
            var next = PeopleOfOthers.Next(p.Birthday, today);
            var notes = string.Join("; ", new[] { $"{p.Who}, shared by {p.Whose}" }.Concat(p.Phones.Select(x => $"phone {x}")).Concat(p.Emails.Select(x => $"email {x}")).Concat(p.Facts));
            people.Add(new JsonObject
            {
                ["name"] = p.Name, ["nicknames"] = new JsonArray([.. p.Nicknames.Select(x => (JsonNode)x)]), ["relation"] = null, ["birthday"] = p.Birthday,
                ["nextBirthdayDays"] = next is { } day && (day - today.Date).TotalDays is <= 60 and var days ? (int)days : null, ["city"] = p.City,
                ["notes"] = notes.Length > 300 ? notes[..300] : notes, ["whose"] = p.Whose,
            });
        }
        return people;
    }

    /// <summary>Days from <paramref name="today"/> to the next month/day (Feb 29 falls on Feb 28 in other years).</summary>
    private static int DaysUntil(DateTime today, int month, int day)
    {
        DateTime On(int year) => new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));
        var next = On(today.Year);
        return (int)((next < today.Date ? On(today.Year + 1) : next) - today.Date).TotalDays;
    }

    private IEnumerable<(PersonCard Person, string? Relation)> AllPeople() =>
        contacts.AllCards().Where(p => !p.IsMe).Select(p => (p, contacts.RelationOf(p)));

    /// <summary>
    /// Every list the user has: this engine's (while Delta runs one) and each Open workspace's that's online, Personal's under
    /// their own names ("shopping", "errands") and another's, where the name is taken, with its workspace's.
    /// </summary>
    private async Task<JsonObject> EveryListAsync(CancellationToken ct)
    {
        var lists = options.Engine ? await ListsAsync(ct) : [];
        if (hub is null || forward is null)
        {
            return lists;
        }
        var whose = new Dictionary<string, (string? Workspace, string List)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, _) in lists)
        {
            whose[name] = (null, name);  // this engine's own
        }
        var open = hub.Linked().Where(l => l.Open && hub.Online(l.Name))
            .OrderBy(l => WhereThingsGo.Order(options, l.Name)).ThenBy(l => l.Name, StringComparer.Ordinal).ToList();
        var answers = await Task.WhenAll(open.Select(async l =>
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(ListsWait);
            try
            {
                var (status, body, problem) = await forward.SendAsync(l.Name, "GET", "/api/offline/lists", null, wait.Token);
                if (status == 200 && body is JsonObject theirs)
                {
                    return (l.Name, Lists: theirs);
                }
                log.LogInformation("Offline snapshot: {Workspace}'s lists didn't come: {Why}", l.Name, problem ?? $"status {status}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                log.LogInformation("Offline snapshot: {Workspace}'s lists didn't come in time.", l.Name);
            }
            return (l.Name, Lists: (JsonObject?)null);
        }));
        foreach (var (workspace, theirs) in answers)
        {
            foreach (var (name, items) in theirs ?? [])
            {
                var key = WhereThingsGo.ListName(options, workspace, name, lists.ContainsKey);
                lists[key] = items?.DeepClone();
                whose[key] = (workspace, name);
            }
        }
        // Whose each list is, so a change the phone makes to one offline goes to that workspace (Sync).
        places?.Remember(whose);
        return lists;
    }

    /// <summary>This engine's lists: its shopping list and its to-do lists in Home Assistant.</summary>
    public async Task<JsonObject> ListsAsync(CancellationToken ct)
    {
        // The shopping list is the engine's own: offline answers read it under the same name ("what's on my shopping list?").
        var lists = new JsonObject
        {
            ["shopping"] = new JsonArray(shopping.OpenItems().Select(i => (JsonNode)new JsonObject
            {
                ["summary"] = i.Store.Length > 0 ? $"{i.Text} from {i.Store}" : i.Text, ["due"] = null,
                ["description"] = i.Note.Length > 0 ? i.Note : null,
            }).ToArray()),
        };
        foreach (var (name, entity) in options.TodoLists)
        {
            try
            {
                var response = await ha.CallServiceAsync("todo", "get_items",
                    new JsonObject { ["entity_id"] = entity, ["status"] = "needs_action" }, returnResponse: true, ct);
                lists[name] = new JsonArray((response?[entity]?["items"]?.AsArray() ?? [])
                    .Select(i => (JsonNode)new JsonObject
                    {
                        ["summary"] = (string?)i?["summary"], ["due"] = (string?)i?["due"], ["description"] = (string?)i?["description"],
                    }).ToArray());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Offline snapshot: the {List} list failed: {Message}", name, ex.Message);  // the others still go
            }
        }
        return lists;
    }

    private async Task<JsonNode?> Part(string name, Func<Task<JsonObject>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Offline snapshot: {Part} failed: {Message}", name, ex.Message);
            return null;
        }
    }
}
