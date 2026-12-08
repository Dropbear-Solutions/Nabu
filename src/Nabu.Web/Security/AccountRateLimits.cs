using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Nabu.Web.Accounts;

namespace Nabu.Web.Security;

/// <summary>
/// SEC-11, SEC-08 (ADR 0037): the per-token API limit, used as the rate limiter's global limiter. Every request made with
/// a personal access token or an API key counts, whatever its method, in a window per token
/// (<see cref="RateLimitOptions.ApiTokenPermitLimit"/>, <see cref="RateLimitOptions.ApiTokenWindow"/>); beyond it the API
/// answers 429 with Retry-After. Requests signed in otherwise are left to the endpoints' own policies.
/// </summary>
internal static class ApiTokenLimiter
{
    public static PartitionedRateLimiter<HttpContext> Create() => PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (context.User.FindApiTokenId() is not { } tokenId)
        {
            return RateLimitPartition.GetNoLimiter(string.Empty);
        }

        var settings = context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        return RateLimitPartition.GetFixedWindowLimiter("token:" + tokenId.ToString("N"), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = settings.ApiTokenPermitLimit,
            Window = settings.ApiTokenWindow,
            QueueLimit = 0,
        });
    });
}

/// <summary>
/// SEC-11: at most <see cref="RateLimitOptions.PasswordResetEmailPermitLimit"/> password reset emails to one account per
/// <see cref="RateLimitOptions.PasswordResetEmailWindow"/> (a sliding window), however many browsers or addresses ask,
/// so nobody can fill a person's inbox with them. A request beyond it gets the same answer as any other, so the limit
/// says nothing about whether an address has an account. Counted in memory on each server, like the other limits.
/// </summary>
public sealed class PasswordResetEmailLimiter(IOptions<RateLimitOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> _limiter = PartitionedRateLimiter.Create<Guid, Guid>(userId =>
        RateLimitPartition.GetSlidingWindowLimiter(userId, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = options.Value.PasswordResetEmailPermitLimit,
            Window = options.Value.PasswordResetEmailWindow,
            SegmentsPerWindow = 6,
            QueueLimit = 0,
        }));

    /// <summary>Whether one more reset email may go to the account now; it is counted if so.</summary>
    public bool TryAcquire(Guid userId)
    {
        using var lease = _limiter.AttemptAcquire(userId);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
