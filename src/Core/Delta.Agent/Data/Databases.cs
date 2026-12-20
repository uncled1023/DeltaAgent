using Delta.Agent.Data.Conversion;
using Delta.Workspaces.Spoke;

namespace Delta.Agent.Data;

/// <summary>
/// Each process's own databases, made ready before anything else opens them (docs/data.md, "Every start"): one from before
/// EF Core is converted, once (<see cref="Converter"/>), then each is brought to its latest migration. A file that can't be
/// converted stops the start, the old file left exactly as it was: the build before this one still runs on it.
/// </summary>
public static class Databases
{
    /// <summary>Delta's own: <c>delta.db</c>, the picture and what it publishes. What was converted, for the log.</summary>
    public static IReadOnlyList<string> ReadyDelta(DeltaOptions options)
    {
        if (options.Engine)
        {
            throw new InvalidOperationException("Delta's databases are made ready by Delta's process, which has no engine.");
        }
        var done = new List<string>(OldFileNames.Move(options.DataDirectory));
        done.AddRange(OldFileNames.Move(options.WakeWordWork));
        Convert(options.DataPath("delta.db"), p => new DeltaDb(p), OldTables.Delta, done, OldTables.EnginesInDelta, OldTables.MayLeaveEnginesInDelta);
        Convert(options.DataPath("picture.db"), p => new PictureDb(p), OldTables.Picture, done);
        Convert(options.DataPath("publish.db"), p => new PublishDb(p), OldTables.Publish, done);
        DeltaDb.Open(options).Dispose();
        PictureDb.Open(options).Dispose();
        PublishDb.Open(options).Dispose();
        return done;
    }

    /// <summary>A workspace engine's: its <c>delta.db</c> and what it publishes.</summary>
    public static IReadOnlyList<string> ReadyEngine(DeltaOptions options)
    {
        if (!options.Engine)
        {
            throw new InvalidOperationException("An engine's databases are made ready by its workspace's process.");
        }
        var done = new List<string>();
        Convert(options.DataPath("delta.db"), p => new EngineDb(p), OldTables.Engine, done);
        Convert(options.DataPath("publish.db"), p => new PublishDb(p), OldTables.Publish, done);
        EngineDb.Open(options).Dispose();
        PublishDb.Open(options).Dispose();
        return done;
    }

    /// <summary>
    /// A workspace's: its link (<c>workspace.db</c>) and, when it has run one, its engine's (<paramref name="engine"/>: the
    /// engine's options). Every command of the workspace's starts here, so none reads a file from before.
    /// </summary>
    public static IReadOnlyList<string> ReadyWorkspace(WorkspaceInstance instance, DeltaOptions engine)
    {
        var done = new List<string>(OldFileNames.Move(engine.DataDirectory));
        Convert(instance.PathOf("workspace.db"), p => new WorkspaceDb(p), OldTables.Workspace, done);
        WorkspaceDb.Open(instance).Dispose();
        if (File.Exists(engine.DataPath("delta.db")) || File.Exists(engine.DataPath("publish.db")))
        {
            done.AddRange(ReadyEngine(engine));
        }
        return done;
    }

    private static void Convert(string path, Func<string, DataContext> context, IReadOnlyList<OldTable> tables, List<string> done,
        IReadOnlyDictionary<string, string>? dropped = null, Action<Microsoft.Data.Sqlite.SqliteConnection>? mayDrop = null)
    {
        if (Converter.IsOld(path))
        {
            done.Add(Converter.Convert(path, context, tables, dropped, mayDrop).Describe(Path.GetFileName(path)));
        }
    }
}
