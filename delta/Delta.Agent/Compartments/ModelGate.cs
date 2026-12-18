namespace Delta.Agent.Compartments;

/// <summary>A workspace Delta knows, and whether its content reaches Delta in full (Open).</summary>
public sealed record LinkedCompartment(string Name, bool Open);

/// <summary>The workspaces linked to this process (Delta's hub); none in a workspace's own process.</summary>
public interface ICompartmentDirectory
{
    IEnumerable<LinkedCompartment> Linked();
}

/// <summary>
/// The one gate every model call goes through (docs/orchestrator.md, "Enforcement"). It knows what this process's models may
/// see and refuses a prompt with any part they may not: the call fails loudly, and nothing is trimmed to make it fit.
/// </summary>
/// <remarks>
/// <para>In Delta: Delta's own data, every compartment whose sources Delta reads itself (<see cref="Owners.Held"/>), every
/// linked workspace that is Open, and what the others release (cleaned answers, structure).</para>
/// <para>In a workspace: its own compartment, plus what may come in (<see cref="DeltaOptions.ModelClearance"/>).</para>
/// </remarks>
public sealed class ModelGate(DeltaOptions options, Owners owners, IEnumerable<ICompartmentDirectory> directories, ILogger<ModelGate> log)
{
    /// <summary>What a cloud model on this process's key may see.</summary>
    public Clearance Model
    {
        get
        {
            if ((options.ModelClearanceNow?.Invoke() ?? options.ModelClearance) is { } given)
            {
                return new Clearance($"{owners.Self}'s model", given.Append(owners.Self));
            }
            var allowed = new List<string> { Label.DeltaPart };
            allowed.AddRange(owners.Held);
            foreach (var linked in directories.SelectMany(d => d.Linked()))
            {
                allowed.AddRange(linked.Open
                    ? [linked.Name]
                    : [$"{linked.Name}:{Label.Cleaned}", $"{linked.Name}:{Label.Structure}"]);
            }
            return new Clearance("Delta's model", allowed);
        }
    }

    /// <summary>What a workspace's model may see from Delta by default: your name, How I work, and the questions Delta asks it.</summary>
    public static readonly string[] WorkspaceIn = ["delta:name", "delta:lessons", "delta:asked"];

    /// <summary>A question Delta asks a workspace.</summary>
    public static readonly Label Asked = Label.Of("delta:asked");

    /// <summary>
    /// What the model may see while it answers a guest (docs/presence.md): the house, and what they said. Nothing else of
    /// yours, your name included, whatever Delta's own model may see.
    /// </summary>
    public static readonly Clearance Guest = new("a guest's model", [.. Label.House.Parts, .. Label.GuestWords.Parts]);

    /// <summary>The check for a conversation with <paramref name="who"/>.</summary>
    public void Check(string job, Who who, Label label) => Require(who == Who.Owner ? Model : Guest, job, label, log);

    /// <summary>Throws <see cref="NotClearedException"/> unless the model may see everything in these prompts.</summary>
    public void Check(string job, params Prompt[] prompts) => Check(job, Label.Union(prompts.Select(p => p.Label)));

    /// <summary>The same, for a conversation whose label is worked out from what went into it (chat).</summary>
    public void Check(string job, Label label) => Require(Model, job, label, log);

    /// <summary>The check itself, for a model outside the engine's services (a workspace's own agent).</summary>
    public static void Require(Clearance clearance, string job, Label label, ILogger log)
    {
        if (!clearance.Allows(label))
        {
            var refused = new NotClearedException(clearance, label, job);
            log.LogError("Refused a model call: {Message}", refused.Message);
            throw refused;
        }
    }
}
