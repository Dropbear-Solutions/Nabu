using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Comments;
using Nabu.Core.Notifications;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>COL-01 to COL-03 (ADR 0040). Comments name their item by type and ID (ADR 0024) and are purged with it.</summary>
internal sealed class CommentConfiguration : IEntityTypeConfiguration<Comment>
{
    public void Configure(EntityTypeBuilder<Comment> builder)
    {
        builder.ToTable("Comments");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Body).HasMaxLength(Comment.BodyMaxLength);
        builder.HasIndex(c => new { c.ItemType, c.ItemId, c.CreatedUtc });
        builder.HasIndex(c => c.ThreadId);
        builder.HasIndex(c => c.AuthorId);
        builder.HasOne<Nabu.Core.Workspaces.Workspace>().WithMany().HasForeignKey(c => c.WorkspaceId).OnDelete(DeleteBehavior.Cascade);

        // People are deactivated rather than deleted; erasure (ADM-09) anonymises their comments.
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(c => c.AuthorId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class CommentMentionConfiguration : IEntityTypeConfiguration<CommentMention>
{
    public void Configure(EntityTypeBuilder<CommentMention> builder)
    {
        builder.ToTable("CommentMentions");
        builder.HasKey(m => new { m.CommentId, m.UserId });
        builder.HasIndex(m => m.UserId);
        builder.HasOne<Comment>().WithMany().HasForeignKey(m => m.CommentId).OnDelete(DeleteBehavior.Cascade);

        // Not cascaded from the person as well: SQL Server allows only one cascade path to a row.
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>COL-06 (ADR 0041).</summary>
internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("Notifications");
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Type).HasMaxLength(64).IsUnicode(false);

        // The bell: a person's newest, unread first.
        builder.HasIndex(n => new { n.UserId, n.ReadUtc, n.CreatedUtc });

        // A repeated delivery of the same event makes no second notification.
        builder.HasIndex(n => new { n.SourceEventId, n.UserId, n.Type }).IsUnique();

        // Digests: what is still to be emailed.
        builder.HasIndex(n => new { n.UserId, n.CreatedUtc }).HasFilter("[EmailedUtc] IS NULL").HasDatabaseName("IX_Notifications_NotEmailed");
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NotificationPreferenceConfiguration : IEntityTypeConfiguration<NotificationPreference>
{
    public void Configure(EntityTypeBuilder<NotificationPreference> builder)
    {
        builder.ToTable("NotificationPreferences");
        builder.HasKey(p => new { p.UserId, p.Type });
        builder.Property(p => p.Type).HasMaxLength(64).IsUnicode(false);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>PRV-05 (ADR 0042): a workspace's own redaction rules.</summary>
internal sealed class RedactionRuleConfiguration : IEntityTypeConfiguration<Nabu.Core.Privacy.RedactionRule>
{
    public void Configure(EntityTypeBuilder<Nabu.Core.Privacy.RedactionRule> builder)
    {
        builder.ToTable("RedactionRules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Name).HasMaxLength(Nabu.Core.Privacy.RedactionRule.NameMaxLength).IsRequired();
        builder.Property(r => r.Value).HasMaxLength(Nabu.Core.Privacy.RedactionRule.ValueMaxLength).IsRequired();
        builder.HasIndex(r => new { r.WorkspaceId, r.Kind });
        builder.HasOne<Nabu.Core.Workspaces.Workspace>().WithMany().HasForeignKey(r => r.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(r => r.CreatedById).OnDelete(DeleteBehavior.SetNull);
    }
}
