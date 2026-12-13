using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Pages;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>PAG-01 (ADR 0059).</summary>
internal sealed class PageConfiguration : IEntityTypeConfiguration<Page>
{
    public void Configure(EntityTypeBuilder<Page> builder)
    {
        // LIB-08 (ADR 0031): in the trash exactly when it carries the trash entry it was deleted with.
        // LIB-02 (ADR 0080): a trigger keeps the page's words for search in PageSearchTexts; EF must know, to save without
        // an OUTPUT clause the trigger would refuse.
        // COL-04 (ADR 0074): another drops the words of a published version that is published no more.
        builder.ToTable("Pages", t =>
        {
            t.HasCheckConstraint("CK_Pages_TrashEntry", TrashConstraint.Sql);
            t.HasTrigger(SearchTextTriggers.Pages);
            t.HasTrigger(SearchTextTriggers.PagesPublished);
        });
        builder.Property(p => p.Title).HasMaxLength(Page.TitleMaxLength).IsRequired();
        builder.Property(p => p.Language).HasMaxLength(Nabu.Core.Guides.GuideLanguages.MaxLength).IsUnicode(false).IsRequired();
        builder.Property(p => p.RowVersion).IsRowVersion();
        builder.HasIndex(p => new { p.WorkspaceId, p.UpdatedUtc }).HasFilter("[DeletedUtc] IS NULL");
        builder.HasIndex(p => p.FolderId);
        builder.HasIndex(p => p.OwnerId);
        builder.HasIndex(p => p.TrashEntryId).HasFilter("[TrashEntryId] IS NOT NULL");
        builder.HasIndex(p => p.PublishedVersionNumber).HasFilter("[PublishedVersionNumber] IS NOT NULL");
        builder.HasOne<Core.Permissions.Folder>().WithMany().HasForeignKey(p => p.FolderId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(p => p.WorkspaceId).OnDelete(DeleteBehavior.Cascade);

        // As for guides: a person who owns pages cannot be deleted until they are handed over or deleted.
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(p => p.OwnerId).OnDelete(DeleteBehavior.NoAction);
    }
}

/// <summary>PAG-01 (ADR 0059).</summary>
internal sealed class PageBlockConfiguration : IEntityTypeConfiguration<PageBlock>
{
    public void Configure(EntityTypeBuilder<PageBlock> builder)
    {
        builder.ToTable("PageBlocks", t =>
        {
            t.HasCheckConstraint("CK_PageBlocks_Level", "[Level] IS NULL OR [Level] IN (2, 3)");
            t.HasCheckConstraint("CK_PageBlocks_Guide", "([Kind] = 2 AND [GuideId] IS NOT NULL) OR ([Kind] <> 2 AND [GuideId] IS NULL)");

            // PAG-01 (ADR 0074): a callout always has its style, and nothing else has one.
            t.HasCheckConstraint("CK_PageBlocks_Callout", "([Kind] = 6 AND [CalloutStyle] IS NOT NULL) OR ([Kind] <> 6 AND [CalloutStyle] IS NULL)");

            // PAG-03 (ADR 0074): only a guide block is pinned to a version of its guide.
            t.HasCheckConstraint("CK_PageBlocks_GuideVersion", "[GuideVersionNumber] IS NULL OR ([Kind] = 2 AND [GuideVersionNumber] > 0)");

            // LIB-02 (ADR 0080): the page's words for search follow its blocks.
            t.HasTrigger(SearchTextTriggers.PageBlocks);
        });
        builder.Property(b => b.Html).HasMaxLength(PageBlock.TextMaxLength * 2).IsRequired();
        builder.Property(b => b.Text).HasMaxLength(PageBlock.TextMaxLength).IsRequired();
        builder.Property(b => b.VideoId).HasMaxLength(PageBlock.VideoIdMaxLength);
        builder.Property(b => b.FileKey).HasMaxLength(BlobKeys.MaxLength);
        builder.Property(b => b.FileName).HasMaxLength(PageBlock.FileNameMaxLength);
        builder.Property(b => b.ContentType).HasMaxLength(PageBlock.ContentTypeMaxLength);
        builder.Property(b => b.RowVersion).IsRowVersion();
        builder.HasIndex(b => new { b.PageId, b.SortOrder });

        // ADR 0027: the storage clean-up asks whether a page shows a file.
        builder.HasIndex(b => b.FileKey).HasFilter("[FileKey] IS NOT NULL");

        // PAG-03: the pages a guide is shown on.
        builder.HasIndex(b => b.GuideId).HasFilter("[GuideId] IS NOT NULL");

        // GEN-07 (ADR 0028, ADR 0074): the storage clean-up asks whether an image block shows a rendition's image.
        builder.Property(b => b.ImageSourceHash).HasMaxLength(32).IsFixedLength().HasComputedColumnSql(PageBlock.ImageSourceSql, stored: true);
        builder.HasIndex(b => b.ImageSourceHash);
        builder.HasOne<Page>().WithMany().HasForeignKey(b => b.PageId).OnDelete(DeleteBehavior.Cascade);

        // A guide shown on a page is a reference without a foreign key: purging the guide leaves the block, which
        // then says the guide was deleted.
    }
}

/// <summary>PAG-05 (ADR 0074): the workspace's own page templates.</summary>
internal sealed class WorkspacePageTemplateConfiguration : IEntityTypeConfiguration<WorkspacePageTemplate>
{
    public void Configure(EntityTypeBuilder<WorkspacePageTemplate> builder)
    {
        builder.ToTable("WorkspacePageTemplates");
        builder.Property(t => t.Name).HasMaxLength(WorkspacePageTemplate.NameMaxLength).IsRequired();
        builder.Property(t => t.Description).HasMaxLength(WorkspacePageTemplate.DescriptionMaxLength).IsRequired();
        builder.Property(t => t.Content).IsRequired();
        builder.HasIndex(t => new { t.WorkspaceId, t.Name });
        builder.HasOne<Workspace>().WithMany().HasForeignKey(t => t.WorkspaceId).OnDelete(DeleteBehavior.Cascade);

        // Who saved it is kept as a record only: deleting that person keeps the template.
    }
}

/// <summary>PAG-05 (ADR 0074): the stored files a template uses (ADR 0027).</summary>
internal sealed class WorkspacePageTemplateFileConfiguration : IEntityTypeConfiguration<WorkspacePageTemplateFile>
{
    public void Configure(EntityTypeBuilder<WorkspacePageTemplateFile> builder)
    {
        builder.ToTable("WorkspacePageTemplateFiles");
        builder.HasKey(f => new { f.TemplateId, f.FileKey });
        builder.Property(f => f.FileKey).HasMaxLength(BlobKeys.MaxLength);

        // ADR 0027: the storage clean-up asks whether a template uses a file.
        builder.HasIndex(f => f.FileKey);
        builder.HasOne<WorkspacePageTemplate>().WithMany().HasForeignKey(f => f.TemplateId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>EDT-12 for pages (ADR 0074).</summary>
internal sealed class PageVersionConfiguration : IEntityTypeConfiguration<PageVersion>
{
    public void Configure(EntityTypeBuilder<PageVersion> builder)
    {
        builder.ToTable("PageVersions");
        builder.HasIndex(v => new { v.PageId, v.Number }).IsUnique();
        builder.Property(v => v.Name).HasMaxLength(PageVersion.NameMaxLength);
        builder.Property(v => v.Title).HasMaxLength(Page.TitleMaxLength).IsRequired();
        builder.Property(v => v.ContentHash).HasMaxLength(32).IsFixedLength();
        builder.HasOne<Page>().WithMany().HasForeignKey(v => v.PageId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(v => v.AuthorId).OnDelete(DeleteBehavior.SetNull);
    }
}

/// <summary>ADR 0074 with ADR 0027.</summary>
internal sealed class PageVersionFileConfiguration : IEntityTypeConfiguration<PageVersionFile>
{
    public void Configure(EntityTypeBuilder<PageVersionFile> builder)
    {
        builder.ToTable("PageVersionFiles");
        builder.HasKey(f => new { f.VersionId, f.FileKey });
        builder.Property(f => f.FileKey).HasMaxLength(BlobKeys.MaxLength);

        // ADR 0027: the storage clean-up asks whether a version uses a file.
        builder.HasIndex(f => f.FileKey);
        builder.HasIndex(f => f.PageId);
        builder.HasOne<PageVersion>().WithMany().HasForeignKey(f => f.VersionId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>EDT-12 for pages.</summary>
internal sealed class PageSnapshotScheduleConfiguration : IEntityTypeConfiguration<PageSnapshotSchedule>
{
    public void Configure(EntityTypeBuilder<PageSnapshotSchedule> builder)
    {
        builder.ToTable("PageSnapshotSchedules");
        builder.HasKey(s => s.PageId);
        builder.HasOne<Page>().WithOne().HasForeignKey<PageSnapshotSchedule>(s => s.PageId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>COL-04 for pages (ADR 0074): reviews of pages, in tables like the guides'.</summary>
internal sealed class PageReviewConfiguration : IEntityTypeConfiguration<PageReview>
{
    public void Configure(EntityTypeBuilder<PageReview> builder) => ReviewTables.Configure<PageReview, Page>(builder, "PageReviews", "PageId");
}

/// <summary>COL-04 for pages (ADR 0074).</summary>
internal sealed class PageReviewerConfiguration : IEntityTypeConfiguration<PageReviewer>
{
    public void Configure(EntityTypeBuilder<PageReviewer> builder) => ReviewTables.Configure<PageReviewer, PageReview>(builder, "PageReviewers");
}
