using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent;

namespace Delta.Workspaces;

/// <summary>
/// The Open workspaces' corrections for Delta's self-tuning (<see cref="ISharedLearning"/>), asked over each one's link:
/// <c>labels</c> for what it was told, <c>judge</c> for how a draft of the rules does on them where their sources are.
/// </summary>
public sealed class WorkspaceLearning(WorkspaceHub hub, ILogger<WorkspaceLearning> log) : ISharedLearning
{
    /// <summary>Judging calls a model twice per correction: a workspace gets this long for its share.</summary>
    public static readonly TimeSpan JudgeWait = TimeSpan.FromMinutes(20);

    private IEnumerable<string> Open() => hub.Links().Select(l => l.Name).Where(n => hub.Online(n) && hub.SettingsOf(n).Open);

    public async Task<IReadOnlyList<SharedLabel>> LabelsAsync(CancellationToken ct)
    {
        var list = new List<SharedLabel>();
        foreach (var name in Open())
        {
            var answer = await hub.CallAsync(name, "labels", [], ct, WorkspaceHub.GatherWait);
            if (answer.Result?["labels"] is not JsonArray labels)
            {
                log.LogInformation("The {Name} workspace's corrections aren't in this tuning: {Why}", name, answer.Problem ?? answer.ForDelta);
                continue;
            }
            foreach (var l in labels.OfType<JsonObject>())
            {
                if ((long?)l["id"] is not { } id || !DateTimeOffset.TryParse((string?)l["created"], CultureInfo.InvariantCulture, out var created))
                {
                    continue;
                }
                float[]? vector = null;
                if ((string?)l["vector"] is { Length: > 0 } b64)
                {
                    try
                    {
                        vector = MemoryIndex.FromBytes(Convert.FromBase64String(b64));
                    }
                    catch (FormatException)
                    {
                    }
                }
                // Spelled as the workspace spells them (an older one wrote snake_case): one that names nothing is left out.
                if (EnumText.Parse<LabelVerdict>((string?)l["verdict"]) is not { } verdict || EnumText.Parse<LoopReason>((string?)l["reason"]) is not { } reason
                    || EnumText.Parse<LoopDirection>((string?)l["direction"]) is not { } direction)
                {
                    continue;
                }
                list.Add(new SharedLabel(name, new LoopLabel(id, verdict, reason, EnumText.Parse<LoopSource>((string?)l["source"]) ?? LoopSource.Unknown,
                    direction, (string?)l["person"] ?? "", (string?)l["evidence"] ?? "", (string?)l["item"] ?? "", created,
                    (string?)l["sourceRef"]), vector));
            }
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<long, bool?[]>> JudgeAsync(string owner, IReadOnlyList<long> loopIds, IReadOnlyList<string> guidance,
        CancellationToken ct)
    {
        var verdicts = new Dictionary<long, bool?[]>();
        foreach (var chunk in loopIds.Chunk(Delta.Workspaces.Spoke.WorkspaceCalls.MaxJudged))
        {
            var answer = await hub.CallAsync(owner, "judge", new JsonObject
            {
                ["ids"] = new JsonArray([.. chunk.Select(i => (JsonNode)i)]),
                ["guidance"] = new JsonArray([.. guidance.Select(g => (JsonNode)g)]),
            }, ct, JudgeWait);
            if (answer.Result?["verdicts"] is not JsonObject judged)
            {
                log.LogInformation("The {Name} workspace didn't judge the draft: {Why}", owner, answer.Problem ?? answer.ForDelta);
                continue;
            }
            foreach (var (key, value) in judged)
            {
                if (long.TryParse(key, CultureInfo.InvariantCulture, out var id) && value is JsonArray each)
                {
                    verdicts[id] = [.. each.Select(n => (bool?)n)];
                }
            }
        }
        return verdicts;
    }
}
