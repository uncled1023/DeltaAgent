using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Delta.Agent.Data;

/// <summary>
/// The shared picture (<c>picture.db</c> in Delta's folder, docs/orchestrator.md): every workspace's records as each last
/// sent them, the commands waiting for them, and what Delta worked out across them. A copy that can be rebuilt from the
/// workspaces. Only Delta's process opens it.
/// </summary>
public sealed class PictureDb(string path) : DataContext(path)
{
    public DbSet<StoredRecord> Records => Set<StoredRecord>();

    public DbSet<StoredFeed> Feeds => Set<StoredFeed>();

    public DbSet<SkippedRecord> SkippedRecords => Set<SkippedRecord>();

    public DbSet<PictureKey> PictureKeys => Set<PictureKey>();

    public DbSet<QueuedCommand> Commands => Set<QueuedCommand>();

    public DbSet<AttentionDone> AttentionDone => Set<AttentionDone>();

    public DbSet<CrossRecheck> CrossRechecks => Set<CrossRecheck>();

    public DbSet<LoopPair> LoopPairs => Set<LoopPair>();

    public DbSet<PersonIdentity> PersonIds => Set<PersonIdentity>();

    public DbSet<PersonDecision> PersonDecisions => Set<PersonDecision>();

    public DbSet<JobAnswer> JobAnswers => Set<JobAnswer>();

    /// <summary>The picture in <paramref name="options"/>' folder, migrated to the latest.</summary>
    /// <exception cref="InvalidOperationException">In a workspace's process: the picture is Delta's.</exception>
    public static PictureDb Open(DeltaOptions options) => !options.Engine
        ? Ready(new PictureDb(options.DataPath("picture.db")))
        : throw new InvalidOperationException("A workspace's process has no picture: it's Delta's.");
}

/// <summary>For <c>dotnet ef migrations</c>: a context on a scratch file, never one of Delta's.</summary>
public sealed class PictureDbDesign : IDesignTimeDbContextFactory<PictureDb>
{
    public PictureDb CreateDbContext(string[] args) => new(Path.Combine(Path.GetTempPath(), "delta-design-picture.db"));
}
