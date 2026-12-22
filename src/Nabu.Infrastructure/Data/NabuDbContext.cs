using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Data;

/// <summary>The single EF Core context for Nabu (SQL Server, code-first migrations).</summary>
public class NabuDbContext(DbContextOptions<NabuDbContext> options) : IdentityUserContext<NabuUser, Guid>(options), IDataProtectionKeyContext
{
    /// <summary>Data Protection key ring, kept in the database so cookies and protected values survive restarts.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    /// <summary>Server-generated secrets (e.g. the media URL signing key), protected with Data Protection.</summary>
    public DbSet<AppSecret> AppSecrets => Set<AppSecret>();

    /// <summary>NFR-08: background job queue.</summary>
    public DbSet<Job> Jobs => Set<Job>();

    public DbSet<Workspace> Workspaces => Set<Workspace>();

    public DbSet<WorkspaceMember> WorkspaceMembers => Set<WorkspaceMember>();

    public DbSet<Invitation> Invitations => Set<Invitation>();

    public DbSet<Guide> Guides => Set<Guide>();

    public DbSet<Step> Steps => Set<Step>();

    public DbSet<ImageRendition> ImageRenditions => Set<ImageRendition>();

    public DbSet<StoredBlob> Blobs => Set<StoredBlob>();

    public DbSet<Nabu.Core.Library.Tag> Tags => Set<Nabu.Core.Library.Tag>();

    public DbSet<Nabu.Core.Library.ItemTag> ItemTags => Set<Nabu.Core.Library.ItemTag>();

    public DbSet<Nabu.Core.Library.Favourite> Favourites => Set<Nabu.Core.Library.Favourite>();

    public DbSet<Nabu.Core.Library.TrashEntry> TrashEntries => Set<Nabu.Core.Library.TrashEntry>();

    /// <summary>LIB-09 (ADR 0032): bulk actions and their guides, worked through by a job.</summary>
    public DbSet<Nabu.Core.Library.BulkAction> BulkActions => Set<Nabu.Core.Library.BulkAction>();

    public DbSet<Nabu.Core.Library.BulkActionItem> BulkActionItems => Set<Nabu.Core.Library.BulkActionItem>();

    /// <summary>LIB-03: folders, including each person's personal space.</summary>
    public DbSet<Core.Permissions.Folder> Folders => Set<Core.Permissions.Folder>();

    /// <summary>USR-06: grants of a level on an item to a person or team (ADR 0025). Replaced v0.1's GuideShares.</summary>
    public DbSet<Core.Permissions.Grant> Grants => Set<Core.Permissions.Grant>();

    /// <summary>USR-05.</summary>
    public DbSet<Core.Permissions.Team> Teams => Set<Core.Permissions.Team>();

    public DbSet<Core.Permissions.TeamMember> TeamMembers => Set<Core.Permissions.TeamMember>();

    public DbSet<ShareLink> ShareLinks => Set<ShareLink>();

    public DbSet<Recording> Recordings => Set<Recording>();

    public DbSet<RecordingEvent> RecordingEvents => Set<RecordingEvent>();

    public DbSet<ExportFile> ExportFiles => Set<ExportFile>();

    /// <summary>ADR 0022: domain events waiting to be delivered, and delivered ones for a few days.</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary>ADR 0023: the personal data of audit entries (client address, browser, target name), erasable for ADM-09.</summary>
    public DbSet<Audit.AuditPersonalData> AuditPersonalData => Set<Audit.AuditPersonalData>();

    /// <summary>SEC-08 (ADR 0037): personal access tokens and workspace API keys.</summary>
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();

    /// <summary>SEC-12 (ADR 0038): server-side sign-in sessions.</summary>
    public DbSet<UserSession> UserSessions => Set<UserSession>();

    /// <summary>COL-01 and COL-03 (ADR 0040): comments on items and their steps, in threads.</summary>
    public DbSet<Nabu.Core.Comments.Comment> Comments => Set<Nabu.Core.Comments.Comment>();

