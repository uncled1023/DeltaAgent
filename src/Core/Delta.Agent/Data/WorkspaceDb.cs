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
    /// <param name="folder">A member's folder in the workspace's (<see cref="WorkspaceInstance.MemberFolder"/>), for their link's own.</param>
    public static WorkspaceDb Open(WorkspaceInstance instance, string folder = "") =>
        Ready(new WorkspaceDb(System.IO.Path.Combine(instance.DataDirectory, folder, "workspace.db")));
}

/// <summary>For <c>dotnet ef migrations</c>: a context on a scratch file, never one of Delta's.</summary>
public sealed class WorkspaceDbDesign : IDesignTimeDbContextFactory<WorkspaceDb>
{
    public WorkspaceDb CreateDbContext(string[] args) => new(Path.Combine(Path.GetTempPath(), "delta-design-workspace.db"));
}
