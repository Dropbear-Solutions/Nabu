using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Analytics;
using Nabu.Core.Guides;
using Nabu.Core.Pages;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>
/// ANL-01 and ANL-02 (ADR 0063, ADR 0074): what a guide's and a page's readings have in common. Each has tables of its
/// own, so readings go with their guide or page when it is deleted for good.
/// </summary>
internal static class ItemViewConfiguration
{
    // A reader's last reading of an item is found by the item's own index (repeats within a while count once); the
    // workspace's readings by time, the oldest readings (deleted after the retention), and a person's (ADM-09 export
    // and erasure) by these; a reading's outbox message (ADR 0080) by the last.
    public static void Readings<T>(EntityTypeBuilder<T> builder, string table)
        where T : ItemView
    {
        builder.ToTable(table);
        builder.Property(v => v.VisitorHash).HasMaxLength(ItemView.VisitorHashLength).IsFixedLength().IsRequired();
        builder.Property(v => v.Source).HasConversion<byte>();
        builder.HasIndex(v => new { v.WorkspaceId, v.ViewedUtc });
        builder.HasIndex(v => v.ViewedUtc);
        builder.HasIndex(v => v.UserId).HasFilter("[UserId] IS NOT NULL");

        // ADR 0080: each outbox message makes one reading at most.
        builder.HasIndex(v => v.EventId).IsUnique().HasFilter("[EventId] IS NOT NULL");
    }

    public static void Days<T>(EntityTypeBuilder<T> builder, string table)
        where T : ItemViewDay
    {
        builder.ToTable(table);
        builder.HasIndex(d => new { d.WorkspaceId, d.Day }).IncludeProperties(d => new { d.Views, d.Visitors });
    }

    public static void Totals<T>(EntityTypeBuilder<T> builder, string table)
        where T : ItemViewTotal
    {
        builder.ToTable(table);
        builder.HasIndex(t => t.WorkspaceId);
    }
}

internal sealed class GuideViewConfiguration : IEntityTypeConfiguration<GuideView>
{
    public void Configure(EntityTypeBuilder<GuideView> builder)
    {
        ItemViewConfiguration.Readings(builder, "GuideViews");
        builder.Property(v => v.Mode).HasConversion<byte>();
        builder.HasIndex(v => new { v.GuideId, v.VisitorHash, v.ViewedUtc });
        builder.HasOne<Guide>().WithMany().HasForeignKey(v => v.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class GuideViewDayConfiguration : IEntityTypeConfiguration<GuideViewDay>
{
    public void Configure(EntityTypeBuilder<GuideViewDay> builder)
    {
        ItemViewConfiguration.Days(builder, "GuideViewDays");
        builder.HasKey(d => new { d.GuideId, d.Day });
        builder.HasOne<Guide>().WithMany().HasForeignKey(d => d.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class GuideViewTotalConfiguration : IEntityTypeConfiguration<GuideViewTotal>
{
    public void Configure(EntityTypeBuilder<GuideViewTotal> builder)
    {
        ItemViewConfiguration.Totals(builder, "GuideViewTotals");
        builder.HasKey(t => t.GuideId);
        builder.HasOne<Guide>().WithOne().HasForeignKey<GuideViewTotal>(t => t.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>ADR 0074: a page's readings, as a guide's.</summary>
internal sealed class PageViewConfiguration : IEntityTypeConfiguration<PageView>
{
    public void Configure(EntityTypeBuilder<PageView> builder)
    {
        ItemViewConfiguration.Readings(builder, "PageViews");
        builder.HasIndex(v => new { v.PageId, v.VisitorHash, v.ViewedUtc });
        builder.HasOne<Page>().WithMany().HasForeignKey(v => v.PageId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PageViewDayConfiguration : IEntityTypeConfiguration<PageViewDay>
{
    public void Configure(EntityTypeBuilder<PageViewDay> builder)
    {
        ItemViewConfiguration.Days(builder, "PageViewDays");
        builder.HasKey(d => new { d.PageId, d.Day });
        builder.HasOne<Page>().WithMany().HasForeignKey(d => d.PageId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PageViewTotalConfiguration : IEntityTypeConfiguration<PageViewTotal>
{
    public void Configure(EntityTypeBuilder<PageViewTotal> builder)
    {
        ItemViewConfiguration.Totals(builder, "PageViewTotals");
        builder.HasKey(t => t.PageId);
        builder.HasOne<Page>().WithOne().HasForeignKey<PageViewTotal>(t => t.PageId).OnDelete(DeleteBehavior.Cascade);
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
