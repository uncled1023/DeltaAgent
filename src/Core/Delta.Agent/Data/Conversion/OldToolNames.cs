namespace Delta.Agent.Data.Conversion;

/// <summary>
/// A tool's name as Delta calls it now: its old snake_case name in camel case (<c>set_alarm</c> is <c>setAlarm</c>, Home
/// Assistant's <c>home_light_set</c> is <c>homeLightSet</c>), wherever one was kept: what a request or message used, an
/// action in the activity log and its patterns, feedback on a tool. The model's server tools keep the names the API gives
/// them (<c>web_search</c>, <c>web_fetch</c>).
/// </summary>
internal static class OldToolNames
{
    private static readonly HashSet<string> ServerTools = new(StringComparer.Ordinal) { "web_search", "web_fetch" };

    public static string Name(string old) =>
        ServerTools.Contains(old) || !old.Contains('_')
            ? old
            : string.Concat(old.Split('_').Select((w, i) => i == 0 || w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]));

    /// <summary>A list of them.</summary>
    public static List<string> Names(IEnumerable<string> old) => [.. old.Select(Name)];

    /// <summary>An action's reference, the tool's name and then what it made (<c>add_todo:...</c>).</summary>
    public static string Ref(string old) =>
        old.IndexOf(':') is > 0 and var colon ? Name(old[..colon]) + old[colon..] : old;
}
