using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Jobs;

namespace Nabu.Infrastructure.Data.Configurations;

internal sealed class JobConfiguration : IEntityTypeConfiguration<Job>
{
    public void Configure(EntityTypeBuilder<Job> builder)
    {
        builder.ToTable("Jobs");
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Type).HasMaxLength(100).IsRequired();
        builder.Property(j => j.PayloadJson).IsRequired();
        builder.Property(j => j.LockedBy).HasMaxLength(100);
        builder.Property(j => j.LastError).HasMaxLength(2000);
        builder.Property(j => j.Status).HasConversion<int>();

        // The claim query filters on status and due time; this index keeps it a seek.
        builder.HasIndex(j => new { j.Status, j.RunAfterUtc });

        // NFR-08: the failed jobs of a workspace, newest first, for its dashboard. Only failed jobs are in it, so the
        // busy rows of the queue never touch it.
        builder.HasIndex(j => new { j.WorkspaceId, j.CompletedUtc }, "IX_Jobs_Failed").HasFilter("[Status] = 3");
    }
}
