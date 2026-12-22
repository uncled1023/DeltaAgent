using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>Puts back a setting Delta tuned (or the user undid): its row only tells of it, the setting itself is <see cref="Tuning"/>'s.</summary>
public sealed class TuningReverter(Tuning tuning) : IChangeReverter
{
    public string Kind => "tuning";

    public string Title => "Self-tuning";

    private static (string Key, string Value, string Previous) Read(StoredChange change)
    {
        var row = ChangeLog.Values(change.After);
        return ((string?)row["Key"] ?? "", (string?)row["Value"] ?? "", (string?)row["Previous"] ?? "");
    }

    public string? Conflict(StoredChange change)
    {
        var (key, value, _) = Read(change);
        return tuning.Get(key) is not { } t || tuning.Value(key) == value ? null : $"{t.Name} is “{t.Describe(tuning.Value(key))}” now.";
    }

    public string? Revert(StoredChange change)
    {
        var (key, value, previous) = Read(change);
        if (tuning.Get(key) is not { } t)
        {
            return "Delta doesn't tune that any more.";
        }
        // Undone, when it's the last change: Delta doesn't make that one again for a while (Tuning.WasUndone).
        return (tuning.Last(key) is { Action: TuningAction.Set } last && last.Value == value && last.Previous == previous && tuning.Undo(key, "Undone from History"))
            || tuning.Set(key, previous, TuningBy.User, "Put back from History") ? null : $"{t.Name} is that already, or can't be any more.";
    }
}

/// <summary>Puts back what was set on the Settings pages (<c>settings.json</c>).</summary>
public sealed class SettingsReverter(DeltaSettings settings) : IChangeReverter
{
    public string Kind => DeltaSettings.LogKind;

    public string Title => "Delta's settings";

    public string? Conflict(StoredChange change)
    {
        var now = settings.Raw();
        return ChangeLog.Values(change.After).Any(p => (p.Value?.ToJsonString() ?? "") != (now[p.Key]?.ToJsonString() ?? ""))
            ? "These settings have been changed since." : null;
    }

    public string? Revert(StoredChange change)
    {
        settings.Restore(ChangeLog.Values(change.Before));
        return null;
    }
}

/// <summary>Puts back which model Delta answers with.</summary>
public sealed class ChatModelReverter(ModelSelection models) : IChangeReverter
{
    public string Kind => ModelSelection.LogKind;

    public string Title => "Delta's model";

    public string? Conflict(StoredChange change)
    {
        var after = ChangeLog.Values(change.After);
        var now = models.Raw();
        return after.Any(p => (string?)p.Value != (string?)now[p.Key]) ? $"Delta's model is {models.Current.Label} now." : null;
    }

    public string? Revert(StoredChange change)
    {
        models.Restore(ChangeLog.Values(change.Before));
        return null;
    }
}

/// <summary>Puts back a desk's brief (<c>specialists\{desk}.md</c>): the text it had, or the built-in one, and the notes folded into it.</summary>
public sealed class DeskBriefReverter(DeltaOptions options) : IChangeReverter
{
    public string Kind => SpecialistTuner.LogKind;

    public string Title => "Desk's brief";

    public string? Conflict(StoredChange change) =>
        (string?)ChangeLog.Values(change.After)["Brief"] == SpecialistTuner.Written(options, change.ItemId) ? null : $"The {change.Name} desk's brief has been changed since.";

    public string? Revert(StoredChange change)
    {
        SpecialistTuner.PutBack(options, change.ItemId, ChangeLog.Values(change.Before), ChangeLog.Values(change.After));
        return null;
    }
}
