using Delta.Workspaces.Spoke;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Delta.Agent.Data;

/// <summary>
/// A workspace's own link database (<c>workspace.db</c> in its folder): the audit log of everything that crossed to Delta,
/// and the answers not delivered yet. The for-you part is never kept here: it exists only sealed.
/// </summary>
public sealed class WorkspaceDb(string path) : DataContext(path)
{
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    public DbSet<SealedAuditDay> SealedAuditDays => Set<SealedAuditDay>();

    public DbSet<ReceivedNote> ReceivedNotes => Set<ReceivedNote>();

    public DbSet<OutboxAnswer> Outbox => Set<OutboxAnswer>();

    /// <summary>The workspace's link database, migrated to the latest.</summary>
    public static WorkspaceDb Open(WorkspaceInstance instance) => Ready(new WorkspaceDb(instance.PathOf("workspace.db")));
}

/// <summary>For <c>dotnet ef migrations</c>: a context on a scratch file, never one of Delta's.</summary>
public sealed class WorkspaceDbDesign : IDesignTimeDbContextFactory<WorkspaceDb>
{
    public WorkspaceDb CreateDbContext(string[] args) => new(Path.Combine(Path.GetTempPath(), "delta-design-workspace.db"));
}
