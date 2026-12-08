using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>LIB-08 (ADR 0031): the check that ties an item's deletion to its trash entry.</summary>
internal static class TrashConstraint
{
    public const string Sql = "([DeletedUtc] IS NULL AND [TrashEntryId] IS NULL) OR ([DeletedUtc] IS NOT NULL AND [TrashEntryId] IS NOT NULL)";
}

internal sealed class FolderConfiguration : IEntityTypeConfiguration<Folder>
{
    public void Configure(EntityTypeBuilder<Folder> builder)
    {
        // LIB-08 (ADR 0031): as for guides, in the trash exactly when it carries its trash entry.
        builder.ToTable("Folders", t => t.HasCheckConstraint("CK_Folders_TrashEntry", TrashConstraint.Sql));
        builder.Property(f => f.Name).HasMaxLength(Folder.NameMaxLength).IsRequired();
        builder.Property(f => f.Path).HasMaxLength(Folder.PathMaxLength).IsUnicode(false).IsRequired();
        builder.Property(f => f.BoundaryPath).HasMaxLength(Folder.PathMaxLength).IsUnicode(false);
        builder.Property(f => f.RowVersion).IsRowVersion();

        // A subtree is a prefix of Path; the tree lists children by parent.
        builder.HasIndex(f => new { f.WorkspaceId, f.Path });
        builder.HasIndex(f => new { f.WorkspaceId, f.ParentId });
        builder.HasIndex(f => f.TrashEntryId).HasFilter("[TrashEntryId] IS NOT NULL");

        // One personal space per person per workspace.
        builder.HasIndex(f => new { f.WorkspaceId, f.OwnerUserId }).IsUnique().HasFilter("[Kind] = 1");
        builder.HasOne<Workspace>().WithMany().HasForeignKey(f => f.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Folder>().WithMany().HasForeignKey(f => f.ParentId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(f => f.OwnerUserId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(f => f.CreatedByUserId).OnDelete(DeleteBehavior.NoAction);
    }
}

internal sealed class GrantConfiguration : IEntityTypeConfiguration<Grant>
{
    public void Configure(EntityTypeBuilder<Grant> builder)
    {
        builder.ToTable("Grants");

        // One grant per principal per item; looked up by principal (what can this person reach?) and by item (who has it?).
        builder.HasIndex(g => new { g.ItemType, g.ItemId, g.PrincipalType, g.PrincipalId }).IsUnique();
        builder.HasIndex(g => new { g.PrincipalType, g.PrincipalId, g.ItemType, g.ItemId }).IncludeProperties(g => g.Level);
        builder.HasIndex(g => g.WorkspaceId);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(g => g.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(g => g.CreatedByUserId).OnDelete(DeleteBehavior.NoAction);
    }
}

internal sealed class TeamConfiguration : IEntityTypeConfiguration<Team>
{
    public void Configure(EntityTypeBuilder<Team> builder)
    {
        builder.ToTable("Teams");
        builder.Property(t => t.Name).HasMaxLength(Team.NameMaxLength).IsRequired();
        builder.HasIndex(t => new { t.WorkspaceId, t.Name }).IsUnique();
        builder.HasOne<Workspace>().WithMany().HasForeignKey(t => t.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(t => t.CreatedByUserId).OnDelete(DeleteBehavior.NoAction);
    }
}

internal sealed class TeamMemberConfiguration : IEntityTypeConfiguration<TeamMember>
{
    public void Configure(EntityTypeBuilder<TeamMember> builder)
    {
        builder.ToTable("TeamMembers");
        builder.HasKey(m => new { m.TeamId, m.UserId });
        builder.HasIndex(m => m.UserId);
        builder.HasOne<Team>().WithMany().HasForeignKey(m => m.TeamId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.NoAction);
    }
}

internal sealed class TagConfiguration : IEntityTypeConfiguration<Nabu.Core.Library.Tag>
{
    public void Configure(EntityTypeBuilder<Nabu.Core.Library.Tag> builder)
    {
        builder.ToTable("Tags");
        builder.Property(t => t.Name).HasMaxLength(Nabu.Core.Library.Tag.NameMaxLength).IsRequired();
        builder.Property(t => t.NormalizedName).HasMaxLength(Nabu.Core.Library.Tag.NameMaxLength).IsRequired();
        builder.Property(t => t.Colour).HasMaxLength(Nabu.Core.Library.Tag.ColourMaxLength).IsUnicode(false);
        builder.HasIndex(t => new { t.WorkspaceId, t.NormalizedName }).IsUnique();
        builder.HasOne<Workspace>().WithMany().HasForeignKey(t => t.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ItemTagConfiguration : IEntityTypeConfiguration<Nabu.Core.Library.ItemTag>
{
    public void Configure(EntityTypeBuilder<Nabu.Core.Library.ItemTag> builder)
    {
        builder.ToTable("ItemTags");
        builder.HasKey(t => new { t.TagId, t.ItemType, t.ItemId });

        // The tags of an item (cards, filters) and the items of a tag (the key).
        builder.HasIndex(t => new { t.ItemType, t.ItemId });
        builder.HasOne<Nabu.Core.Library.Tag>().WithMany().HasForeignKey(t => t.TagId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class FavouriteConfiguration : IEntityTypeConfiguration<Nabu.Core.Library.Favourite>
{
    public void Configure(EntityTypeBuilder<Nabu.Core.Library.Favourite> builder)
    {
        builder.ToTable("Favourites");
        builder.HasKey(f => new { f.UserId, f.ItemType, f.ItemId });
        builder.HasIndex(f => new { f.ItemType, f.ItemId });
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(f => f.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class TrashEntryConfiguration : IEntityTypeConfiguration<Nabu.Core.Library.TrashEntry>
{
    public void Configure(EntityTypeBuilder<Nabu.Core.Library.TrashEntry> builder)
    {
        builder.ToTable("TrashEntries");

        // The trash of a workspace, newest first; the purge finds entries by age.
        builder.HasIndex(t => new { t.WorkspaceId, t.DeletedUtc });
        builder.HasIndex(t => t.DeletedUtc);
        builder.HasIndex(t => new { t.ItemType, t.ItemId }).IsUnique();
        builder.HasOne<Workspace>().WithMany().HasForeignKey(t => t.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(t => t.DeletedByUserId).OnDelete(DeleteBehavior.NoAction);
    }
}
