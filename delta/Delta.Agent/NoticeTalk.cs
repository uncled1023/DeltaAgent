namespace Delta.Agent;

/// <summary>
/// A conversation about one notice ("Talk to Delta about it"): its own chat, kept apart from the main thread so the main
/// chat never shows it and the next conversation there doesn't carry it. It picks up where it left off when the notice
/// is opened again.
/// </summary>
public static class NoticeTalk
{
    public static string Key(long id) => $"notice:{id}";

    /// <summary>The notice's side thread, with what it's about for the model; null when there's no such notice.</summary>
    public static SideThread? Thread(long id, Insights insights, Specialists desks)
    {
        if (insights.Get(id) is not { } found)
        {
            return null;
        }
        var i = found.Insight;
        var from = desks.ForKind(i.Kind) is { } desk ? $"the {desk.Title}'s finding" : "one of Delta's fixed checks";
        return new SideThread(Key(id), $"""
            This conversation is about Delta's notice #{id} ({from}; it's {found.Status}), shown to the user as:
            "{i.Title}: {i.Detail}"{(i.When is { Length: > 0 } w ? $" (when: {w})" : "")}
            The user opened it to talk about it: what's wrong with it, what it should know, or what to do. Act on it with the
            noticed tool (id {id}): done, dismiss, mute, useful or notUseful, or a note with what they said. Say briefly what you did.
            """);
    }

    /// <summary>A notice's chat by its global id: Delta's own engine's is the same chat as by its number.</summary>
    public static string Key(Picture.ItemId gid, string self) =>
        gid.Owner == self && long.TryParse(gid.Local, out var id) ? Key(id) : $"notice:{gid}";

    /// <summary>
    /// The chat about any workspace's notice, by its global id (null when it isn't active): Delta's own engine's as by its
    /// number; another workspace's is acted on there with the noticed tool (a reaction, or a note for its desk).
    /// </summary>
    public static SideThread? Thread(Picture.ItemId gid, Picture.InsightsView view, Insights insights, Specialists desks, string self)
    {
        if (gid.Owner == self && long.TryParse(gid.Local, out var own))
        {
            return Thread(own, insights, desks);
        }
        if (view.Get(gid) is not { } found)
        {
            return null;
        }
        var i = found.Insight.Insight;
        var where = Picture.Others.Name(gid.Owner);
        return new SideThread(Key(gid, self), $"""
            This conversation is about a notice from the user's {where} workspace ({gid}), found there and shown to the user as:
            "{i.Title}: {i.Detail}"{(i.When is { Length: > 0 } w ? $" (when: {w})" : "")}
            The user opened it to talk about it: what's wrong with it, what it should know, or what to do. Act on it with the
            noticed tool (id {gid}): done, dismiss, mute, useful or notUseful, or a note with what they said (it goes to the desk
            in {where} that found it). Say briefly what you did.
            """);
    }

    /// <summary>Any workspace's notice as the chat's card shows it, by its global id.</summary>
    public static object? Card(Picture.ItemId gid, Picture.InsightsView view, Insights insights, Specialists desks, DateOnly today, string self)
    {
        if (gid.Owner == self && long.TryParse(gid.Local, out var own))
        {
            return Card(own, insights, desks, today);
        }
        return view.Get(gid) is not { } found ? null : new
        {
            Id = (long?)null, Gid = gid.ToString(), found.Insight.Insight.Kind, found.Insight.Insight.Severity, found.Insight.Insight.Title,
            found.Insight.Insight.Detail, When = InsightDays.Show(found.Insight.Insight.When, today), found.Insight.Status,
            from = Picture.Others.Name(gid.Owner),
        };
    }

    /// <summary>The notice as the chat's card shows it (its <c>when</c> worded for <paramref name="today"/>).</summary>
    public static object? Card(long id, Insights insights, Specialists desks, DateOnly today) => insights.Get(id) is not { } found ? null : new
    {
        found.Id, found.Insight.Kind, found.Insight.Severity, found.Insight.Title, found.Insight.Detail,
        When = InsightDays.Show(found.Insight.When, today), found.Status,
        from = desks.ForKind(found.Insight.Kind) is { } desk ? desk.Title : "Delta's checks",
    };
}
