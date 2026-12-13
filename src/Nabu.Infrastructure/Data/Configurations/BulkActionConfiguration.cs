using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Library;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

internal sealed class BulkActionConfiguration : IEntityTypeConfiguration<BulkAction>
{
    public void Configure(EntityTypeBuilder<BulkAction> builder)
    {
        builder.ToTable("BulkActions");
        builder.Property(a => a.TagName).HasMaxLength(Tag.NameMaxLength);
        builder.Property(a => a.FailureReason).HasMaxLength(BulkAction.FailureReasonMaxLength);
        builder.Property(a => a.BlobKey).HasMaxLength(BlobKeys.MaxLength);
        builder.Property(a => a.FileName).HasMaxLength(BulkAction.FileNameMaxLength);
        builder.Ignore(a => a.IsFinished);

        // LIB-09 (ADR 0032): at most one bulk action waiting or running per person, kept by the database so that two
        // requests at the same moment cannot both start one.
        builder.HasIndex(a => a.RequestedByUserId, "IX_BulkActions_RequestedByUserId_Active").IsUnique().HasFilter("[Status] IN (0, 1)");

        // A person's recent bulk actions; the clean-up finds expired ones by age.
        builder.HasIndex(a => new { a.RequestedByUserId, a.CreatedUtc });
        builder.HasIndex(a => a.ExpiresUtc).HasFilter("[ExpiresUtc] IS NOT NULL");
        builder.HasOne<Workspace>().WithMany().HasForeignKey(a => a.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(a => a.RequestedByUserId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class BulkActionItemConfiguration : IEntityTypeConfiguration<BulkActionItem>
{
    public void Configure(EntityTypeBuilder<BulkActionItem> builder)
    {
        // No foreign key to the guide: a guide purged from the trash leaves the report as "not found".
        builder.ToTable("BulkActionItems");
        builder.HasKey(i => new { i.BulkActionId, i.Position });
        builder.Property(i => i.Reason).HasMaxLength(BulkActionItem.ReasonMaxLength);
        builder.Property(i => i.PartBlobKey).HasMaxLength(BlobKeys.MaxLength);
        builder.Property(i => i.PartName).HasMaxLength(BulkActionItem.PartNameMaxLength);

        // ADR 0074: pages take part too; the column keeps its first name, and holds a page's ID for a page (and, LIB-09,
        // a folder's for a folder). The sentinel is a value no item has, so EF always writes the type, Folder (0)
        // included, instead of leaving it to the column's default.
        builder.Property(i => i.ItemType).HasDefaultValue(Core.Permissions.ItemType.Guide).HasSentinel((Core.Permissions.ItemType)(-1));
        builder.HasOne<BulkAction>().WithMany().HasForeignKey(i => i.BulkActionId).OnDelete(DeleteBehavior.Cascade);
    }
}
