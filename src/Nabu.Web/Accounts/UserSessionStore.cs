using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>SEC-12 (ADR 0038): server-side sign-in sessions for the sign-in cookie.</summary>
internal static class ServerSessions
{
    /// <summary>Keeps the sign-in cookie's tickets in <c>UserSessions</c>; the cookie holds only the session's ID.</summary>
    public static IServiceCollection AddNabuServerSessions(this IServiceCollection services)
    {
        services.AddSingleton<UserSessionStore>();
        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
            .Configure<UserSessionStore>((options, store) => options.SessionStore = store);

        // The browser extensions signed in to the account are listed and signed out with the sessions.
        services.AddScoped<ExtensionSignIns>();
        return services;
    }

    /// <summary>The session of this request, when it is signed in with the sign-in cookie.</summary>
    public static Guid? CurrentSessionId(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<UserSessionFeature>()?.SessionId;
    }
}

/// <summary>The session this request is signed in with (set when the cookie's session is read or created), and when it began.</summary>
internal sealed record UserSessionFeature(Guid SessionId, DateTime CreatedUtc);

/// <summary>
/// SEC-12 (ADR 0038): the sign-in cookie's ticket store. The cookie carries only a random session ID; the ticket is kept
/// in <c>UserSessions</c>, serialized with <see cref="TicketSerializer"/> and protected with Data Protection, with the
/// browser's user agent and address so people can tell their sessions apart. Deleting the row ends the session: the
/// browser's next request is not signed in, and its cookie is deleted. The last-seen time and the address are
/// refreshed at most every <see cref="SeenInterval"/>. Each operation uses a database context of its own, so it never
/// saves changes the request has not saved itself.
/// </summary>
internal sealed partial class UserSessionStore(
    IServiceScopeFactory scopes,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    ILogger<UserSessionStore> logger) : ITicketStore
{
    /// <summary>Data Protection purpose of the stored tickets.</summary>
    public const string ProtectionPurpose = "Nabu.UserSessions.v1";

    /// <summary>How long a session lasts when its ticket names no expiry (the cookie's sliding lifetime).</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(14);

    /// <summary>The last-seen time and address are written at most this often, not on every request.</summary>
    public static readonly TimeSpan SeenInterval = TimeSpan.FromMinutes(5);

    private readonly IDataProtector _protector = dataProtection.CreateProtector(ProtectionPurpose);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public Task<string> StoreAsync(AuthenticationTicket ticket) => StoreCoreAsync(ticket, null, CancellationToken.None);

    public Task<string> StoreAsync(AuthenticationTicket ticket, CancellationToken cancellationToken) => StoreCoreAsync(ticket, null, cancellationToken);

    public Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) => StoreCoreAsync(ticket, httpContext, cancellationToken);

    public Task RenewAsync(string key, AuthenticationTicket ticket) => RenewCoreAsync(key, ticket, null, CancellationToken.None);

    public Task RenewAsync(string key, AuthenticationTicket ticket, CancellationToken cancellationToken) => RenewCoreAsync(key, ticket, null, cancellationToken);

    public Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken) => RenewCoreAsync(key, ticket, httpContext, cancellationToken);

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => RetrieveCoreAsync(key, null, CancellationToken.None);

    public Task<AuthenticationTicket?> RetrieveAsync(string key, CancellationToken cancellationToken) => RetrieveCoreAsync(key, null, cancellationToken);

    public Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) => RetrieveCoreAsync(key, httpContext, cancellationToken);

    public Task RemoveAsync(string key) => RemoveCoreAsync(key, CancellationToken.None);

    public Task RemoveAsync(string key, CancellationToken cancellationToken) => RemoveCoreAsync(key, cancellationToken);

    public Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken) => RemoveCoreAsync(key, cancellationToken);

    /// <summary>The user agent as the session list keeps it: at most <see cref="UserSession.UserAgentMaxLength"/> characters.</summary>
    internal static string? UserAgentOf(HttpContext? context)
    {
        var agent = context?.Request.Headers.UserAgent.ToString().Trim();
        return string.IsNullOrEmpty(agent) ? null : agent.Length > UserSession.UserAgentMaxLength ? agent[..UserSession.UserAgentMaxLength] : agent;
    }

    /// <summary>The client's address after the forwarded headers of a trusted proxy (DEP-18); IPv4 clients as IPv4.</summary>
    internal static string? AddressOf(HttpContext? context)
    {
        var address = context?.Connection.RemoteIpAddress;
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            // A link-local address's zone (%eth0) says nothing about the client.
            address = new IPAddress(address.GetAddressBytes());
        }

        var text = address.ToString();
        return text.Length > UserSession.IpAddressMaxLength ? text[..UserSession.IpAddressMaxLength] : text;
    }

    private static Guid? ParseKey(string? key) => Guid.TryParseExact(key, "N", out var id) ? id : null;

    /// <summary>
    /// The browser keeps sending a cookie whose session has ended; it is told to delete it. This happens while the
    /// request is being authenticated, before anything else can sign in on the same response, so a new sign-in's
    /// cookie always comes after the deletion and wins.
    /// </summary>
    private static void ForgetCookie(HttpContext? context)
    {
        if (context is null || context.Response.HasStarted)
        {
            return;
        }

        var options = context.RequestServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        var cookie = options.Cookie.Build(context);
        cookie.Expires = null;
        options.CookieManager.DeleteCookie(context, options.Cookie.Name!, cookie);
    }

    private async Task<string> StoreCoreAsync(AuthenticationTicket ticket, HttpContext? context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var userId = ticket.Principal.FindUserId() ?? throw new InvalidOperationException("A sign-in ticket without a user ID cannot be stored.");
        var now = Now;
        var session = new UserSession
        {
            UserId = userId,
            Ticket = Protect(ticket),
            CreatedUtc = now,
            LastSeenUtc = now,
            ExpiresUtc = ExpiresOf(ticket, now),
            UserAgent = UserAgentOf(context),
            IpAddress = AddressOf(context),
        };
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            db.UserSessions.Add(session);
            await db.SaveChangesAsync(cancellationToken);
        }

        context?.Features.Set(new UserSessionFeature(session.Id, now));
        LogStarted(session.Id, userId);
        return session.Id.ToString("N");
    }

    private async Task<AuthenticationTicket?> RetrieveCoreAsync(string key, HttpContext? context, CancellationToken cancellationToken)
    {
        if (ParseKey(key) is not { } id)
        {
            ForgetCookie(context);
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var row = await db.UserSessions.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => new { s.Ticket, s.LastSeenUtc, s.CreatedUtc })
            .SingleOrDefaultAsync(cancellationToken);
        var ticket = row is null ? null : Unprotect(id, row.Ticket);
        if (ticket is null)
        {
            // Ended here or on another device, cleaned up after it expired, or unreadable (a lost key ring).
            if (row is not null)
            {
                await db.UserSessions.Where(s => s.Id == id).ExecuteDeleteAsync(cancellationToken);
            }

            ForgetCookie(context);
            return null;
        }

        var now = Now;
        if (now - row!.LastSeenUtc >= SeenInterval)
        {
            // One write every few minutes at most, and only by one of several requests arriving together.
            var address = AddressOf(context);
            var due = now - SeenInterval;
            await db.UserSessions.Where(s => s.Id == id && s.LastSeenUtc <= due)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastSeenUtc, now).SetProperty(s => s.IpAddress, s => address ?? s.IpAddress), cancellationToken);
        }

        context?.Features.Set(new UserSessionFeature(id, row.CreatedUtc));
        return ticket;
    }

    /// <summary>
    /// A new ticket for an open session: its sliding expiry moved on, the security stamp was checked, or the person's
    /// details changed. Someone else signing in on a browser whose session is still open takes the session over as a
    /// new one. A session that has ended meanwhile stays ended: nothing is written for it.
    /// </summary>
    private async Task RenewCoreAsync(string key, AuthenticationTicket ticket, HttpContext? context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ParseKey(key) is not { } id || ticket.Principal.FindUserId() is not { } userId)
        {
            return;
        }

        var now = Now;
        var data = Protect(ticket);
        var expires = ExpiresOf(ticket, now);
        var address = AddressOf(context);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var renewed = await db.UserSessions.Where(s => s.Id == id && s.UserId == userId)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Ticket, data)
                    .SetProperty(s => s.ExpiresUtc, expires)
                    .SetProperty(s => s.LastSeenUtc, now)
                    .SetProperty(s => s.IpAddress, s => address ?? s.IpAddress),
                cancellationToken);
        if (renewed == 0)
        {
            var agent = UserAgentOf(context);
            await db.UserSessions.Where(s => s.Id == id)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(s => s.UserId, userId)
                        .SetProperty(s => s.Ticket, data)
                        .SetProperty(s => s.CreatedUtc, now)
                        .SetProperty(s => s.LastSeenUtc, now)
                        .SetProperty(s => s.ExpiresUtc, expires)
                        .SetProperty(s => s.UserAgent, agent)
                        .SetProperty(s => s.IpAddress, address),
                    cancellationToken);
        }
    }

    private async Task RemoveCoreAsync(string key, CancellationToken cancellationToken)
    {
        if (ParseKey(key) is not { } id)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NabuDbContext>().UserSessions.Where(s => s.Id == id).ExecuteDeleteAsync(cancellationToken);
    }

    private static DateTime ExpiresOf(AuthenticationTicket ticket, DateTime now) =>
        ticket.Properties.ExpiresUtc?.UtcDateTime ?? now + DefaultLifetime;

    private byte[] Protect(AuthenticationTicket ticket) => _protector.Protect(TicketSerializer.Default.Serialize(ticket));

    private AuthenticationTicket? Unprotect(Guid id, byte[] data)
    {
        try
        {
            return TicketSerializer.Default.Deserialize(_protector.Unprotect(data));
        }
        catch (CryptographicException)
        {
            LogUnreadable(id);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Session {SessionId} started for user {UserId}")]
    private partial void LogStarted(Guid sessionId, Guid userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session {SessionId} could not be read (the Data Protection key ring changed?); it is ended")]
    private partial void LogUnreadable(Guid sessionId);
}
