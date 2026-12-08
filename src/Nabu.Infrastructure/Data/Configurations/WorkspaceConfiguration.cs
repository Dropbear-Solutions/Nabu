using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

internal sealed class WorkspaceConfiguration : IEntityTypeConfiguration<Workspace>
{
    public void Configure(EntityTypeBuilder<Workspace> builder)
    {
        builder.ToTable("Workspaces");
        builder.Property(w => w.Name).HasMaxLength(Workspace.NameMaxLength).IsRequired();
        builder.Property(w => w.LogoBlobKey).HasMaxLength(256);
        builder.Property(w => w.BrandColour).HasMaxLength(Branding.ColourMaxLength).IsUnicode(false);
        builder.Property(w => w.ExportFooter).HasMaxLength(Branding.FooterMaxLength);

        // BRD-04 (ADR 0066): existing workspaces keep the credit their shared guides carry.
        builder.Property(w => w.ShowNabuCredit).HasDefaultValue(true).HasSentinel(true);
        builder.Property(w => w.AnalyticsMode).HasConversion<byte>();
        builder.Property(w => w.EntraTenantId).HasMaxLength(64);
        builder.Property(w => w.EmbedOrigins).HasMaxLength(Workspace.EmbedOriginsMaxLength).IsUnicode(false);
        builder.Property(w => w.RedactionSettingsJson).HasMaxLength(Workspace.RedactionSettingsJsonMaxLength);
        builder.Property(w => w.RedactionReviewDays).HasDefaultValue(Workspace.DefaultRedactionReviewDays);

        // ADM-03 (ADR 0044): existing workspaces keep sharing as before. The sentinel is true, so a workspace made with
        // a policy turned off sends false rather than taking the database's default.
        builder.Property(w => w.AllowPublicLinks).HasDefaultValue(true).HasSentinel(true);
        builder.Property(w => w.AllowGuests).HasDefaultValue(true).HasSentinel(true);
        // SEC-16: a Microsoft tenant can be bound to one workspace at most, so automatic joining is unambiguous.
        builder.HasIndex(w => w.EntraTenantId).IsUnique().HasFilter("[EntraTenantId] IS NOT NULL");

        // USR-11 (ADR 0034): addresses name a workspace by its slug, unique on the server.
        builder.Property(w => w.Slug).HasMaxLength(Workspace.SlugMaxLength).IsUnicode(false);
        builder.HasIndex(w => w.Slug).IsUnique().HasFilter("[Slug] IS NOT NULL");
    }
}

internal sealed class WorkspaceMemberConfiguration : IEntityTypeConfiguration<WorkspaceMember>
{
    public void Configure(EntityTypeBuilder<WorkspaceMember> builder)
    {
        builder.ToTable("WorkspaceMembers");
        builder.HasKey(m => new { m.WorkspaceId, m.UserId });
        builder.HasIndex(m => m.UserId);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(m => m.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);

        // USR-08 (ADR 0035): a deactivated member is no member, wherever memberships are read.
        builder.HasQueryFilter(QueryFilters.ActiveMembers, m => m.DeactivatedUtc == null);
    }
}

internal sealed class InvitationConfiguration : IEntityTypeConfiguration<Invitation>
{
    public void Configure(EntityTypeBuilder<Invitation> builder)
    {
        builder.ToTable("Invitations");
        builder.Property(i => i.Email).HasMaxLength(Invitation.EmailMaxLength).IsRequired();
        builder.Property(i => i.NormalizedEmail).HasMaxLength(Invitation.EmailMaxLength).IsRequired();
        builder.Property(i => i.TokenHash).HasMaxLength(32).IsFixedLength().IsRequired();
        builder.HasIndex(i => i.TokenHash).IsUnique();
        builder.HasIndex(i => new { i.WorkspaceId, i.NormalizedEmail });
        builder.HasIndex(i => i.NormalizedEmail);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(i => i.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(i => i.InvitedByUserId).OnDelete(DeleteBehavior.NoAction);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(i => i.AcceptedByUserId).OnDelete(DeleteBehavior.NoAction);
    }
}
