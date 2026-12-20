namespace Delta.Agent.Tests;

internal static class RepoPaths
{
    public static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Delta.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("The repository root (Delta.slnx) wasn't found above the test binaries.");
    }

    public static string Combine(params string[] parts) => Path.Combine([Root(), .. parts]);
}
