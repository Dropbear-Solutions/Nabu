using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Media;
using Nabu.Web.Accounts;
using Nabu.Web.Configuration;
using Nabu.Web.Endpoints;
using Nabu.Web.Guides;
using Nabu.Web.HoneyTraps;
using Nabu.Web.Localization;
using Nabu.Web.Observability;
using Nabu.Web.Security;

namespace Nabu.Web;

/// <summary>Composition root: service registration and the HTTP pipeline.</summary>
internal static class NabuWebSetup
{
    public static WebApplicationBuilder AddNabuWeb(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        var configuration = builder.Configuration;

        services.AddNabuInfrastructure(configuration);

        services.AddOptions<ProxyOptions>().Bind(configuration.GetSection(ProxyOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IConfigureOptions<ForwardedHeadersOptions>, ForwardedHeadersSetup>();
        services.AddOptions<ContentSecurityPolicyOptions>();
        services.AddOptions<SiteOptions>().Bind(configuration.GetSection(SiteOptions.SectionName));

        // NFR-09 (ADR 0073, ASVS 3.4.1): a year of HSTS for this host and its subdomains; the Hsts section changes it
        // (for example IncludeSubDomains false when Nabu shares a domain with sites still on HTTP).
        services.AddHsts(options =>
        {
            options.MaxAge = TimeSpan.FromDays(365);
            options.IncludeSubDomains = true;
        });
        services.Configure<HstsOptions>(configuration.GetSection("Hsts"));

        // ASVS 13.4.6: Kestrel does not name itself (IIS's own header is removed in web.config).
        builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

        services.AddHealthChecks().AddNabuReadinessChecks();
        builder.AddNabuTelemetry(); // DEP-10 (ADR 0053), off unless Telemetry:Enabled
        services.AddProblemDetails();
        services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddOpenApi("v1", Endpoints.ApiDocument.Configure);

        // Export progress (EXP-01, EXP-02, EXP-09) is the only use of SignalR in v0.1: one server, no backplane.
        services.AddSignalR().AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddSingleton<IUserIdProvider, NabuUserIdProvider>();
        services.Replace(ServiceDescriptor.Singleton<IExportNotifier, SignalRExportNotifier>());
        services.Replace(ServiceDescriptor.Singleton<Nabu.Infrastructure.Library.IBulkActionNotifier, SignalRBulkActionNotifier>());

        // COL-06 (ADR 0041): the notification bell is told of changes over SignalR.
        services.Replace(ServiceDescriptor.Singleton<Nabu.Infrastructure.Notifications.INotificationNotifier, Notifications.SignalRNotificationNotifier>());

        // SEC-12, USR-08: a hub connection closes when the sign-in it was opened with ends.
        services.AddSingleton<LiveConnections>();
        services.Replace(ServiceDescriptor.Singleton<Nabu.Infrastructure.Identity.ISignInsEnded>(provider => provider.GetRequiredService<LiveConnections>()));
        services.AddHostedService<LiveConnectionSweep>();
        services.Replace(ServiceDescriptor.Scoped<IRequestInfo, HttpRequestInfo>());
        services.AddNabuLocalization();
        services.AddSingleton<ClientStrings>();

        // PAG-01 (ADR 0059): what the page viewer shows each reader.
        services.AddScoped<Pages.Pages.PageContentBuilder>();

        // BRD-01 and BRD-04 (ADR 0066): the workspace whose logo and colour a page wears.
        services.AddScoped<Workspaces.PageBrand>();

        // SHR-04 (ADR 0060): links a visitor unlocked with their password.
        services.AddSingleton<Guides.ShareLinkUnlocks>();
        services.AddNabuAccounts();
        services.AddNabuServerSessions();
        services.AddNabuMicrosoftSignIn(configuration);
        services.AddNabuOpenIdConnectProviders(configuration);
        services.AddNabuOpenIdServer(configuration);
        services.AddNabuSignInSessions(configuration); // NFR-09 (ADR 0073): after the cookie and the OpenID Connect server
        services.AddNabuApiTokens();
        services.AddNabuRateLimits(configuration);
        services.AddNabuHoneyTraps(); // SEC-20 (ADR 0091), off unless HoneyTraps:Enabled
        services.AddSingleton<IValidateOptions<LocalAccountOptions>, SignInMethodsValidator>();
        services.AddOptions<LocalAccountOptions>().ValidateOnStart();
        services.AddRazorPages(options =>
            {
                options.Conventions.AuthorizeFolder("/Workspace", Workspaces.Policies.WorkspaceAdmin);

                // USR-11 (ADR 0034): library and admin pages live under /w/{slug}; links to them name the workspace.
                options.Conventions.Add(new Workspaces.WorkspaceRouteConvention());
                options.Conventions.ConfigureFilter(new Workspaces.WorkspacePageFilter());
            })

            // L10N-01: [Display(Name)] and validation messages are keys of the shared resource (ADR 0029).
            .AddDataAnnotationsLocalization(options => options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)));
        services.Replace(ServiceDescriptor.Singleton<Microsoft.AspNetCore.Mvc.Routing.IUrlHelperFactory>(
            new Workspaces.WorkspaceUrlHelperFactory(new Microsoft.AspNetCore.Mvc.Routing.UrlHelperFactory())));
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "RequestVerificationToken";
            options.Cookie.Name = "__Host-nabu-af";
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });

        return builder;
    }

    /// <summary>DEP-05: apply migrations at startup unless <c>Database:AutoMigrate</c> is false.</summary>
    public static async Task InitialiseAsync(this WebApplication app)
    {
        // NFR-09 (ADR 0087): whether this system's OpenSSL (or Windows) can do post-quantum ML-KEM.
        app.Logger.LogInformation("{PostQuantum}", Security.PostQuantumSupport.Describe());

        var stopping = app.Lifetime.ApplicationStopping;
        var database = app.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        if (database.AutoMigrate)
        {
            await app.Services.GetRequiredService<DatabaseMigrator>().MigrateAsync(stopping);
        }

        // ADR 0023: refuse to start with an audit database this server could rewrite, or one not provisioned yet.
        await app.Services.GetRequiredService<AuditDatabase>().VerifyAsync(stopping);

        // ADR 0027: images saved before v0.5 move to content-addressed storage in the background.
        await using (var upgrade = app.Services.CreateAsyncScope())
        {
            await upgrade.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Guides.StepImageRekeyScheduler>().RunAsync(stopping);

            // COL-04 (ADR 0058, amended 2026-12-10): versions published before their words were kept for search get them.
            await upgrade.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Guides.PublishedSearchTextScheduler>().RunAsync(stopping);

            // USR-11 (ADR 0034): workspaces from before get their address under /w/ (safe with several servers starting).
            await upgrade.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Workspaces.WorkspaceSlugs>().AssignMissingAsync(stopping);
        }

        await app.Services.GetRequiredService<MediaUrlSigner>().InitializeAsync(app.Services, stopping);
        await OpenIdServer.InitializeAsync(app.Services, app.Logger, stopping);

        var microsoft = app.Services.GetRequiredService<IOptions<MicrosoftAuthenticationOptions>>().Value;
        if (microsoft.Enabled && !MicrosoftSignIn.IsConfigured(microsoft))
        {
            app.Logger.LogWarning(
                "Microsoft sign-in is enabled but Authentication:Microsoft:TenantId and ClientId are not set, so the "
                + "'Sign in with Microsoft' button is hidden. See docs/microsoft-setup.md.");
        }

        // The brief's v1 names replace a few settings; the old ones still work, and win while they are set.
        foreach (var (old, renamed) in Nabu.Infrastructure.Configuration.OldSettingNames.InUse(app.Configuration))
        {
            app.Logger.LogWarning(
                "{Old} is the old name of {New}: it still works, and is used instead of the new name while it is set. "
                + "Move its value to the new name (docs/upgrading.md).", old, renamed);
        }

        // SEC-20 (ADR 0091): who is blocked, before the first request comes in.
        await app.Services.GetRequiredService<Nabu.Infrastructure.HoneyTraps.BlockList>().RefreshAsync(stopping);

        // ADR 0003: until the first account exists, print a one-time setup code.
        await using var scope = app.Services.CreateAsyncScope();
        if (!await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Users.AnyAsync(stopping))
        {
            app.Services.GetRequiredService<SetupCodeService>().Issue();
        }
    }

    public static WebApplication UseNabuPipeline(this WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseMiddleware<RequireHttpsMiddleware>();
        app.UseMiddleware<SecurityHeadersMiddleware>();

        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseExceptionHandler("/Error");
            app.UseHsts();
        }

        // SEC-20 (ADR 0091): a blocked address gets nothing, not even a file.
        app.UseBlockedAddresses();

        // Problem Details for the API; friendly pages for people.
        app.UseWhen(c => c.Request.Path.StartsWithSegments("/api"), api => api.UseStatusCodePages());
        app.UseWhen(c => !c.Request.Path.StartsWithSegments("/api"), pages => pages.UseStatusCodePagesWithReExecute("/Status/{0}"));
        app.UseRouting();
        app.UseAuthentication();
        app.UseBlockedUsers(); // SEC-20, however the account signed in

        // After authentication, so per-user limits (SEC-11) see the user rather than only the client address.
        app.UseRateLimiter();

        // SEC-08 (ADR 0037): a personal access token or API key reaches only the endpoints whose scope it has.
        app.UseMiddleware<ApiScopeMiddleware>();
        app.UseRequestLocalization();

        // SEC-20 (ADR 0091): decoy addresses, the hidden link and decoy guides, once it is known who asks.
        app.UseMiddleware<HoneyTrapMiddleware>();

        // USR-11 (ADR 0034): the workspace in a library or admin address, and redirects from the old addresses.
        app.UseMiddleware<Workspaces.WorkspaceAddressMiddleware>();
        app.UseAuthorization();
        app.UseAntiforgery();

        // DEP-07: liveness has no dependencies; readiness checks the database and the blob store.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(DependencyInjection.ReadyTag) }).AllowAnonymous();

        app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous();
        app.MapBrandEndpoints(); // BRD-01 (ADR 0066)
        app.MapHoneyTrapEndpoints(); // SEC-20 (ADR 0091): robots.txt
        app.MapMediaEndpoints();
        app.MapClientStrings();
        app.MapGuideImageEndpoints();
        app.MapPageFileEndpoints();
        app.MapSharedGuideEndpoints();
        app.MapGuidePrintEndpoints(); // SHR-10 (ADR 0080)
        app.MapConnectEndpoints();
        app.MapHub<ExportHub>(ExportHub.Path);
        app.MapHub<BulkActionHub>(BulkActionHub.Path);
        app.MapHub<Notifications.NotificationHub>(Notifications.NotificationHub.Path);

        var api = app.MapGroup("/api/v1").AddEndpointFilter<ApiAntiforgeryFilter>();
        api.MapServerInfoEndpoints();
        api.MapMeEndpoints();
        api.MapGuideEndpoints();
        api.MapFolderEndpoints();
        api.MapTrashEndpoints(); // LIB-08 (ADR 0084)
        api.MapTagEndpoints();
        api.MapStepEndpoints();
        api.MapVersionEndpoints();
        api.MapAiEndpoints(); // AI-02 to AI-05 (ADR 0062)
        api.MapReviewEndpoints();
        api.MapPageEndpoints();
        api.MapShareEndpoints();
        api.MapAccessEndpoints();
        api.MapCommentEndpoints();
        api.MapOwnerEndpoints();
        api.MapRedactionEndpoints();
        api.MapAuditEndpoints();
        api.MapRedactionSettingsEndpoints();
        api.MapExportEndpoints();
        api.MapAnalyticsEndpoints();
        api.MapMemberEndpoints();
        api.MapWebhookEndpoints();
        api.MapBulkActionEndpoints();
        api.MapRecordingEndpoints();
        api.MapNotificationEndpoints();

        app.MapStaticAssets().AllowAnonymous();
        app.MapRazorPages().WithStaticAssets();
        return app;
    }
}