    /// <summary>COL-02 (ADR 0040): who each comment mentions.</summary>
    public DbSet<Nabu.Core.Comments.CommentMention> CommentMentions => Set<Nabu.Core.Comments.CommentMention>();

    /// <summary>COL-06 (ADR 0041): what each person is told about, in the bell and by email.</summary>
    public DbSet<Nabu.Core.Notifications.Notification> Notifications => Set<Nabu.Core.Notifications.Notification>();

    /// <summary>PRV-05 (ADR 0042): workspaces' own redaction rules.</summary>
    public DbSet<Nabu.Core.Privacy.RedactionRule> RedactionRules => Set<Nabu.Core.Privacy.RedactionRule>();

    /// <summary>COL-06 (ADR 0041): how each person wants each type of notification emailed.</summary>
    public DbSet<Nabu.Core.Notifications.NotificationPreference> NotificationPreferences => Set<Nabu.Core.Notifications.NotificationPreference>();

    /// <summary>EDT-12 (ADR 0057): versions of guides, and the images they show.</summary>
    public DbSet<GuideVersion> GuideVersions => Set<GuideVersion>();

    public DbSet<GuideVersionImage> GuideVersionImages => Set<GuideVersionImage>();

    public DbSet<GuideSnapshotSchedule> GuideSnapshotSchedules => Set<GuideSnapshotSchedule>();

    /// <summary>COL-04 (ADR 0058).</summary>
    public DbSet<GuideReview> GuideReviews => Set<GuideReview>();

    /// <summary>COL-04 (ADR 0058).</summary>
    public DbSet<GuideReviewer> GuideReviewers => Set<GuideReviewer>();

    /// <summary>COL-04 for pages (ADR 0074).</summary>
    public DbSet<Core.Pages.PageReview> PageReviews => Set<Core.Pages.PageReview>();

    public DbSet<Core.Pages.PageReviewer> PageReviewers => Set<Core.Pages.PageReviewer>();

    /// <summary>PAG-01 (ADR 0059).</summary>
    public DbSet<Core.Pages.Page> Pages => Set<Core.Pages.Page>();

    /// <summary>PAG-01 (ADR 0059).</summary>
    public DbSet<Core.Pages.PageBlock> PageBlocks => Set<Core.Pages.PageBlock>();

    /// <summary>PAG-05 (ADR 0074).</summary>
    public DbSet<Core.Pages.WorkspacePageTemplate> WorkspacePageTemplates => Set<Core.Pages.WorkspacePageTemplate>();

    /// <summary>PAG-05 (ADR 0074).</summary>
    public DbSet<Core.Pages.WorkspacePageTemplateFile> WorkspacePageTemplateFiles => Set<Core.Pages.WorkspacePageTemplateFile>();

    public DbSet<Core.Pages.PageVersion> PageVersions => Set<Core.Pages.PageVersion>();

    public DbSet<Core.Pages.PageVersionFile> PageVersionFiles => Set<Core.Pages.PageVersionFile>();

    public DbSet<Core.Pages.PageSnapshotSchedule> PageSnapshotSchedules => Set<Core.Pages.PageSnapshotSchedule>();

    /// <summary>ANL-01 and ANL-02 (ADR 0063).</summary>
    public DbSet<Core.Analytics.GuideView> GuideViews => Set<Core.Analytics.GuideView>();

    /// <summary>ANL-01 and ANL-03 (ADR 0063).</summary>
    public DbSet<Core.Analytics.GuideViewDay> GuideViewDays => Set<Core.Analytics.GuideViewDay>();

    /// <summary>ANL-01 and LIB-06 (ADR 0063).</summary>
    public DbSet<Core.Analytics.GuideViewTotal> GuideViewTotals => Set<Core.Analytics.GuideViewTotal>();

    /// <summary>ANL-01 and ANL-02 (ADR 0074): readings of pages, as of guides.</summary>
    public DbSet<Core.Analytics.PageView> PageViews => Set<Core.Analytics.PageView>();

    /// <summary>ANL-01 and ANL-03 (ADR 0074): pages' readings per day.</summary>
    public DbSet<Core.Analytics.PageViewDay> PageViewDays => Set<Core.Analytics.PageViewDay>();

