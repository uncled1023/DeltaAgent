using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant.Offline;

/// <summary>
/// Shows changes that haven't synced yet on top of what Delta last returned, so the Notebook, the
/// loops, the lists and the conversation look the same whether or not the phone can reach Delta.
/// Pure functions over Delta's JSON (the same shapes the screens already parse).
/// </summary>
public static class Overlay
{
    /// <summary>Applies the pending ops that affect <paramref name="path"/>'s response (a copy is changed).</summary>
    /// <param name="localIdOf">An offline item's phone id (negative) from its "local:..." ref.</param>
    public static JsonNode Apply(string path, JsonNode body, IReadOnlyList<PendingOp> pending, Func<string, long?> localIdOf)
    {
        if (pending.Count == 0)
        {
            return body;
        }
        var copy = body.DeepClone();
        var route = path.Split('?')[0];
        switch (route)
        {
            case "/api/notebook" when copy is JsonObject notebook:
                Notebook(notebook, pending, localIdOf);
                break;
            case "/api/loops" when copy is JsonArray loops:
                Loops(loops, pending, localIdOf, keepClosed: false);
                break;
            case "/api/thread" when copy is JsonObject thread && !path.Contains("before=", StringComparison.Ordinal):
                Thread(thread, pending);
                break;
            case "/api/shopping" when copy is JsonObject shopping:
                // The user's own list beside the house's: only what was changed on it. Both number their items by themselves.
                Shopping(shopping, [.. pending.Where(o => Str(o.Data, "in") is { } of ? Str(shopping, "in") is not { } shown || of == shown
                    : !path.Contains("in=", StringComparison.Ordinal))], localIdOf);
                break;
        }
        return copy;
    }

    /// <summary>The offline snapshot with pending changes (facts, memories, loops, lists).</summary>
    public static JsonObject Snapshot(JsonObject snapshot, IReadOnlyList<PendingOp> pending, Func<string, long?> localIdOf)
    {
        var copy = (JsonObject)snapshot.DeepClone();
        if (copy["facts"] is not JsonArray)
        {
            copy["facts"] = new JsonArray();
        }
        if (copy["memories"] is not JsonArray)
        {
            copy["memories"] = new JsonArray();
        }
        Facts((JsonArray)copy["facts"]!, pending, localIdOf);
        Memories((JsonArray)copy["memories"]!, pending, localIdOf);
        if (copy["loops"] is JsonArray loops)
        {
            Loops(loops, pending, localIdOf, keepClosed: false);
        }
        var lists = copy["lists"] as JsonObject ?? (JsonObject)(copy["lists"] = new JsonObject());
        foreach (var op in pending)
        {
            switch (op.Kind)
            {
                case "todo.add" when Str(op.Data, "list") is { } list && Str(op.Data, "item") is { } item:
                    ListOf(lists, list).Add(new JsonObject { ["summary"] = item, ["due"] = Str(op.Data, "due") });
                    break;
                case "reminder.add" when Str(op.Data, "task") is { } task:
                    ListOf(lists, "reminders").Add(new JsonObject { ["summary"] = task, ["due"] = Str(op.Data, "when") });
                    break;
                case "shopping.add" when Str(op.Data, "name") is { } name:
                    ListOf(lists, "shopping").Add(new JsonObject { ["summary"] = name });
                    break;
                case "shopping.got" when Str(op.Data, "name") is { } got:
                    var shoppingList = ListOf(lists, "shopping");
                    if (shoppingList.OfType<JsonObject>().FirstOrDefault(i => SameThing(Str(i, "summary") ?? "", got)) is { } gone)
                    {
                        shoppingList.Remove(gone);
                    }
                    break;
            }
        }
        return copy;

        static JsonArray ListOf(JsonObject lists, string name) =>
            lists[name] as JsonArray ?? (JsonArray)(lists[name] = new JsonArray());
    }

    // ---- the Notebook -------------------------------------------------------------------

    private static void Notebook(JsonObject notebook, IReadOnlyList<PendingOp> pending, Func<string, long?> localIdOf)
    {
        if (notebook["profile"] is not JsonArray)
        {
            notebook["profile"] = new JsonArray();
        }
        Facts((JsonArray)notebook["profile"]!, pending, localIdOf);
        if (notebook["topics"] is JsonArray topics)
        {
            Memories(topics, pending, localIdOf);
        }
    }

