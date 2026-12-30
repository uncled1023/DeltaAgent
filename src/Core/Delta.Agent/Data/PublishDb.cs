using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Delta.Agent.Data;

/// <summary>
/// What this process published to Delta's picture (<c>publish.db</c> in its folder, docs/orchestrator.md): what it sent, the
/// batch on its way, and, for a Sealed workspace, what its opaque ids stand for. Delta's process and every workspace's has its own.
/// </summary>
public sealed class PublishDb(string path) : DataContext(path)
{
    public DbSet<PublishedRecord> Published => Set<PublishedRecord>();

    public DbSet<PublishProgress> Progress => Set<PublishProgress>();

    public DbSet<PendingBatch> PendingBatches => Set<PendingBatch>();

    public DbSet<PendingRecord> PendingRecords => Set<PendingRecord>();

    public DbSet<OpaqueId> OpaqueIds => Set<OpaqueId>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        // A record's place in its batch is its own, not a number the database gives.
        model.Entity<PendingRecord>().Property(r => r.Ord).ValueGeneratedNever();
    }

    /// <summary>This process's publishing database, migrated to the latest.</summary>
    /// <param name="folder">A member's folder in the workspace's, for what was sent to their Delta.</param>
    public static PublishDb Open(DeltaOptions options, string folder = "") =>
        Ready(new PublishDb(options.DataPath(System.IO.Path.Combine(folder, "publish.db"))));
}

/// <summary>For <c>dotnet ef migrations</c>: a context on a scratch file, never one of Delta's.</summary>
public sealed class PublishDbDesign : IDesignTimeDbContextFactory<PublishDb>
{
    public PublishDb CreateDbContext(string[] args) => new(Path.Combine(Path.GetTempPath(), "delta-design-publish.db"));
}
