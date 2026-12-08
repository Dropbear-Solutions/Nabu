using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

internal sealed class NabuUserConfiguration : IEntityTypeConfiguration<NabuUser>
{
    public void Configure(EntityTypeBuilder<NabuUser> builder)
    {
        builder.Property(u => u.DisplayName).HasMaxLength(NabuUser.DisplayNameMaxLength).IsRequired();
        builder.Property(u => u.TimeZone).HasMaxLength(64).IsRequired();
        builder.Property(u => u.Culture).HasMaxLength(16).IsRequired();
        builder.Property(u => u.AvatarBlobKey).HasMaxLength(256);
    }
}

/// <summary>SEC-08 (ADR 0037): personal access tokens and workspace API keys.</summary>
internal sealed class ApiTokenConfiguration : IEntityTypeConfiguration<ApiToken>
{
    public void Configure(EntityTypeBuilder<ApiToken> builder)
    {
        builder.ToTable("ApiTokens");
        builder.Property(t => t.Name).HasMaxLength(ApiToken.NameMaxLength).IsRequired();
        builder.Property(t => t.Prefix).HasMaxLength(ApiToken.PrefixMaxLength).IsUnicode(false).IsRequired();
        builder.Property(t => t.TokenHash).HasMaxLength(32).IsFixedLength().IsRequired();
        builder.Property(t => t.Scopes).HasMaxLength(ApiToken.ScopesMaxLength).IsUnicode(false).IsRequired();
        builder.HasIndex(t => t.TokenHash).IsUnique();
        builder.HasIndex(t => new { t.UserId, t.Kind });
        builder.HasIndex(t => new { t.WorkspaceId, t.Kind });
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Nabu.Core.Workspaces.Workspace>().WithMany().HasForeignKey(t => t.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>SEC-12 (ADR 0038): server-side sign-in sessions.</summary>
internal sealed class UserSessionConfiguration : IEntityTypeConfiguration<UserSession>
{
    public void Configure(EntityTypeBuilder<UserSession> builder)
    {
        builder.ToTable("UserSessions");
        builder.Property(s => s.Ticket).IsRequired();
        builder.Property(s => s.UserAgent).HasMaxLength(UserSession.UserAgentMaxLength);
        builder.Property(s => s.IpAddress).HasMaxLength(UserSession.IpAddressMaxLength).IsUnicode(false);
        builder.HasIndex(s => s.UserId);
        builder.HasIndex(s => s.ExpiresUtc);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
