using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Identity;

/// <summary>
/// NFR-09 (ASVS 6.2.12, maintainer decision Q14): <c>Identity:Password:BreachedPasswordCheck</c>. Off by default: when
/// on, every new or changed password is looked up in Have I Been Pwned's Pwned Passwords range API, which receives only
/// the first five hex characters of the password's SHA-1 hash (k-anonymity), over HTTPS, with padded answers.
/// </summary>
public sealed class BreachedPasswordCheckOptions
{
    public const string SectionName = IdentityPolicy.PasswordSection + ":BreachedPasswordCheck";

    /// <summary>The public Pwned Passwords range API; a five-character hash prefix is added to it.</summary>
    public const string DefaultRangeApiUrl = "https://api.pwnedpasswords.com/range/";

    /// <summary>Off by default: turning it on sends a hash prefix of every new password to an outside service.</summary>
    public bool Enabled { get; set; }

    /// <summary>The range API, ending in <c>/</c>: Have I Been Pwned's, or a copy an organisation runs itself. https only.</summary>
    public string RangeApiUrl { get; set; } = DefaultRangeApiUrl;

    /// <summary>How long to wait for an answer before accepting the password unchecked (1 to 30 seconds).</summary>
    public int TimeoutSeconds { get; set; } = 3;
}

/// <summary>Refuses a range API that is not https, or a timeout that is out of range, at start-up.</summary>
internal sealed class BreachedPasswordCheckOptionsValidator : IValidateOptions<BreachedPasswordCheckOptions>
{
    public ValidateOptionsResult Validate(string? name, BreachedPasswordCheckOptions options)
    {
        var failures = new List<string>();
        if (!Uri.TryCreate(options.RangeApiUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            failures.Add($"{BreachedPasswordCheckOptions.SectionName}:RangeApiUrl must be an https address such as {BreachedPasswordCheckOptions.DefaultRangeApiUrl}.");
        }

        if (options.TimeoutSeconds is < 1 or > 30)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{BreachedPasswordCheckOptions.SectionName}:TimeoutSeconds is {options.TimeoutSeconds}; it must be between 1 and 30."));
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>What looking a password up in the breach list found.</summary>
public enum BreachedPasswordResult
{
    /// <summary>The check is off, or the password is not in the list.</summary>
    NotFound,

    /// <summary>The password appears in at least one known breach.</summary>
    Found,

    /// <summary>The service could not be reached or gave no usable answer: the password is accepted (fail open).</summary>
    Unavailable,
}

/// <summary>
/// NFR-09 (Q14): looks passwords up in a Pwned Passwords range API. Only the first five hex characters of the SHA-1
/// hash leave the server; the answer lists every suffix with that prefix (padded with dummy entries whose count is
/// 0, so the size of the answer gives nothing away), and the match is made here. When the service cannot be reached
/// the check fails open: it is a second line of defence behind the length and guessability rules, and an outage of an
/// outside service must not stop people from setting passwords. Nothing about the password, its hash or the prefix is
/// logged or traced.
/// </summary>
public sealed partial class BreachedPasswordChecker(IHttpClientFactory clients, IOptions<BreachedPasswordCheckOptions> options, ILogger<BreachedPasswordChecker> logger)
{
    /// <summary>The <see cref="IHttpClientFactory"/> client, with its short timeout and no request logging.</summary>
    public const string ClientName = "pwned-passwords";

    /// <summary>Marks the request so that tracing leaves it out (its address holds the hash prefix).</summary>
    public static readonly HttpRequestOptionsKey<bool> PasswordCheckRequest = new("Nabu.BreachedPasswordCheck");

    private const int PrefixLength = 5;

    public bool IsEnabled => options.Value.Enabled;

    public async Task<BreachedPasswordResult> CheckAsync(string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        var settings = options.Value;
        if (!settings.Enabled || password.Length == 0)
        {
            return BreachedPasswordResult.NotFound;
        }

        var (prefix, suffix) = Split(password);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(settings.RangeApiUrl), prefix));
            request.Headers.Add("Add-Padding", "true");
            request.Headers.UserAgent.ParseAdd("Nabu-password-check");
            request.Options.Set(PasswordCheckRequest, true);
            using var client = clients.CreateClient(ClientName);
            client.Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogUnavailable(logger, "HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                return BreachedPasswordResult.Unavailable;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return Contains(body, suffix) ? BreachedPasswordResult.Found : BreachedPasswordResult.NotFound;
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or TimeoutException) && !cancellationToken.IsCancellationRequested)
        {
            // The exception's message can hold the address, so only its type is logged.
            LogUnavailable(logger, ex.GetType().Name);
            return BreachedPasswordResult.Unavailable;
        }
    }

    /// <summary>The upper-case hex SHA-1 of the password, split into the five characters sent and the rest kept here.</summary>
    internal static (string Prefix, string Suffix) Split(string password)
    {
        // SHA-1 is what the Pwned Passwords list is keyed by; it is used for the look-up only, never to store anything.
#pragma warning disable CA5350
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password)));
#pragma warning restore CA5350
        return (hash[..PrefixLength], hash[PrefixLength..]);
    }

    /// <summary>Whether the range answer lists <paramref name="suffix"/> with a count above 0 (padding entries have 0).</summary>
    internal static bool Contains(string body, string suffix)
    {
        foreach (var line in body.AsSpan().EnumerateLines())
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            if (line[..colon].Trim().Equals(suffix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                && count > 0)
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The breached password check could not reach its service ({Reason}); the password was accepted unchecked")]
    private static partial void LogUnavailable(ILogger logger, string reason);
}
