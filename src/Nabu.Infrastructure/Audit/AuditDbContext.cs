using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Nabu.Infrastructure.Audit;

/// <summary>
/// ADM-04 and ADR 0023: the audit database. The application connects with a login that may only insert and read;
/// its schema is applied by <c>db provision</c> with an administrator's connection, never by the running application.
/// </summary>
public sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options)
{
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<AuditEntry>(entry =>
        {
            // The trigger refuses every UPDATE and DELETE, even an administrator's (a second line after permissions).
            entry.ToTable("AuditEntries", table => table.HasTrigger(AuditEntry.AppendOnlyTrigger));
            entry.HasKey(e => e.Id);
            entry.Property(e => e.Id).UseIdentityColumn();
            entry.Property(e => e.Action).HasMaxLength(AuditEntry.ActionMaxLength).IsRequired();
            entry.Property(e => e.TargetType).HasMaxLength(AuditEntry.TargetTypeMaxLength).IsRequired();
            entry.Property(e => e.DetailsJson).HasMaxLength(AuditEntry.DetailsMaxLength);
            entry.HasIndex(e => e.OutboxMessageId).IsUnique();
            entry.HasIndex(e => new { e.WorkspaceId, e.OccurredUtc });
            entry.HasIndex(e => new { e.ActorUserId, e.OccurredUtc });
            entry.HasIndex(e => new { e.Action, e.OccurredUtc });
        });
    }
}

/// <summary>Used only by <c>dotnet ef</c> to create audit migrations; it never connects to a database.</summary>
internal sealed class AuditDesignTimeDbContextFactory : IDesignTimeDbContextFactory<AuditDbContext>
{
    public AuditDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlServer("Server=localhost;Database=NabuAudit;Integrated Security=true;TrustServerCertificate=true")
            .Options);
}
