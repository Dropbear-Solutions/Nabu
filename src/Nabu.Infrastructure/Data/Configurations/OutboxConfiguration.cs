using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Infrastructure.Events;

namespace Nabu.Infrastructure.Data.Configurations;

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");
        builder.Property(m => m.Type).HasMaxLength(OutboxMessage.TypeMaxLength).IsRequired();
        builder.Property(m => m.PayloadJson).IsRequired();
        builder.Property(m => m.ClientIp).HasMaxLength(OutboxMessage.ClientIpMaxLength);
        builder.Property(m => m.UserAgent).HasMaxLength(OutboxMessage.UserAgentMaxLength);

        // Clean-up finds delivered events by age; delivery looks events up by ID.
        builder.HasIndex(m => m.DispatchedUtc).HasFilter("[DispatchedUtc] IS NOT NULL");
        builder.HasIndex(m => m.OccurredUtc);

        // NFR-08: redelivery finds events still undelivered by age; only those are in this index.
        builder.HasIndex(m => m.OccurredUtc, "IX_OutboxMessages_Undelivered").HasFilter("[DispatchedUtc] IS NULL");
    }
}

internal sealed class AuditPersonalDataConfiguration : IEntityTypeConfiguration<Audit.AuditPersonalData>
{
    public void Configure(EntityTypeBuilder<Audit.AuditPersonalData> builder)
    {
        builder.ToTable("AuditPersonalData");
        builder.HasKey(p => p.OutboxMessageId);
        builder.Property(p => p.OutboxMessageId).ValueGeneratedNever();
        builder.Property(p => p.ClientIp).HasMaxLength(OutboxMessage.ClientIpMaxLength);
        builder.Property(p => p.UserAgent).HasMaxLength(OutboxMessage.UserAgentMaxLength);
        builder.Property(p => p.TargetName).HasMaxLength(Audit.AuditPersonalData.TargetNameMaxLength);
    }
}
