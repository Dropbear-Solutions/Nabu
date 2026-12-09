using System.Globalization;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Nabu.Web.Accounts;
using Nabu.Web.Configuration;

namespace Nabu.Web.Security;

/// <summary>SEC-11: <c>RateLimiting</c> settings.</summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>Sign-in, registration, password reset and setup form posts per client address per window.</summary>
    public int SignInPermitLimit { get; set; } = 10;

    public TimeSpan SignInWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Actions that send email (invitations, test emails) per user per window.</summary>
    public int EmailPermitLimit { get; set; } = 30;

    public TimeSpan EmailWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Form posts on pages that take image uploads (profile pictures, later screenshots) per user per window.</summary>
    public int UploadPermitLimit { get; set; } = 60;

    public TimeSpan UploadWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Recording API calls (starting, uploading steps, completing) per user per window (CAP-08).</summary>
    public int RecordingPermitLimit { get; set; } = 600;

    public TimeSpan RecordingWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Share-link pages and their images (SHR-02) per client address (or signed-in user) per window.</summary>
    public int ShareLinkPermitLimit { get; set; } = 600;

    public TimeSpan ShareLinkWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Exports started (EXP-01, EXP-02, EXP-09) per user per window. Each one runs a job, a PDF a browser.</summary>
    public int ExportPermitLimit { get; set; } = 30;

    public TimeSpan ExportWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Bulk actions started (LIB-09) per user per window. Each runs a job over up to 500 guides.</summary>
    public int BulkActionPermitLimit { get; set; } = 20;

    public TimeSpan BulkActionWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>SEC-08: API requests made with one personal access token or API key per window, of any method.</summary>
    /// <summary>AI-02 to AI-06 (ADR 0062): requests to the AI per user per window. Each one is one or more paid calls.</summary>
    public int AiPermitLimit { get; set; } = 30;

    public TimeSpan AiWindow { get; set; } = TimeSpan.FromMinutes(10);

    public int ApiTokenPermitLimit { get; set; } = 600;

    public TimeSpan ApiTokenWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>EXT-03 (ADR 0065): test messages sent to webhooks per user per window: each one calls another server.</summary>
    public int WebhookTestPermitLimit { get; set; } = 10;

    public TimeSpan WebhookTestWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Password reset emails sent to one account per window; more requests are ignored without saying so.</summary>
    public int PasswordResetEmailPermitLimit { get; set; } = 3;

    public TimeSpan PasswordResetEmailWindow { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>SEC-11: rate-limit policies built on ASP.NET Core's rate limiter middleware.</summary>
public static partial class RateLimits
{
    public const string SignIn = "sign-in";
    public const string Email = "email";
    public const string Upload = "upload";
    public const string Recording = "recording";
    public const string ShareLink = "share-link";
    public const string Export = "export";
    public const string BulkAction = "bulk-action";
    public const string WebhookTest = "webhook-test";
    public const string Ai = "ai";

    public static IServiceCollection AddNabuRateLimits(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RateLimitOptions>().Bind(configuration.GetSection(RateLimitOptions.SectionName));
        services.AddSingleton<PasswordResetEmailLimiter>();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RateLimits));
                LogRejected(logger, context.HttpContext.Request.Path);
                return ValueTask.CompletedTask;
            };

            // SEC-08 (ADR 0037): every request made with a personal access token or an API key counts, per token.
            options.GlobalLimiter = ApiTokenLimiter.Create();

            // Only form posts count: viewing the sign-in page is never limited.
            options.AddPolicy(SignIn, context =>
            {
                if (!HttpMethods.IsPost(context.Request.Method))
                {
                    return RateLimitPartition.GetNoLimiter(string.Empty);
                }

                var settings = context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = settings.SignInPermitLimit,
                    Window = settings.SignInWindow,
                    QueueLimit = 0,
                });
            });
            options.AddPolicy(Email, context => PostsPerUser(context, settings => (settings.EmailPermitLimit, settings.EmailWindow)));
            options.AddPolicy(Upload, context => PostsPerUser(context, settings => (settings.UploadPermitLimit, settings.UploadWindow)));
            // Recording API v1.1 (ADR 0045) uploads steps and chunks of screenshots with PUT: they count as posts do.
            options.AddPolicy(Recording, context => PostsPerUser(context, settings => (settings.RecordingPermitLimit, settings.RecordingWindow), includePut: true));
            options.AddPolicy(Export, context => PostsPerUser(context, settings => (settings.ExportPermitLimit, settings.ExportWindow)));
            options.AddPolicy(BulkAction, context => PostsPerUser(context, settings => (settings.BulkActionPermitLimit, settings.BulkActionWindow)));
            options.AddPolicy(Ai, context => PostsPerUser(context, settings => (settings.AiPermitLimit, settings.AiWindow)));

            // EXT-03 (ADR 0065): a webhook's test message, from the API or from the "Ping" handler of its page (the
            // page's other forms are not counted).
            options.AddPolicy(WebhookTest, context =>
                context.Request.Query.TryGetValue("handler", out var handler) && !string.Equals(handler, "Ping", StringComparison.OrdinalIgnoreCase)
                    ? RateLimitPartition.GetNoLimiter(string.Empty)
                    : PostsPerUser(context, settings => (settings.WebhookTestPermitLimit, settings.WebhookTestWindow)));

            // Every request counts: share links are opened without signing in, so this is the only brake on them.
            options.AddPolicy(ShareLink, context =>
            {
                var settings = context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(context.User.FindUserId()?.ToString("N") ?? ClientKey(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = settings.ShareLinkPermitLimit,
                    Window = settings.ShareLinkWindow,
                    QueueLimit = 0,
                });
            });
        });
        return services;
    }

    // Each policy has its own limiter, so the same user key in two policies counts separately. The rate limiter runs
    // after authentication, so signed-in callers (cookie or bearer token) are counted per user, not per address.
    private static RateLimitPartition<string> PostsPerUser(HttpContext context, Func<RateLimitOptions, (int Limit, TimeSpan Window)> select, bool includePut = false)
    {
        if (!HttpMethods.IsPost(context.Request.Method) && !(includePut && HttpMethods.IsPut(context.Request.Method)))
        {
            return RateLimitPartition.GetNoLimiter(string.Empty);
        }

        var (limit, window) = select(context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value);
        var key = context.User.FindUserId()?.ToString("N") ?? ClientKey(context);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limit,
            Window = window,
            QueueLimit = 0,
        });
    }

    /// <summary>The client address (after forwarded headers); IPv6 clients are grouped by their /64 network.</summary>
    internal static string ClientKey(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? ForwardedHeadersSetup.Mask(address, 64) + "/64"
            : address.ToString();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate limit reached for {Path}")]
    private static partial void LogRejected(ILogger logger, PathString path);
}
