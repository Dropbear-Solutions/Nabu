using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>SEC-20 (ADR 0091): honey traps that were triggered.</summary>
internal sealed class HoneyTrapIncidentConfiguration : IEntityTypeConfiguration<HoneyTrapIncident>
{
    public void Configure(EntityTypeBuilder<HoneyTrapIncident> builder)
    {
        builder.ToTable("HoneyTrapIncidents");
        builder.Property(i => i.What).HasMaxLength(HoneyTrapIncident.WhatMaxLength).IsRequired();
        builder.Property(i => i.Method).HasMaxLength(HoneyTrapIncident.MethodMaxLength);
        builder.Property(i => i.ClientIp).HasMaxLength(HoneyTrapIncident.AddressMaxLength).IsUnicode(false);
        builder.Property(i => i.UserAgent).HasMaxLength(HoneyTrapIncident.UserAgentMaxLength);
        builder.Property(i => i.Referrer).HasMaxLength(HoneyTrapIncident.ReferrerMaxLength);
        builder.Property(i => i.Country).HasMaxLength(HoneyTrapIncident.CountryMaxLength);
        builder.Property(i => i.RayId).HasMaxLength(HoneyTrapIncident.RayIdMaxLength);

        // The page lists the latest, the housekeeping deletes the oldest, and the alerts look for those with none yet.
        builder.HasIndex(i => i.OccurredUtc);
        builder.HasIndex(i => new { i.Alert, i.AlertedUtc });
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(i => i.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>SEC-20 (ADR 0091): one block per account and per address, kept by unique indexes, however many servers there are.</summary>
internal sealed class AccessBlockConfiguration : IEntityTypeConfiguration<AccessBlock>
{
    public void Configure(EntityTypeBuilder<AccessBlock> builder)
    {
        builder.ToTable("AccessBlocks", table => table.HasCheckConstraint("CK_AccessBlocks_UserOrNetwork", "([UserId] IS NULL AND [Network] IS NOT NULL) OR ([UserId] IS NOT NULL AND [Network] IS NULL)"));
        builder.Property(b => b.Network).HasMaxLength(AccessBlock.NetworkMaxLength).IsUnicode(false);
        builder.HasIndex(b => b.UserId).IsUnique().HasFilter("[UserId] IS NOT NULL");
        builder.HasIndex(b => b.Network).IsUnique().HasFilter("[Network] IS NOT NULL");

        // Every server reads the latest every few seconds.
        builder.HasIndex(b => b.CreatedUtc);
        builder.HasOne<NabuUser>().WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