    private static void Facts(JsonArray facts, IReadOnlyList<PendingOp> pending, Func<string, long?> localIdOf)
    {
        foreach (var op in pending)
        {
            switch (op.Kind)
            {
                case "fact.add" when Str(op.Data, "text") is { } text:
                    var id = Str(op.Data, "ref") is { } r ? localIdOf(r) : null;
                    if (id is null || Find(facts, id.Value) is not null)
                    {
                        break;
                    }
                    var pinned = (bool?)op.Data["pinned"] ?? false;
                    // Pinned facts come first, as Delta lists them.
                    var fact = new JsonObject
                    {
                        ["id"] = id, ["text"] = text, ["created"] = op.At.ToString("o"), ["topicId"] = op.Data["topicId"]?.DeepClone(),
                        ["pinned"] = pinned,
                    };
                    if (pinned)
                    {
                        facts.Insert(0, fact);
                    }
                    else
                    {
                        facts.Add(fact);
                    }
                    break;
                case "fact.edit" when Target(facts, op, localIdOf) is { } f && Str(op.Data, "text") is { } newText:
                    f["text"] = newText;
                    break;
                case "fact.pin" when Target(facts, op, localIdOf) is { } f:
                    f["pinned"] = (bool?)op.Data["pinned"] ?? false;
                    break;
                case "fact.delete" when Target(facts, op, localIdOf) is { } f:
                    facts.Remove(f);
                    break;
            }
        }
    }

    private static void Memories(JsonArray topics, IReadOnlyList<PendingOp> pending, Func<string, long?> localIdOf)
    {
        foreach (var op in pending)
        {
            switch (op.Kind)
            {
                case "memory.edit" when Target(topics, op, localIdOf) is { } t:
                    foreach (var key in new[] { "title", "summary", "facts", "openItems" })
                    {
                        if (op.Data[key] is { } value)
                        {
                            t[key] = value.DeepClone();
                        }
                    }
                    break;
                case "memory.delete" when Target(topics, op, localIdOf) is { } t:
                    topics.Remove(t);
                    break;
            }
        }
    }

    // ---- loops ----------------------------------------------------------------------------

