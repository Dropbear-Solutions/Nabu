using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

internal sealed class GuideConfiguration : IEntityTypeConfiguration<Guide>
{
    public void Configure(EntityTypeBuilder<Guide> builder)
    {
        // LIB-08 (ADR 0031): a guide is in the trash exactly when it carries the trash entry it was deleted with, so
        // nothing can be hidden without being restorable and, once its retention ends, purged.
        // NFR-03 (ADR 0070): a trigger keeps the guide's words for search (SearchText, a column EF does not map) in step
        // with its title, description and steps; EF must know, to save without an OUTPUT clause the trigger would refuse.
        // COL-04 (ADR 0058): another drops the words of a published version that is published no more.
        builder.ToTable("Guides", t =>
        {
            t.HasCheckConstraint("CK_Guides_TrashEntry", TrashConstraint.Sql);
            t.HasTrigger(SearchTextTriggers.Guides);
            t.HasTrigger(SearchTextTriggers.GuidesPublished);
        });
        builder.Property(g => g.Title).HasMaxLength(Guide.TitleMaxLength).IsRequired();
        builder.Property(g => g.Language).HasMaxLength(GuideLanguages.MaxLength).IsUnicode(false).IsRequired();
        builder.Property(g => g.DescriptionHtml).HasMaxLength(Guide.DescriptionMaxLength * 2).IsRequired();
        builder.Property(g => g.DescriptionText).HasMaxLength(Guide.DescriptionMaxLength).IsRequired();
        builder.Property(g => g.SourceDomain).HasMaxLength(Guide.SourceDomainMaxLength);
        builder.Property(g => g.SourceApp).HasMaxLength(Guide.SourceAppMaxLength);
        builder.Property(g => g.RowVersion).IsRowVersion();

        // LIB-01: the library lists a workspace's guides, newest change first.
        builder.HasIndex(g => new { g.WorkspaceId, g.UpdatedUtc }).HasFilter("[DeletedUtc] IS NULL");

        // LIB-06: sorting by name and by creation.
        builder.HasIndex(g => new { g.WorkspaceId, g.Title }).HasFilter("[DeletedUtc] IS NULL");
        builder.HasIndex(g => new { g.WorkspaceId, g.CreatedUtc }).HasFilter("[DeletedUtc] IS NULL");

        // LIB-08: the items of a trash entry, restored or purged together.
        builder.HasIndex(g => g.TrashEntryId).HasFilter("[TrashEntryId] IS NOT NULL");
        builder.HasIndex(g => g.OwnerId);
        builder.HasIndex(g => g.FolderId);

        // COL-04 (ADR 0058): the few guides with a published version, for filling their published words (search).
        builder.HasIndex(g => g.PublishedVersionNumber).HasFilter("[PublishedVersionNumber] IS NOT NULL");
        builder.HasOne<Core.Permissions.Folder>().WithMany().HasForeignKey(g => g.FolderId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(g => g.WorkspaceId).OnDelete(DeleteBehavior.Cascade);

        // A person who owns guides cannot be deleted until the guides are handed over or deleted.
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(g => g.OwnerId).OnDelete(DeleteBehavior.NoAction);
        builder.HasMany(g => g.Steps).WithOne().HasForeignKey(s => s.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class StepConfiguration : IEntityTypeConfiguration<Step>
{
    public void Configure(EntityTypeBuilder<Step> builder)
    {
        // EDT-07: a callout always has a style, and nothing else has one.
        builder.ToTable("Steps", t =>
        {
            t.HasCheckConstraint("CK_Steps_CalloutStyle", "([Kind] = 2 AND [CalloutStyle] IS NOT NULL) OR ([Kind] <> 2 AND [CalloutStyle] IS NULL)");

            // EDT-11 (ADR 0077): a copied row knows both the guide and the row it came from, or neither.
            t.HasCheckConstraint("CK_Steps_Source", "([SourceGuideId] IS NULL AND [SourceStepId] IS NULL) OR ([SourceGuideId] IS NOT NULL AND [SourceStepId] IS NOT NULL)");
            t.HasTrigger(SearchTextTriggers.Steps);
        });
        builder.Property(s => s.InstructionHtml).HasMaxLength(Step.InstructionMaxLength * 2).IsRequired();
        builder.Property(s => s.InstructionText).HasMaxLength(Step.InstructionMaxLength).IsRequired();
        builder.Property(s => s.TargetJson).HasMaxLength(Step.TargetJsonMaxLength);
        builder.Property(s => s.PageUrl).HasMaxLength(Step.PageUrlMaxLength);

        // GUI-01: the side panel finds the guides with a step on a site by its host.
        builder.Property(s => s.PageHost).HasMaxLength(StepPageHost.MaxLength).HasComputedColumnSql(StepPageHost.ComputedColumnSql, stored: true);
        builder.HasIndex(s => new { s.PageHost, s.GuideId });
        builder.Property(s => s.PageTitle).HasMaxLength(Step.PageTitleMaxLength);
        builder.Property(s => s.TypedValue).HasMaxLength(Step.TypedValueMaxLength);
        builder.Property(s => s.ImageBlobKey).HasMaxLength(BlobKeys.MaxLength);
        builder.Property(s => s.ViewJson).HasMaxLength(Step.ViewJsonMaxLength);

        // PRV-07 (ADR 0043): the flatten task finds the images due.
        builder.HasIndex(s => s.FlattenDueUtc).HasFilter("[FlattenDueUtc] IS NOT NULL");
        builder.Property(s => s.RowVersion).IsRowVersion();
        builder.HasIndex(s => new { s.GuideId, s.SortOrder });

        // ADR 0028: computed by the database from the image and its layers, so it can never go stale. Renditions are
        // found, authorised and cleaned up by it.
        builder.Property(s => s.ImageSourceHash).HasMaxLength(32).IsFixedLength().HasComputedColumnSql(ImageSource.ComputedColumnSql, stored: true);
        builder.HasIndex(s => s.ImageSourceHash);

        // ADR 0027: the clean-up asks whether any step, deleted or not, still shows a stored image.
        builder.HasIndex(s => s.ImageBlobKey).HasFilter("[ImageBlobKey] IS NOT NULL");
        builder.Property(s => s.OriginalBlobKey).HasMaxLength(BlobKeys.MaxLength);
        builder.HasIndex(s => s.OriginalBlobKey).HasFilter("[OriginalBlobKey] IS NOT NULL");

        // EDT-02: a deleted step is invisible to every query (pages, API, search, media, exports) until it is restored
        // or purged. Only the undo and purge code paths ask for deleted steps, with IgnoreQueryFilters.
        builder.HasQueryFilter(s => s.DeletedUtc == null);
    }
}

internal sealed class ImageRenditionConfiguration : IEntityTypeConfiguration<ImageRendition>
{
    public void Configure(EntityTypeBuilder<ImageRendition> builder)
    {
        builder.ToTable("ImageRenditions");
        builder.HasKey(r => new { r.SourceHash, r.RendererVersion, r.Size });
        builder.Property(r => r.SourceHash).HasMaxLength(32).IsFixedLength();
        builder.Property(r => r.BlobKey).HasMaxLength(BlobKeys.MaxLength).IsRequired();
        builder.HasIndex(r => r.BlobKey).IsUnique();
    }
}

internal sealed class StoredBlobConfiguration : IEntityTypeConfiguration<StoredBlob>
{
    public void Configure(EntityTypeBuilder<StoredBlob> builder)
    {
        builder.ToTable("Blobs");
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(BlobKeys.MaxLength);
        builder.HasIndex(b => b.OrphanedUtc).HasFilter("[OrphanedUtc] IS NOT NULL");
    }
}

internal sealed class ShareLinkConfiguration : IEntityTypeConfiguration<ShareLink>
{
    public void Configure(EntityTypeBuilder<ShareLink> builder)
    {
        builder.ToTable("ShareLinks", t => t.HasCheckConstraint("CK_ShareLinks_Item", "([GuideId] IS NOT NULL AND [PageId] IS NULL) OR ([GuideId] IS NULL AND [PageId] IS NOT NULL)"));
        builder.Property(l => l.TokenHash).HasMaxLength(32).IsFixedLength().IsRequired();
        builder.Property(l => l.TokenProtected).HasMaxLength(1024).IsRequired();
        builder.Property(l => l.PasswordHash).HasMaxLength(ShareLink.PasswordHashMaxLength);
        builder.Property(l => l.EmbedOrigins).HasMaxLength(ShareLink.EmbedOriginsMaxLength).IsUnicode(false);
        builder.HasIndex(l => l.TokenHash).IsUnique();
        builder.HasIndex(l => l.GuideId);
        builder.HasIndex(l => l.PageId);

        // SHR-02: at most one active link per guide, and (ADR 0074) per page, so "Revoke" in the share dialog really
        // ends link access.
        builder.HasIndex(l => l.GuideId, "IX_ShareLinks_GuideId_Active").IsUnique().HasFilter("[RevokedUtc] IS NULL AND [GuideId] IS NOT NULL");
        builder.HasIndex(l => l.PageId, "IX_ShareLinks_PageId_Active").IsUnique().HasFilter("[RevokedUtc] IS NULL AND [PageId] IS NOT NULL");
        builder.Ignore(l => l.IsActive);
        builder.Ignore(l => l.Item);
        builder.HasOne<Guide>().WithMany().HasForeignKey(l => l.GuideId).OnDelete(DeleteBehavior.Cascade);

        // ADR 0074: SQL Server allows one cascade path from a workspace to a link (through its guides), so a page's
        // links are deleted with it by the trash's purge.
        builder.HasOne<Core.Pages.Page>().WithMany().HasForeignKey(l => l.PageId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(l => l.CreatedByUserId).OnDelete(DeleteBehavior.NoAction);
    }
}

internal sealed class RecordingConfiguration : IEntityTypeConfiguration<Recording>
{
    public void Configure(EntityTypeBuilder<Recording> builder)
    {
        builder.ToTable("Recordings");
        builder.Property(r => r.FailureReason).HasMaxLength(Recording.FailureReasonMaxLength);
        builder.HasIndex(r => new { r.UserId, r.StartedUtc });
        builder.HasIndex(r => new { r.Status, r.StartedUtc });

        // ADR 0045: starting a recording again with the same client id returns the one already started.
        builder.HasIndex(r => new { r.UserId, r.ClientId }).IsUnique().HasFilter("[ClientId] IS NOT NULL");
        builder.HasOne<Workspace>().WithMany().HasForeignKey(r => r.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);

        // NoAction: SQL Server allows only one cascade path from Workspaces (through Guides) to Recordings.
        builder.HasOne<Guide>().WithMany().HasForeignKey(r => r.GuideId).OnDelete(DeleteBehavior.NoAction);
    }
}

internal sealed class RecordingEventConfiguration : IEntityTypeConfiguration<RecordingEvent>
{
    public void Configure(EntityTypeBuilder<RecordingEvent> builder)
    {
        builder.ToTable("RecordingEvents");
        builder.HasKey(e => new { e.RecordingId, e.Sequence });
        builder.Property(e => e.EventJson).HasMaxLength(RecordingEvent.EventJsonMaxLength).IsRequired();
        builder.Property(e => e.ImageBlobKey).HasMaxLength(BlobKeys.MaxLength);

        // ADR 0045: uploads are idempotent per client step id; v0.1 events have none and keep their sequence.
        builder.HasIndex(e => new { e.RecordingId, e.ClientId }).IsUnique().HasFilter("[ClientId] IS NOT NULL");
        builder.HasOne<Recording>().WithMany().HasForeignKey(e => e.RecordingId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ExportFileConfiguration : IEntityTypeConfiguration<ExportFile>
{
    public void Configure(EntityTypeBuilder<ExportFile> builder)
    {
        // ADR 0074: an export is of a guide or of a page, never both.
        builder.ToTable("ExportFiles", t => t.HasCheckConstraint("CK_ExportFiles_Item", "([GuideId] IS NOT NULL AND [PageId] IS NULL) OR ([GuideId] IS NULL AND [PageId] IS NOT NULL)"));
        builder.Ignore(e => e.Item);
        builder.Property(e => e.BlobKey).HasMaxLength(BlobKeys.MaxLength);
        builder.Property(e => e.FileName).HasMaxLength(ExportFile.FileNameMaxLength);
        builder.Property(e => e.FailureReason).HasMaxLength(ExportFile.FailureReasonMaxLength);
        builder.HasIndex(e => new { e.RequestedByUserId, e.Status });
        builder.HasIndex(e => e.GuideId);
        builder.HasIndex(e => e.PageId);
        builder.HasIndex(e => e.ExpiresUtc).HasFilter("[ExpiresUtc] IS NOT NULL");
        builder.HasOne<Guide>().WithMany().HasForeignKey(e => e.GuideId).OnDelete(DeleteBehavior.Cascade);

        // A second cascade from workspaces (through pages) is not allowed: purging a page deletes its exports (TrashService).
        builder.HasOne<Nabu.Core.Pages.Page>().WithMany().HasForeignKey(e => e.PageId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(e => e.RequestedByUserId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>EDT-12 (ADR 0057).</summary>
internal sealed class GuideVersionConfiguration : IEntityTypeConfiguration<GuideVersion>
{
    public void Configure(EntityTypeBuilder<GuideVersion> builder)
    {
        builder.ToTable("GuideVersions");
        builder.HasIndex(v => new { v.GuideId, v.Number }).IsUnique();
        builder.Property(v => v.Name).HasMaxLength(GuideVersion.NameMaxLength);
        builder.Property(v => v.Title).HasMaxLength(Guide.TitleMaxLength).IsRequired();
        builder.Property(v => v.ContentHash).HasMaxLength(32).IsFixedLength();
        builder.HasOne<Guide>().WithMany().HasForeignKey(v => v.GuideId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(v => v.AuthorId).OnDelete(DeleteBehavior.SetNull);
    }
}

/// <summary>ADR 0057 with ADR 0027 and ADR 0028.</summary>
internal sealed class GuideVersionImageConfiguration : IEntityTypeConfiguration<GuideVersionImage>
{
    public void Configure(EntityTypeBuilder<GuideVersionImage> builder)
    {
        builder.ToTable("GuideVersionImages");
        // A version can show one file twice with different layers (a duplicated step): one row per look.
        builder.HasKey(i => new { i.VersionId, i.SourceHash });
        builder.Property(i => i.BlobKey).HasMaxLength(BlobKeys.MaxLength);
        builder.Property(i => i.SourceHash).HasMaxLength(32).IsFixedLength();

        // The storage clean-up asks whether a version keeps a file; the media endpoint whether a version of the guide
        // shows a rendition's source.
        builder.HasIndex(i => i.BlobKey).HasFilter("[KeepsBlob] = 1");
        builder.HasIndex(i => new { i.GuideId, i.SourceHash });
        builder.HasOne<GuideVersion>().WithMany().HasForeignKey(i => i.VersionId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>COL-04 (ADR 0058).</summary>
internal sealed class GuideReviewConfiguration : IEntityTypeConfiguration<GuideReview>
{
    public void Configure(EntityTypeBuilder<GuideReview> builder) => ReviewTables.Configure<GuideReview, Guide>(builder, "GuideReviews", "GuideId");
}

/// <summary>COL-04 (ADR 0058).</summary>
internal sealed class GuideReviewerConfiguration : IEntityTypeConfiguration<GuideReviewer>
{
    public void Configure(EntityTypeBuilder<GuideReviewer> builder) => ReviewTables.Configure<GuideReviewer, GuideReview>(builder, "GuideReviewers");
}

/// <summary>COL-04 (ADR 0058, 0074): the tables of reviews and their reviewers, alike for guides and pages.</summary>
internal static class ReviewTables
{
    public static void Configure<TReview, TItem>(EntityTypeBuilder<TReview> builder, string table, string itemColumn)
        where TReview : ItemReview
        where TItem : class
    {
        builder.ToTable(table, t => t.HasCheckConstraint($"CK_{table}_RequiredApprovals", "[RequiredApprovals] >= 1"));
        builder.HasKey(r => r.Id);
        builder.Property(r => r.ItemId).HasColumnName(itemColumn);
        builder.Property(r => r.Message).HasMaxLength(ItemReview.MessageMaxLength);

        // At most one open review per item: a new request replaces the open one in the same transaction.
        builder.HasIndex(r => r.ItemId).IsUnique().HasFilter("[State] = 0").HasDatabaseName($"IX_{table}_Open");
        builder.HasIndex(r => new { r.ItemId, r.RequestedUtc });
        builder.HasOne<TItem>().WithMany().HasForeignKey(r => r.ItemId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(r => r.RequestedById).OnDelete(DeleteBehavior.SetNull);
    }

    public static void Configure<TReviewer, TReview>(EntityTypeBuilder<TReviewer> builder, string table)
        where TReviewer : ItemReviewer
        where TReview : ItemReview
    {
        builder.ToTable(table);
        builder.HasKey(r => new { r.ReviewId, r.UserId });
        builder.Property(r => r.Comment).HasMaxLength(ItemReviewer.CommentMaxLength);

        // "Reviews waiting for me".
        builder.HasIndex(r => new { r.UserId, r.Decision });
        builder.HasOne<TReview>().WithMany().HasForeignKey(r => r.ReviewId).OnDelete(DeleteBehavior.Cascade);

        // A person erased for good (ADM-09) leaves the review; nobody else's decision changes.
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>EDT-12 (ADR 0057).</summary>
internal sealed class GuideSnapshotScheduleConfiguration : IEntityTypeConfiguration<GuideSnapshotSchedule>
{
    public void Configure(EntityTypeBuilder<GuideSnapshotSchedule> builder)
    {
        builder.ToTable("GuideSnapshotSchedules");
        builder.HasKey(s => s.GuideId);
        builder.HasOne<Guide>().WithOne().HasForeignKey<GuideSnapshotSchedule>(s => s.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

