using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Webhooks;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>EXT-03 (ADR 0065): a workspace's webhooks go with it.</summary>
internal sealed class WebhookConfiguration : IEntityTypeConfiguration<Webhook>
{
    public void Configure(EntityTypeBuilder<Webhook> builder)
    {
        builder.ToTable("Webhooks");
        builder.Property(w => w.Name).HasMaxLength(Webhook.NameMaxLength).IsRequired();
        builder.Property(w => w.Url).HasMaxLength(Webhook.UrlMaxLength).IsRequired();
        builder.Property(w => w.Events).HasMaxLength(Webhook.EventsMaxLength).IsUnicode(false).IsRequired();
        builder.Property(w => w.Secret).HasMaxLength(Webhook.SecretMaxLength).IsUnicode(false).IsRequired();
        builder.Property(w => w.PreviousSecret).HasMaxLength(Webhook.SecretMaxLength).IsUnicode(false);
        builder.HasIndex(w => w.WorkspaceId);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(w => w.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>
/// A webhook's log goes with it. One delivery per webhook and event, kept by a unique index, so an event delivered to
/// subscribers twice is sent once.
/// </summary>
internal sealed class WebhookDeliveryConfiguration : IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        builder.ToTable("WebhookDeliveries");
        builder.Property(d => d.Event).HasMaxLength(WebhookDelivery.EventMaxLength).IsUnicode(false).IsRequired();
        builder.Property(d => d.Payload).IsRequired();
        builder.Property(d => d.Status).HasConversion<byte>();
        builder.Property(d => d.Error).HasMaxLength(WebhookDelivery.ErrorMaxLength).IsUnicode(false);
        builder.HasIndex(d => new { d.WebhookId, d.EventId }).IsUnique().HasFilter("[EventId] IS NOT NULL");
        builder.HasIndex(d => new { d.WebhookId, d.CreatedUtc });
        builder.HasIndex(d => d.CreatedUtc);
        builder.HasOne<Webhook>().WithMany().HasForeignKey(d => d.WebhookId).OnDelete(DeleteBehavior.Cascade);
    }
}