    private static void Loops(JsonArray loops, IReadOnlyList<PendingOp> pending, Func<string, long?> localIdOf, bool keepClosed)
    {
        var today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var op in pending)
        {
            switch (op.Kind)
            {
                case "loop.add" when Str(op.Data, "what") is { } what:
                    var id = Str(op.Data, "ref") is { } r ? localIdOf(r) : null;
                    if (id is null || Find(loops, id.Value) is not null)
                    {
                        break;
                    }
                    loops.Add(new JsonObject
                    {
                        ["id"] = id, ["direction"] = Str(op.Data, "direction") ?? "mine", ["source"] = "manual", ["account"] = "",
                        ["person"] = Str(op.Data, "person") is { Length: > 0 } p ? p : "someone", ["what"] = what,
                        ["due"] = Str(op.Data, "due"), ["deadline"] = Str(op.Data, "deadline"), ["since"] = op.At.ToString("o"), ["status"] = "open", ["context"] = "",
                    });
                    break;
                case "loop.status" when Target(loops, op, localIdOf) is { } l:
                    l["status"] = Str(op.Data, "status");
                    if (!keepClosed && Str(op.Data, "status") != "open")
                    {
                        loops.Remove(l);
                    }
                    break;
                case "loop.snooze" when Target(loops, op, localIdOf) is { } l:
                    var until = Str(op.Data, "until");
                    l["snoozedUntil"] = until;
                    if (!keepClosed && until is not null && string.CompareOrdinal(until, today) > 0)
                    {
                        loops.Remove(l);
                    }
                    break;
                case "loop.due" when Target(loops, op, localIdOf) is { } l:
                    l["due"] = Str(op.Data, "due");
                    break;
                case "loop.deadline" when Target(loops, op, localIdOf) is { } l:
                    l["deadline"] = Str(op.Data, "deadline");
                    break;
            }
        }
    }

    // ---- the shopping list ------------------------------------------------------------------

    /// <summary>
    /// Added, checked off, taken off, edited or dismissed on the phone, shown on Delta's last list: a new item goes under "Just
    /// added" (Delta files it under its store when it syncs); one already on the list is updated instead, as Delta does.
    /// </summary>
    private static void Shopping(JsonObject view, IReadOnlyList<PendingOp> pending, Func<string, long?> localIdOf)
    {
        var groups = view["groups"] as JsonArray ?? (JsonArray)(view["groups"] = new JsonArray());
        var recent = view["recent"] as JsonArray ?? (JsonArray)(view["recent"] = new JsonArray());
        var again = view["buyAgain"] as JsonArray ?? (JsonArray)(view["buyAgain"] = new JsonArray());
        IEnumerable<JsonObject> Items() => groups.OfType<JsonObject>().SelectMany(g => (g["items"] as JsonArray ?? []).OfType<JsonObject>());
        JsonObject? ItemFor(PendingOp op)
        {
            var node = op.Data["id"];
            long? id = Id(node) ?? (node is JsonValue v && v.TryGetValue<string>(out var r) ? localIdOf(r) : null);
            return id is { } x
                ? Items().FirstOrDefault(i => Id(i["id"]) == x) ?? recent.OfType<JsonObject>().FirstOrDefault(i => Id(i["id"]) == x)
                : null;
        }
        void Drop(JsonArray list, string name)
        {
            foreach (var hit in list.OfType<JsonObject>().Where(i => Key(Str(i, "name") ?? "") == Key(name)).ToList())
            {
                list.Remove(hit);
            }
        }
        JsonArray JustAdded()
        {
            if (groups.OfType<JsonObject>().FirstOrDefault(g => Str(g, "key") == "phone") is not { } group)
            {
                group = new JsonObject { ["key"] = "phone", ["title"] = "Just added", ["kind"] = "other", ["items"] = new JsonArray() };
                groups.Insert(0, group);
            }
            return group["items"] as JsonArray ?? (JsonArray)(group["items"] = new JsonArray());
        }
        void Detach(JsonObject item)
        {
            (item.Parent as JsonArray)?.Remove(item);
            foreach (var empty in groups.OfType<JsonObject>().Where(g => g["items"] is JsonArray { Count: 0 }).ToList())
            {
                groups.Remove(empty);
            }
        }

        foreach (var op in pending)
        {
            var added = op.Kind switch
            {
                "shopping.add" => Str(op.Data, "name"),
                "todo.add" when Str(op.Data, "list") is "shopping" or "grocery" or "groceries" => Str(op.Data, "item"),
                _ => null,
            };
            if (added is { Length: > 0 } name)
            {
                var id = Str(op.Data, "ref") is { } r ? localIdOf(r) : null;
                if (id is not null && Items().Any(i => Id(i["id"]) == id))
                {
                    continue;
                }
                if (Items().FirstOrDefault(i => Key(Str(i, "name") ?? "") == Key(name)) is { } existing)
                {
                    foreach (var field in new[] { "quantity", "note", "store" })
                    {
                        if (Str(op.Data, field) is { Length: > 0 } value)
                        {
                            existing[field] = value;
                        }
                    }
                    continue;
                }
                JustAdded().Add(new JsonObject
                {
                    ["id"] = id ?? 0, ["name"] = name, ["key"] = Key(name), ["quantity"] = Str(op.Data, "quantity") ?? "",
                    ["note"] = Str(op.Data, "note") ?? "", ["store"] = Str(op.Data, "store") ?? "", ["text"] = name,
                    ["added"] = op.At.ToString("o"), ["status"] = "open",
                });
                Drop(again, name);
                Drop(recent, name);
                continue;
            }
            switch (op.Kind)
            {
                case "shopping.status" when ItemFor(op) is { } item && Str(op.Data, "status") is { } status:
                    Detach(item);
                    item["status"] = status;
                    if (status == "bought")
                    {
                        item["doneAt"] = op.At.ToString("o");
                        recent.Insert(0, item);
                    }
                    else if (status == "open")
                    {
                        JustAdded().Add(item);
                    }
                    break;
                case "shopping.edit" when ItemFor(op) is { } item:
                    foreach (var field in new[] { "name", "quantity", "note", "store" })
                    {
                        if (Str(op.Data, field) is { } value)
                        {
                            item[field] = value;
                        }
                    }
                    var quantity = Str(item, "quantity") ?? "";
                    item["text"] = quantity.Length > 0 ? $"{Str(item, "name")} ({quantity})" : Str(item, "name");
                    break;
                case "shopping.got" when Str(op.Data, "name") is { } got
                    && Items().FirstOrDefault(i => SameThing(Str(i, "name") ?? "", got)) is { } bought:
                    Detach(bought);
                    bought["status"] = "bought";
                    bought["doneAt"] = op.At.ToString("o");
                    recent.Insert(0, bought);
                    break;
                case "shopping.dismiss" when Str(op.Data, "key") is { } key:
                    foreach (var hit in again.OfType<JsonObject>().Where(a => Str(a, "key") == key).ToList())
                    {
                        again.Remove(hit);
                    }
                    break;
            }
        }
        view["count"] = Items().Count();
    }

    /// <summary>A name as Delta compares it: lower case, "&amp;" as "and", letters and digits only, no leading article.</summary>
    public static string Key(string text)
    {
        var chars = text.Replace("&", " and ").ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        var words = new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words[0] is "the" or "a" or "an" or "some")
        {
            words.RemoveAt(0);
        }
        return string.Join(' ', words);
    }

    /// <summary>The same thing, or one's words inside the other's ("the cheese" and "Cheese and crackers").</summary>
    public static bool SameThing(string a, string b)
    {
        var (x, y) = (Key(a), Key(b));
        return x.Length > 0 && y.Length > 0
            && (x == y || $" {x} ".Contains($" {y} ", StringComparison.Ordinal) || $" {y} ".Contains($" {x} ", StringComparison.Ordinal));
    }

    // ---- the conversation -----------------------------------------------------------------

    /// <summary>Exchanges answered on the phone that Delta hasn't been told about yet, at the end.</summary>
    private static void Thread(JsonObject thread, IReadOnlyList<PendingOp> pending)
    {
        var messages = thread["messages"] as JsonArray ?? (JsonArray)(thread["messages"] = new JsonArray());
        var topicId = messages.LastOrDefault()?["topicId"]?.DeepClone() ?? JsonValue.Create(0L);
        var newTopic = -1L;
        foreach (var op in pending.Where(o => o.Kind is "exchange" or "topic.new"))
        {
            if (op.Kind == "topic.new")
            {
                topicId = JsonValue.Create(newTopic--);  // what follows is a new topic (Delta gives it its id on sync)
                continue;
            }
            var source = Str(op.Data, "source") ?? "offline";
            var tools = op.Data["tools"] is JsonArray a ? (JsonArray)a.DeepClone() : [];
            messages.Add(new JsonObject
            {
                ["id"] = 0, ["time"] = op.At.ToLocalTime().ToString("o"), ["topicId"] = topicId.DeepClone(), ["role"] = "user",
                ["text"] = Str(op.Data, "question"), ["tools"] = new JsonArray(), ["source"] = source,
            });
            messages.Add(new JsonObject
            {
                ["id"] = 0, ["time"] = op.At.ToLocalTime().ToString("o"), ["topicId"] = topicId.DeepClone(), ["role"] = "assistant",
                ["text"] = Str(op.Data, "answer"), ["tools"] = tools, ["source"] = source,
            });
        }
    }

    // ---- helpers --------------------------------------------------------------------------

    /// <summary>The item an op is about: by server id, or by the phone id of an item made offline.</summary>
    private static JsonObject? Target(JsonArray items, PendingOp op, Func<string, long?> localIdOf)
    {
        var node = op.Data["id"];
        // A global id (owner:kind:id): the item that has it.
        if (node is JsonValue g && g.TryGetValue<string>(out var gid) && gid.Count(c => c == ':') >= 2
            && items.OfType<JsonObject>().FirstOrDefault(i => (string?)i["gid"] == gid) is { } byGid)
        {
            return byGid;
        }
        long? id = Id(node) ?? (node is JsonValue s && s.TryGetValue<string>(out var r) ? localIdOf(r) : null);
        return id is { } x ? Find(items, x) : null;
    }

    private static JsonObject? Find(JsonArray items, long id) =>
        items.OfType<JsonObject>().FirstOrDefault(i => Id(i["id"]) == id);

    /// <summary>A numeric id, whether it was parsed from JSON or built in memory as an int or a long.</summary>
    public static long? Id(JsonNode? node) => node is JsonValue v
        ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) ? (long)d : null
        : null;

    private static string? Str(JsonObject d, string key) => d[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
