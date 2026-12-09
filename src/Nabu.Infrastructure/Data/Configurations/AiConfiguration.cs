using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nabu.Core.Ai;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;

namespace Nabu.Infrastructure.Data.Configurations;

/// <summary>AI-01 and AI-07 (ADR 0062): one row per workspace that has touched its AI settings; it goes with the workspace.</summary>
internal sealed class WorkspaceAiSettingsConfiguration : IEntityTypeConfiguration<WorkspaceAiSettings>
{
    public void Configure(EntityTypeBuilder<WorkspaceAiSettings> builder)
    {
        builder.ToTable("WorkspaceAiSettings");
        builder.HasKey(s => s.WorkspaceId);
        builder.Property(s => s.Provider).HasConversion<byte>();
        builder.Property(s => s.Endpoint).HasMaxLength(WorkspaceAiSettings.EndpointMaxLength);
        builder.Property(s => s.Model).HasMaxLength(WorkspaceAiSettings.ModelMaxLength);
        builder.Property(s => s.VisionModel).HasMaxLength(WorkspaceAiSettings.ModelMaxLength);
        builder.Property(s => s.ProtectedApiKey).HasMaxLength(4000).IsUnicode(false);
        builder.HasOne<Workspace>().WithOne().HasForeignKey<WorkspaceAiSettings>(s => s.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>AI-07 (ADR 0062): the usage table, summed by workspace and month for the limit.</summary>
internal sealed class AiUsageConfiguration : IEntityTypeConfiguration<AiUsage>
{
    public void Configure(EntityTypeBuilder<AiUsage> builder)
    {
        builder.ToTable("AiUsage");
        builder.Property(u => u.Feature).HasConversion<byte>();
        builder.Property(u => u.Provider).HasConversion<byte>();
        builder.Property(u => u.Model).HasMaxLength(200).IsRequired();
        builder.Property(u => u.Prompt).HasMaxLength(100).IsUnicode(false).IsRequired();
        builder.Ignore(u => u.TotalTokens);
        builder.HasIndex(u => new { u.WorkspaceId, u.CreatedUtc }).IncludeProperties(u => new { u.InputTokens, u.OutputTokens, u.Feature });
        builder.HasIndex(u => u.UserId).HasFilter("[UserId] IS NOT NULL");
        builder.HasOne<Workspace>().WithMany().HasForeignKey(u => u.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>
/// AI-02 to AI-05 (ADR 0062): suggestions go with their guide. The step is not a foreign key: a step deleted since makes
/// the suggestion stale, which accepting it reports.
/// </summary>
internal sealed class AiSuggestionConfiguration : IEntityTypeConfiguration<AiSuggestion>
{
    public void Configure(EntityTypeBuilder<AiSuggestion> builder)
    {
        builder.ToTable("AiSuggestions");
        builder.Property(s => s.Kind).HasConversion<byte>();
        builder.Property(s => s.Status).HasConversion<byte>();
        builder.Property(s => s.Before).HasMaxLength(AiSuggestion.TextMaxLength);
        builder.Property(s => s.After).HasMaxLength(AiSuggestion.TextMaxLength).IsRequired();
        builder.HasIndex(s => new { s.GuideId, s.Status });
        builder.HasIndex(s => s.DecidedByUserId).HasFilter("[DecidedByUserId] IS NOT NULL");
        builder.HasIndex(s => s.CreatedByUserId).HasFilter("[CreatedByUserId] IS NOT NULL");
        builder.HasOne<Guide>().WithMany().HasForeignKey(s => s.GuideId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>AI-02 (ADR 0062): a workspace's own prompt templates go with it.</summary>
internal sealed class AiPromptOverrideConfiguration : IEntityTypeConfiguration<AiPromptOverride>
{
    public void Configure(EntityTypeBuilder<AiPromptOverride> builder)
    {
        builder.ToTable("AiPromptOverrides");
        builder.HasKey(o => new { o.WorkspaceId, o.Name });
        builder.Property(o => o.Name).HasMaxLength(50).IsUnicode(false);
        builder.Property(o => o.Template).HasMaxLength(AiPromptOverride.TemplateMaxLength).IsRequired();
        builder.HasOne<Workspace>().WithMany().HasForeignKey(o => o.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}
