using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Email;
using Nabu.Core.Events;
using Nabu.Core.Features;
using Nabu.Core.Generation;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Email;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Imaging;
using Nabu.Infrastructure.Jobs;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Notifications;
using Nabu.Infrastructure.OpenId;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Recordings;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Storage;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.Infrastructure;

public static class DependencyInjection
{
    public const string ReadyTag = "ready";

    /// <summary>Registers persistence, storage and other infrastructure services (DEP-05, DEP-06, DEP-08).</summary>
    public static IServiceCollection AddNabuInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);

        // L10N-01: services localise the messages they return; the web host registers the shared resource.
        services.TryAddSingleton<Microsoft.Extensions.Localization.IStringLocalizer, Localization.NeutralStringLocalizer>();
        services.AddOptions<PublicUrlOptions>().Bind(configuration).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IPublicUrls, PublicUrls>();

        services.AddOptions<DatabaseOptions>().Bind(configuration.GetSection(DatabaseOptions.SectionName));

        // ADR 0020: unfinished features stay off unless switched on in the Features section.
        services.AddOptions<FeatureOptions>().Bind(configuration.GetSection(FeatureOptions.SectionName));
        services.AddOptions<Pages.PageOptions>().Bind(configuration.GetSection(Pages.PageOptions.SectionName));
        services.AddSingleton<IFeatureFlags, FeatureFlags>();
        services.AddOptions<StorageOptions>().Bind(configuration.GetSection(StorageOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();

        // PRV-03, PRV-06 and PRV-10 (ADR 0042): OCR on the server and the detectors.
        services.AddOptions<Privacy.OcrOptions>().Bind(configuration.GetSection(Privacy.OcrOptions.SectionName));
        services.AddSingleton<Privacy.IOcrEngine, Privacy.TesseractOcrEngine>();
        services.AddScoped<Privacy.RedactionService>();
        services.AddScoped<Privacy.RedactionReviewService>();

        // PRV-03, PRV-05 and PRV-07: what Owners and Admins choose on the workspace's redaction page.
        services.AddScoped<Privacy.RedactionSettingsService>();
        services.AddJobHandler<Privacy.FlattenRedactionsJob, Privacy.FlattenRedactionsJobHandler>();
        services.AddJobHandler<Privacy.ScheduleRedactionReviewJob, Privacy.ScheduleRedactionReviewJobHandler>();
        services.AddScoped<IMaintenanceTask, Privacy.RedactionReviewTask>();

        services.AddDbContext<NabuDbContext>((sp, options) =>
        {
            var connectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("Default");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "ConnectionStrings:Default is not set. Supply it as the environment variable ConnectionStrings__Default.");
            }

            options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(5));
            options.AddInterceptors(sp.GetRequiredService<JobSignalInterceptor>());
        });
        services.AddSingleton<DatabaseMigrator>();
        services.AddSingleton<FullTextSearch>();

        services.AddDataProtection()
            .SetApplicationName("Nabu")
            .PersistKeysToDbContext<NabuDbContext>();

        // SEC-10: with storage encryption on, the key ring is encrypted too (KeyRingEncryption); NFR-09 (ADR 0087): with
        // the ML-KEM key as well, when one is set.
        services.AddSingleton<StorageEncryptionKeys>();
        services.AddOptions<KeyManagementOptions>().Configure<StorageEncryptionKeys>((keys, encryption) =>
        {
            if (encryption.MasterKey is { } storageKey)
            {
                keys.XmlEncryptor = new KeyRingXmlEncryptor(KeyRingEncryption.DeriveKey(storageKey), encryption.MlKem);
            }
        });

        services.AddSingleton<LocalDiskBlobStore>();
        services.AddSingleton<AzureBlobStore>();
        services.AddScoped<StorageMigration>();
        services.AddOptions<BackupOptions>().Bind(configuration.GetSection(BackupOptions.SectionName));
        services.AddSingleton<SqlServerEngine>();
        services.AddScoped<BackupService>();
        services.AddSingleton<IBlobStore>(sp =>
        {
            // DEP-06 (ADR 0050): the configured store, with SEC-10 encryption at rest around it when switched on.
            var storage = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
            IBlobStore store = storage.IsAzureBlob ? sp.GetRequiredService<AzureBlobStore>() : sp.GetRequiredService<LocalDiskBlobStore>();
            if (!storage.Encryption.Enabled)
            {
                return store;
            }

            var keys = sp.GetRequiredService<StorageEncryptionKeys>();
            return new EncryptedBlobStore(store, keys.MasterKey!, keys.MlKem, sp.GetRequiredService<ILogger<EncryptedBlobStore>>());
        });

        services.AddScoped<AppSecretStore>();
        services.AddSingleton<MediaUrlSigner>();
        services.AddSingleton<IImageProcessor, SkiaImageProcessor>();
        services.AddSingleton<IStepImageRenderer, SkiaStepImageRenderer>();

        AddJobs(services, configuration);
        AddEvents(services, configuration);
        AddEmail(services, configuration);
        AddAccounts(services, configuration);
        AddGuides(services);
        AddExports(services, configuration);
        AddNotifications(services, configuration);
        AddHoneyTraps(services, configuration);
        return services;
    }

    /// <summary>SEC-20 (ADR 0091): honey traps, off unless the operator turns them on; the web app sets the traps themselves.</summary>
    private static void AddHoneyTraps(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<HoneyTrapOptions>().Bind(configuration.GetSection(HoneyTrapOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<HoneyTrapOptions>, HoneyTrapOptionsValidator>();
        services.AddSingleton<HoneyTrapRules>();
        services.AddSingleton<BlockList>();
        services.AddHostedService<BlockListRefresh>();
        services.AddSingleton<HoneyTrapService>();
        services.AddScoped<AccessBlockService>();
        services.AddScoped<HoneyTrapAlerts>();
        services.AddScoped<CloudflareAddressList>();
        services.AddSingleton<CloudflareStatus>();
        services.AddHttpClient(CloudflareAddressList.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
        services.AddJobHandler<HoneyTrapFollowUpJob, HoneyTrapFollowUpJobHandler>();
        services.AddScoped<IMaintenanceTask, HoneyTrapHousekeeping>();
        if (configuration.GetValue(HoneyTrapOptions.SectionName + ":" + nameof(HoneyTrapOptions.Enabled), false))
        {
            // NFR-08: a worker of its own, so that an attack, or a Cloudflare that does not answer, holds up no other work.
            services.AddJobLane(HoneyTrapFollowUpJob.JobType, 1);
        }
    }

    /// <summary>Guides, their permissions (SEC-15), step images (IMG-08, PRV-02), generation from recordings and imports (EXP-10).</summary>
    private static void AddGuides(IServiceCollection services)
    {
        services.AddSingleton<RichTextSanitizer>();
        services.AddScoped<IPermissionService, PermissionService>();
        services.AddScoped<FolderService>();
        services.AddScoped<TeamService>();
        services.AddScoped<GrantService>();
        services.AddScoped<GuideLibrary>();
        services.AddScoped<GuideService>();
        services.AddScoped<StepService>();
        services.AddScoped<Imports.GuideImportService>();
        services.AddSingleton<StepImageTokens>(); // EDT-06 (ADR 0056): undoing a replaced or removed screenshot

        // EDT-12 (ADR 0057): versions of guides.
        services.AddScoped<VersionService>();
        services.AddScoped<VersionBaseline>();
        services.AddScoped<IOutboxSubscriber, VersionSubscriber>();
        services.AddJobHandler<CreateAutomaticVersionJob, CreateAutomaticVersionJobHandler>();
        services.AddScoped<IMaintenanceTask, VersionRetentionTask>();

        // COL-04 (ADR 0058): approvals and published versions.
        services.AddScoped<ApprovalPolicy>();
        services.AddScoped<GuideReaders>();
        services.AddScoped<StepSources>();
        services.AddScoped<ReviewService>();
        services.AddJobHandler<PublishExistingGuidesJob, PublishExistingGuidesJobHandler>();
        services.AddJobHandler<PublishedSearchTextJob, PublishedSearchTextJobHandler>();
        services.AddScoped<PublishedSearchTextScheduler>();
        services.AddScoped<IMaintenanceTask>(provider => provider.GetRequiredService<PublishedSearchTextScheduler>());

        // PAG-01 to PAG-05 (ADR 0059): pages (their limits are bound in AddNabuInfrastructure).
        services.AddScoped<Pages.PageService>();
        services.AddScoped<Pages.PageTemplateService>();
        services.AddScoped<Pages.PageVersionService>();
        services.AddScoped<Pages.PageReaders>();
        services.AddScoped<Pages.PageMediaAuthorizer>();
        services.AddJobHandler<Pages.RenderPageImagesJob, Pages.RenderPageImagesJobHandler>();
        services.AddScoped<SharingService>();
        services.AddSingleton<ShareLinkPasswordAttempts>();

        // COL-05 (ADR 0041): giving a guide to someone else.
        services.AddScoped<OwnershipService>();
        services.AddScoped<GuideMediaService>();
        services.AddScoped<ContentStore>();
        services.AddScoped<GuideMediaAuthorizer>();

        // CAP-08, GEN-01 to GEN-04 and GEN-07: recording uploads and guide generation; L10N-03: in the recorder's language.
        services.AddSingleton<ITextTemplates, Localization.LocalizedTextTemplates>();
        services.AddSingleton<IStepTextGenerator, TemplateStepTextGenerator>();
        services.AddSingleton<GuidePlanner>();
        services.AddScoped<RecordingService>();
        services.AddJobHandler<GenerateGuideJob, GenerateGuideJobHandler>();
        services.AddJobHandler<RenderStepImagesJob, RenderStepImagesJobHandler>();
        services.AddJobHandler<PurgeDeletedStepJob, PurgeDeletedStepJobHandler>();
        services.AddJobHandler<RekeyStepImagesJob, RekeyStepImagesJobHandler>();
        services.AddScoped<StepImageRekeyScheduler>();
        services.AddScoped<IMaintenanceTask>(provider => provider.GetRequiredService<StepImageRekeyScheduler>());
        services.AddScoped<IMaintenanceTask, RecordingCleanupTask>();
        services.AddSingleton<StorageSweepSchedule>();
        services.AddScoped<IMaintenanceTask, StorageCleanupTask>();

        // LIB-08 (ADR 0031): the trash, and its purge once a workspace's retention ends.
        services.AddScoped<TrashService>();
        services.AddScoped<FolderCommands>();
        services.AddScoped<TagService>();

        // COL-01 to COL-03 (ADR 0040): comments and mentions.
        services.AddSingleton<Comments.CommentHtml>();
        services.AddScoped<Comments.CommentService>();
        services.AddScoped<FavouriteService>();
        services.AddScoped<TrashPurgeTask>();
        services.AddScoped<IMaintenanceTask>(provider => provider.GetRequiredService<TrashPurgeTask>());

        // LIB-09 (ADR 0032): bulk actions, worked through by a resumable job; the web app pushes their progress.
        services.AddScoped<BulkActionService>();
        services.TryAddSingleton<IBulkActionNotifier, NullBulkActionNotifier>();
        services.AddJobHandler<BulkActionJob, BulkActionJobHandler>();
        services.AddScoped<IMaintenanceTask, BulkActionCleanupTask>();
    }

    /// <summary>EXP-01, EXP-02 and EXP-09: exports, built by a job and kept for a day.</summary>
    private static void AddExports(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ExportOptions>().Bind(configuration.GetSection(ExportOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<ExportService>();
        services.AddScoped<GuidePrintDocuments>();
        services.TryAddSingleton<IExportNotifier, NullExportNotifier>();
        services.AddSingleton<ChromiumHost>();
        services.AddHostedService<ChromiumWarmUp>();
        services.AddSingleton<IGuideExporter, PdfGuideExporter>();
        services.AddSingleton<IGuideExporter, MarkdownGuideExporter>();
        services.AddSingleton<IGuideExporter, NativeGuideExporter>();
        services.AddSingleton<IGuideExporter, HtmlGuideExporter>();
        services.AddSingleton<IGuideExporter, WordGuideExporter>();
        services.AddJobHandler<ExportGuideJob, ExportGuideJobHandler>();
        services.AddScoped<IMaintenanceTask, ExportCleanupTask>();

        // ANL-01 to ANL-06 (ADR 0063): readings of guides, their daily counts and the reports on them.
        services.AddOptions<Analytics.AnalyticsOptions>().Bind(configuration.GetSection(Analytics.AnalyticsOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<Analytics.AnalyticsSalts>();
        services.AddScoped<Analytics.ViewRecorder>();

        // ADR 0080: readings come through the outbox; this writes them.
        services.AddScoped<IOutboxSubscriber, Analytics.AnalyticsSubscriber>();
        services.AddScoped<Analytics.AnalyticsReports>();
        services.AddScoped<IMaintenanceTask, Analytics.AnalyticsCleanupTask>();

        // EXT-03 and INT-08 (ADR 0065): webhooks, signed, retried for a day, and only to public addresses.
        services.AddOptions<Webhooks.WebhookOptions>().Bind(configuration.GetSection(Webhooks.WebhookOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<Webhooks.WebhookAddresses>();
        services.AddSingleton<Security.IHostLookup, Security.DnsHostLookup>();
        services.AddSingleton<Webhooks.WebhookSecrets>();
        services.AddHttpClient(Webhooks.WebhookSender.ClientName)
            .ConfigurePrimaryHttpMessageHandler(provider => Webhooks.WebhookSender.CreateHandler(provider.GetRequiredService<Webhooks.WebhookAddresses>()))
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();
        services.AddScoped<Webhooks.WebhookSender>();
        services.AddScoped<Webhooks.WebhookPayloads>();
        services.AddScoped<Webhooks.WebhookService>();
        services.AddScoped<IOutboxSubscriber, Webhooks.WebhookSubscriber>();
        services.AddJobHandler<Webhooks.DeliverWebhookJob, Webhooks.DeliverWebhookJobHandler>();
        services.AddJobLane(Webhooks.DeliverWebhookJob.JobType, configuration.GetValue(Webhooks.WebhookOptions.SectionName + ":Workers", 2));
        services.AddScoped<IMaintenanceTask, Webhooks.WebhookCleanupTask>();

        // AI-01 to AI-08 (ADR 0062): off unless the operator turns it on; every call goes through the gateway.
        services.AddOptions<Ai.AiOptions>().Bind(configuration.GetSection(Ai.AiOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
        services.AddHttpClient(Ai.AiClientFactory.ServerClient)
            .RemoveAllLoggers();
        services.AddHttpClient(Ai.AiClientFactory.WorkspaceClient)
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var options = provider.GetRequiredService<IOptionsMonitor<Ai.AiOptions>>();
                return Security.GuardedConnections.CreateHandler(
                    (host, address) => Ai.AiClientFactory.Allows(options.CurrentValue, host, address),
                    host => new Ai.AiClientFactory.AddressException(host));
            })
            .RemoveAllLoggers();
        services.AddSingleton<Ai.IAiClientFactory, Ai.AiClientFactory>();
        services.AddScoped<Ai.AiSettingsService>();
        services.AddScoped<Ai.AiPrompts>();
        services.AddScoped<Ai.AiInputs>();
        services.AddScoped<Ai.AiGateway>();
        services.AddScoped<Ai.AiSuggestionService>();
        services.AddScoped<Ai.AiDocumentService>();
    }

    /// <summary>ADR 0022: domain events, written to the outbox and delivered to subscribers by a job.</summary>
    private static void AddEvents(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OutboxOptions>().Bind(configuration.GetSection(OutboxOptions.SectionName));
        services.AddSingleton<DomainEventRegistry>();
        services.TryAddScoped<IRequestInfo, NoRequestInfo>();
        services.AddScoped<IDomainEvents, OutboxDomainEvents>();
        services.AddJobHandler<DispatchOutboxMessage, DispatchOutboxMessageHandler>();
        services.AddScoped<IMaintenanceTask, OutboxCleanupTask>();
        services.AddScoped<IMaintenanceTask, OutboxRedeliveryTask>();

        // ADM-04, ADR 0023: the audit log, in its own database that this server may append to and read only. A testing
        // environment may switch it off (Audit:Enabled), and then needs no audit database.
        services.AddOptions<AuditOptions>().Bind(configuration.GetSection(AuditOptions.SectionName));
        services.AddDbContext<AuditDbContext>((sp, options) =>
        {
            var connectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString(DatabaseProvisioner.AuditConnectionName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                if (!sp.GetRequiredService<IOptions<AuditOptions>>().Value.Enabled)
                {
                    // Nothing reads or writes the audit database while the log is off; using it anyway fails at once.
                    return;
                }

                throw new InvalidOperationException(
                    "ConnectionStrings:Audit is not set. The audit log has its own database (ADR 0023): supply ConnectionStrings__Audit and run "
                    + "\"dotnet Nabu.Web.dll db provision\" once (Docker Compose does both). See docs/upgrading.md.");
            }

            options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(5));
        });
        services.AddSingleton<AuditDatabase>();
        services.AddSingleton<DatabaseProvisioner>();
        services.AddScoped<IOutboxSubscriber, AuditSubscriber>();
        services.AddScoped<AuditLogService>();
    }

    /// <summary>
    /// COL-06 and NFR-08 (ADR 0041): notifications made from domain events, the bell (the web app pushes changes), and
    /// email at once or in a daily digest at <c>Notifications:DigestHour</c> in each person's time zone.
    /// </summary>
    private static void AddNotifications(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<NotificationOptions>().Bind(configuration.GetSection(NotificationOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<NotificationService>();
        services.AddScoped<NotificationMail>();
        services.TryAddSingleton<INotificationNotifier, NullNotificationNotifier>();

        // SEC-12, USR-08: the web app closes connections that outlive their request when a sign-in ends.
        services.TryAddSingleton<ISignInsEnded, NullSignInsEnded>();
        services.AddScoped<IOutboxSubscriber, NotificationSubscriber>();
        services.AddJobHandler<NotificationEmailJob, NotificationEmailJobHandler>();
        services.AddJobHandler<NotificationDigestJob, NotificationDigestJobHandler>();
        services.AddScoped<IMaintenanceTask, NotificationDigestTask>();
    }

    /// <summary>NFR-08: the Jobs queue table, its worker and handlers.</summary>
    private static void AddJobs(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<JobOptions>().Bind(configuration.GetSection(JobOptions.SectionName));
        services.AddSingleton<JobSignal>();
        services.AddSingleton<JobSignalInterceptor>();
        services.AddSingleton(sp =>
        {
            var registry = new JobHandlerRegistry();
            foreach (var register in sp.GetServices<Action<JobHandlerRegistry>>())
            {
                register(registry);
            }

            return registry;
        });
        services.AddScoped<IJobQueue, JobQueue>();
        services.AddSingleton<JobProcessor>();
        services.AddHostedService<JobWorker>();

        // NFR-08: failed jobs, for the operator's commands and the workspace dashboard, and what trying some again needs.
        services.AddScoped<FailedJobService>();
        services.AddScoped<IJobRetryPreparation, GenerateGuideRetry>();
        services.AddScoped<IJobRetryPreparation, ExportGuideRetry>();
    }

    /// <summary>ADM-10: email through Microsoft Graph or SMTP, always delivered by the job queue.</summary>
    private static void AddEmail(IServiceCollection services, IConfiguration configuration)
    {
        // SEC-19 and ADM-11: the brief's names (ClientCertificate, ClientSecretExpiresUtc) are accepted as well.
        services.AddOptions<MicrosoftAuthenticationOptions>().Bind(configuration.GetSection(MicrosoftAuthenticationOptions.SectionName)).PostConfigure(options => options.ResolveAliases());
        services.AddOptions<EmailOptions>().Bind(configuration.GetSection(EmailOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>();
        services.AddSingleton<EntraCredentials>();
        services.AddSingleton<IGraphClientFactory, GraphClientFactory>();
        services.AddScoped<SmtpEmailSender>();
        services.AddScoped<GraphEmailSender>();
        services.AddScoped<IEmailSender>(sp => sp.GetRequiredService<IOptions<EmailOptions>>().Value.Provider == EmailProvider.Graph
            ? sp.GetRequiredService<GraphEmailSender>()
            : sp.GetRequiredService<SmtpEmailSender>());
        services.AddScoped<IEmailQueue, EmailQueue>();
        services.AddSingleton<EmailSettingsSummary>();
        services.AddJobHandler<SendEmailJob, SendEmailJobHandler>();

        // ADM-11: daily warnings before the Entra app registration's credential expires.
        services.AddScoped<IMaintenanceTask, EntraCredentialExpiryTask>();
        services.AddJobHandler<EntraCredentialExpiryNotice, EntraCredentialExpiryNoticeHandler>();
    }

    /// <summary>SEC-01, SEC-17, USR-02 to USR-04: account policy and workspaces.</summary>
    private static void AddAccounts(IServiceCollection services, IConfiguration configuration)
    {
        services.AddNabuIdentityPolicy(configuration);
        services.AddOptions<LocalAccountOptions>().Bind(configuration.GetSection(LocalAccountOptions.SectionName));
        services.AddScoped<WorkspaceService>();
        services.AddScoped<WorkspaceDashboardService>();
        services.AddScoped<WorkspaceSlugs>();
        services.AddScoped<ServerWorkspace>();

        // EXP-08 (ADR 0051): the workspace file, written and read by the "workspace export" and "workspace import" commands.
        services.AddScoped<WorkspaceExporter>();
        services.AddScoped<WorkspaceImporter>();

        // USR-08 (ADR 0035): deactivating members, with their content given to someone else.
        services.AddScoped<MemberDeactivationService>();

        // SEC-08 (ADR 0037): personal access tokens and workspace API keys.
        services.AddScoped<ApiTokenService>();
        services.AddScoped<PersonalDataService>();

        // SEC-12 (ADR 0038): server-side sign-in sessions, listed and ended by their person, and their clean-up.
        services.AddScoped<UserSessionService>();
        services.AddScoped<IMaintenanceTask, UserSessionCleanupTask>();

        // SEC-16: OpenIddict's stores (the server itself is configured by the web project).
        services.AddOpenIddict().AddCore(options => options.UseEntityFrameworkCore().UseDbContext<NabuDbContext>().ReplaceDefaultEntities<Guid>());
        services.AddScoped<IMaintenanceTask, OpenIddictPruneTask>();
    }

    /// <summary>DEP-07: readiness checks for the database and the blob store.</summary>
    public static IHealthChecksBuilder AddNabuReadinessChecks(this IHealthChecksBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .AddDbContextCheck<NabuDbContext>("database", HealthStatus.Unhealthy, [ReadyTag])
            .AddCheck<AuditDatabaseHealthCheck>("audit-database", HealthStatus.Unhealthy, [ReadyTag])
            .AddCheck<BlobStoreHealthCheck>("blob-store", HealthStatus.Unhealthy, [ReadyTag]);
    }
}
