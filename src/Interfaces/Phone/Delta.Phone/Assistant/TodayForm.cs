using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// What Today says about your PC, what waits for your tap, and the week's milestones. The same rules as the website's
/// presence.js and today.js.
/// </summary>
public static class TodayForm
{
    /// <summary>How many of each are on Today; the rest are on their pages.</summary>
    public const int Waiting = 4, Goals = 5;

    /// <summary>"In a meeting · nudges held", or null when no PC says (nothing knows whether you're free).</summary>
    public static string? AtThePc(JsonObject? presence)
    {
        string? says = (string?)presence?["state"] switch
        {
            "available" => "Available", "inMeeting" => "In a meeting", "presenting" => "Presenting", "deepFocus" => "Deep focus", "away" => "Away", _ => null,
        };
        return says is null ? null : (bool?)presence!["holdingNonUrgent"] == true ? $"{says} · nudges held" : says;
    }

    /// <summary>Approved right on Today: not a message, which is read before it's sent, nor one already on its way.</summary>
    public static bool CanDoHere(JsonObject action) => !ActionForm.Going(action) && action["message"] is not JsonObject;

    /// <summary>Why it's there: what went wrong the last time, else what Delta saw, else what it would do.</summary>
    public static string Why(JsonObject action)
    {
        foreach (var field in (string[])["resultNote", "because", "summary"])
        {
            if ((string?)action[field] is { Length: > 0 } text && text != (string?)action["title"])
            {
                return text;
            }
        }
        return "";
    }

    public static bool Late(JsonObject milestone, DateOnly today) => GoalForm.Day(milestone["due"]) < today;

    /// <summary>"Half marathon · tomorrow".</summary>
    public static string Due(JsonObject milestone, DateOnly today)
    {
        var goal = (string?)milestone["goal"] ?? "";
        return GoalForm.Day(milestone["due"]) is not { } due ? goal : $"{goal} · {(due.DayNumber - today.DayNumber) switch
        {
            < 0 => $"was due {GoalForm.Words(due, today)}",
            0 => "today",
            1 => "tomorrow",
            _ => $"by {GoalForm.Words(due, today)}",
        }}";
    }
}
