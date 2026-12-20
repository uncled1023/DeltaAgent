using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Options for a test that has Delta's process and a workspace engine's side by side, as each runs in its own.</summary>
internal static class TestOptions
{
    /// <summary>
    /// The same settings as Delta's own process: Engine off, in a folder of its own inside this one's (Delta's data and an
    /// engine's are different databases, each in its own process's folder).
    /// </summary>
    public static DeltaOptions AsDelta(this DeltaOptions options, string folder = "delta")
    {
        var copy = new DeltaOptions();
        foreach (var p in typeof(DeltaOptions).GetProperties().Where(p => p is { CanRead: true, CanWrite: true } && p.GetIndexParameters().Length == 0))
        {
            p.SetValue(copy, p.GetValue(options));
        }
        copy.DataDirectory = Path.Combine(options.DataDirectory, folder);
        copy.Engine = false;
        return copy;
    }
}
