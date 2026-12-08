using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Analytics;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>ANL-01 and ANL-02 (ADR 0063): readings go with their guide when it is deleted for good.</summary>
internal sealed class GuideViewConfiguration : IEntityTypeConfiguration<GuideView>
{
    public void Configure(EntityTypeBuilder<GuideView> builder)
    {
        builder.ToTable("GuideViews");
        builder.Property(v => v.VisitorHash).HasMaxLength(GuideView.VisitorHashLength).IsFixedLength().IsRequired();
        builder.Property(v => v.Source).HasConversion<byte>();

        // One reader's last reading of a guide (repeats within a while count once), the workspace's readings by time,
        // the oldest readings (deleted after the retention), and a person's (ADM-09 export and erasure).
        builder.HasIndex(v => new { v.GuideId, v.VisitorHash, v.ViewedUtc });
        builder.HasIndex(v => new { v.WorkspaceId, v.ViewedUtc });
        builder.HasIndex(v => v.ViewedUtc);
        builder.HasIndex(v => v.UserId).HasFilter("[UserId] IS NOT NULL");
        builder.HasOne<Guide>().WithMany().HasForeignKey(v => v.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class GuideViewDayConfiguration : IEntityTypeConfiguration<GuideViewDay>
{
    public void Configure(EntityTypeBuilder<GuideViewDay> builder)
    {
        builder.ToTable("GuideViewDays");
        builder.HasKey(d => new { d.GuideId, d.Day });
        builder.HasIndex(d => new { d.WorkspaceId, d.Day }).IncludeProperties(d => new { d.Views, d.Visitors });
        builder.HasOne<Guide>().WithMany().HasForeignKey(d => d.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class GuideViewTotalConfiguration : IEntityTypeConfiguration<GuideViewTotal>
{
    public void Configure(EntityTypeBuilder<GuideViewTotal> builder)
    {
        builder.ToTable("GuideViewTotals");
        builder.HasKey(t => t.GuideId);
        builder.HasIndex(t => t.WorkspaceId);
        builder.HasOne<Guide>().WithOne().HasForeignKey<GuideViewTotal>(t => t.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AnalyticsSaltConfiguration : IEntityTypeConfiguration<AnalyticsSalt>
{
    public void Configure(EntityTypeBuilder<AnalyticsSalt> builder)
    {
        builder.ToTable("AnalyticsSalts");
        builder.HasKey(s => s.Day);
        builder.Property(s => s.Salt).HasMaxLength(AnalyticsSalt.Length).IsFixedLength().IsRequired();
    }
}