    /// <summary>ANL-01 and LIB-06 (ADR 0074): pages' readings since they were first read.</summary>
    public DbSet<Core.Analytics.PageViewTotal> PageViewTotals => Set<Core.Analytics.PageViewTotal>();

    /// <summary>ADR 0063.</summary>
    public DbSet<Core.Analytics.AnalyticsSalt> AnalyticsSalts => Set<Core.Analytics.AnalyticsSalt>();

    /// <summary>EXT-03 (ADR 0065): the workspaces' webhooks.</summary>
    public DbSet<Core.Webhooks.Webhook> Webhooks => Set<Core.Webhooks.Webhook>();

    /// <summary>EXT-03 (ADR 0065): events sent to webhooks, with their tries: the webhooks' log.</summary>
    public DbSet<Core.Webhooks.WebhookDelivery> WebhookDeliveries => Set<Core.Webhooks.WebhookDelivery>();

    /// <summary>AI-01 and AI-07 (ADR 0062): each workspace's AI settings.</summary>
    public DbSet<Core.Ai.WorkspaceAiSettings> WorkspaceAiSettings => Set<Core.Ai.WorkspaceAiSettings>();

    /// <summary>AI-07 (ADR 0062): every AI call, for the usage chart and the monthly limit.</summary>
    public DbSet<Core.Ai.AiUsage> AiUsage => Set<Core.Ai.AiUsage>();

    /// <summary>AI-02 to AI-05 (ADR 0062): changes the AI proposes, until someone accepts or rejects them.</summary>
    public DbSet<Core.Ai.AiSuggestion> AiSuggestions => Set<Core.Ai.AiSuggestion>();

    /// <summary>AI-02 (ADR 0062): workspaces' own wording of the prompt templates.</summary>
    public DbSet<Core.Ai.AiPromptOverride> AiPromptOverrides => Set<Core.Ai.AiPromptOverride>();

    /// <summary>SEC-20 (ADR 0091): honey traps that were triggered, for <c>HoneyTraps:RetentionDays</c>.</summary>
    public DbSet<Core.HoneyTraps.HoneyTrapIncident> HoneyTrapIncidents => Set<Core.HoneyTraps.HoneyTrapIncident>();

    /// <summary>SEC-20 (ADR 0091): the accounts and IP addresses blocked now.</summary>
    public DbSet<Core.HoneyTraps.AccessBlock> AccessBlocks => Set<Core.HoneyTraps.AccessBlock>();

    /// <summary>
    /// SEC-08 (ADR 0037): the one workspace whose memberships this context sees, for a request made with an API token
    /// limited to it (<see cref="QueryFilters.TokenWorkspace"/>); null sees every workspace.
    /// </summary>
    public Guid? MembershipWorkspace { get; private set; }

    /// <summary>
    /// SEC-08 (ADR 0037): from now on, memberships of every other workspace are left out of every query of this context,
    /// so the request acts as if the person belonged to <paramref name="workspaceId"/> only.
    /// </summary>
    public void LimitMembershipsTo(Guid workspaceId) => MembershipWorkspace = workspaceId;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        base.OnModelCreating(builder);
        builder.ApplyConfigurationsFromAssembly(typeof(NabuDbContext).Assembly);

        // SEC-08 (ADR 0037): a request made with a token limited to one workspace sees no other membership. EF Core reads
        // MembershipWorkspace from the context running each query, not from the one the model was built with.
        builder.Entity<WorkspaceMember>().HasQueryFilter(QueryFilters.TokenWorkspace, m => MembershipWorkspace == null || m.WorkspaceId == MembershipWorkspace);
        builder.Entity<WorkspaceMember>().HasQueryFilter(QueryFilters.GuestsAllowed, m => m.Role != WorkspaceRole.Guest || Workspaces.Any(w => w.Id == m.WorkspaceId && w.AllowGuests));

        // SEC-16: OpenIddict applications, authorizations, scopes and tokens for the extension and API sign-in.
        // Registered here (not on the options) so the design-time model matches the runtime model.
        builder.UseOpenIddict<Guid>();
    }
}
