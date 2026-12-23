using System.Globalization;
using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>SEC-20 (ADR 0091): the <c>HoneyTraps</c> settings, the server operator's to choose (docs/honey-traps.md).</summary>
public sealed class HoneyTrapOptions
{
    public const string SectionName = "HoneyTraps";

    /// <summary>
    /// The switch for all of it. Off (the default), it is as if there were none: no trap is set, nobody is blocked, those
    /// blocked before are let in again, and Nabu takes its addresses off Cloudflare's list.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Whom a trap blocks, unless the trap has its own <c>Block</c>.</summary>
    public HoneyTrapBlock Block { get; set; } = HoneyTrapBlock.UserOrAddress;

    /// <summary>
    /// How long an IP address stays blocked; <c>00:00:00</c> means until someone lets it back in. Addresses change hands,
    /// and Cloudflare's lists have a limit, so not for ever by default. An account stays blocked until someone lets it in.
    /// </summary>
    public TimeSpan AddressBlockDuration { get; set; } = TimeSpan.FromDays(7);

    /// <summary>IP addresses and networks (CIDR) that are reported but never blocked, such as the office's.</summary>
    public List<string> NeverBlockAddresses { get; set; } = [];

    /// <summary>Email addresses of accounts that are reported but never blocked, nor is the address they come from.</summary>
    public List<string> NeverBlockUsers { get; set; } = [];

    /// <summary>Days an incident is kept (it holds an address, a browser and maybe an account).</summary>
    public int RetentionDays { get; set; } = 90;

    public HoneyTrapAlertOptions Alerts { get; set; } = new();

    public HoneyTrapCloudflareOptions Cloudflare { get; set; } = new();

    /// <summary>The trap <see cref="HoneyTrapKind.DecoyAddress"/>.</summary>
    public DecoyAddressOptions DecoyAddresses { get; set; } = new();

    /// <summary>The trap <see cref="HoneyTrapKind.HiddenLink"/>.</summary>
    public HoneyTrapSwitch HiddenLink { get; set; } = new();

    /// <summary>The trap <see cref="HoneyTrapKind.HiddenField"/>.</summary>
    public HoneyTrapSwitch HiddenField { get; set; } = new();

    /// <summary>The trap <see cref="HoneyTrapKind.DecoyAccount"/>.</summary>
    public DecoyAccountOptions DecoyAccounts { get; set; } = new();

    /// <summary>The trap <see cref="HoneyTrapKind.DecoyToken"/>.</summary>
    public DecoyTokenOptions DecoyTokens { get; set; } = new();

    /// <summary>The trap <see cref="HoneyTrapKind.DecoyGuide"/>.</summary>
    public DecoyGuideOptions DecoyGuides { get; set; } = new();

    /// <summary>The settings of one trap.</summary>
    public HoneyTrapSwitch Of(HoneyTrapKind trap) => trap switch
    {
        HoneyTrapKind.DecoyAddress => DecoyAddresses,
        HoneyTrapKind.HiddenLink => HiddenLink,
        HoneyTrapKind.HiddenField => HiddenField,
        HoneyTrapKind.DecoyAccount => DecoyAccounts,
        HoneyTrapKind.DecoyToken => DecoyTokens,
        HoneyTrapKind.DecoyGuide => DecoyGuides,
        _ => throw new ArgumentOutOfRangeException(nameof(trap), trap, null),
    };

    /// <summary>Whether <paramref name="trap"/> is set.</summary>
    public bool IsOn(HoneyTrapKind trap) => Enabled && Of(trap).Enabled;

    /// <summary>Whom <paramref name="trap"/> blocks.</summary>
    public HoneyTrapBlock BlockOf(HoneyTrapKind trap) => Of(trap).Block ?? Block;
}

/// <summary>What every trap has: its own switch, and whom it blocks when that differs from <c>HoneyTraps:Block</c>.</summary>
public class HoneyTrapSwitch
{
    public bool Enabled { get; set; } = true;

    public HoneyTrapBlock? Block { get; set; }
}

public sealed class DecoyAddressOptions : HoneyTrapSwitch
{
    /// <summary>Whether <see cref="Core.HoneyTraps.DecoyAddresses.BuiltIn"/> are decoys.</summary>
    public bool UseBuiltIn { get; set; } = true;

    /// <summary>The operator's own, as well: a path such as <c>/payroll/*</c>, where <c>*</c> is any text.</summary>
    public List<string> Paths { get; set; } = [];
}

public sealed class DecoyAccountOptions : HoneyTrapSwitch
{
    /// <summary>Email addresses that no account has, planted where only an intruder finds them.</summary>
    public List<string> Emails { get; set; } = [];
}

public sealed class DecoyTokenOptions : HoneyTrapSwitch
{
    /// <summary>Tokens that look real and never worked (<c>honey-traps new-token</c> makes one).</summary>
    public List<string> Tokens { get; set; } = [];
}

public sealed class DecoyGuideOptions : HoneyTrapSwitch
{
    /// <summary>The IDs of guides and pages (in their addresses) that nobody has a reason to open.</summary>
    public List<Guid> Ids { get; set; } = [];
}

/// <summary>SEC-20: <c>HoneyTraps:Alerts</c>, the email sent when a trap is triggered.</summary>
public sealed class HoneyTrapAlertOptions
{
    /// <summary>Who gets the alerts: an email address, or several separated by commas.</summary>
    public string To { get; set; } = string.Empty;

    /// <summary>What the subject and the signature of every alert start with, to sort and filter them by.</summary>
    public string Prefix { get; set; } = "[ALERT]";

    /// <summary>
    /// The most alerts in an hour. Beyond it one summary an hour tells of the rest, so an attack from many addresses can
    /// neither fill the inbox nor use up the mail server's quota, which invitations and password resets need too.
    /// </summary>
    public int MaxPerHour { get; set; } = 20;

    /// <summary>The addresses in <see cref="To"/>.</summary>
    public IReadOnlyList<string> Recipients => To.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// SEC-20: <c>HoneyTraps:Cloudflare</c>. Blocked IP addresses are also put on an IP list in Cloudflare Zero Trust, which
/// an Access policy on Nabu's address then turns away before they reach this server.
/// </summary>
public sealed class HoneyTrapCloudflareOptions
{
    public bool Enabled { get; set; }

    /// <summary>The Cloudflare account's ID: 32 hexadecimal digits.</summary>
    public string AccountId { get; set; } = string.Empty;

    /// <summary>Secret: an API token with the account permission Zero Trust: Edit. Supply it as <c>HoneyTraps__Cloudflare__ApiToken</c>.</summary>
    public string ApiToken { get; set; } = string.Empty;

    /// <summary>The Zero Trust list, of the type IP. Nabu makes it if there is none, and only ever removes its own entries.</summary>
    public string ListName { get; set; } = "Nabu blocked addresses";

    /// <summary>The most entries the list may hold: 1,000 on Cloudflare's standard plans, 5,000 on Enterprise. The latest are kept.</summary>
    public int MaxEntries { get; set; } = 1000;

    /// <summary>Cloudflare's API; change it only for Cloudflare for Government.</summary>
    public string ApiBaseUrl { get; set; } = "https://api.cloudflare.com/client/v4/";
}

/// <summary>Refuses honey trap settings that cannot work, at start-up. Switched off, none of them matter.</summary>
internal sealed class HoneyTrapOptionsValidator : IValidateOptions<HoneyTrapOptions>
{
    private const string Section = HoneyTrapOptions.SectionName;

    public ValidateOptionsResult Validate(string? name, HoneyTrapOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();
        CheckAlerts(options.Alerts, failures);
        CheckCloudflare(options.Cloudflare, failures);

        if (options.AddressBlockDuration != TimeSpan.Zero && (options.AddressBlockDuration < TimeSpan.FromMinutes(1) || options.AddressBlockDuration > TimeSpan.FromDays(3650)))
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{Section}:AddressBlockDuration is {options.AddressBlockDuration}; it must be between a minute and ten years, or 00:00:00 for until someone lets the address back in."));
        }

        if (options.RetentionDays is < 1 or > 3650)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{Section}:RetentionDays is {options.RetentionDays}; it must be between 1 and 3650."));
        }

        failures.AddRange(options.NeverBlockAddresses.Where(a => !IPAddress.TryParse(a.Trim(), out _) && !IPNetwork.TryParse(a.Trim(), out _))
            .Select(a => $"{Section}:NeverBlockAddresses contains '{a}', which is neither an IP address nor a network such as 198.51.100.0/24."));
        failures.AddRange(options.NeverBlockUsers.Where(IsNotAnEmailAddress)
            .Select(u => $"{Section}:NeverBlockUsers contains '{u}', which is not an email address."));
        failures.AddRange(options.DecoyAddresses.Paths.Select(Core.HoneyTraps.DecoyAddresses.Problem).OfType<string>()
            .Select(problem => $"{Section}:DecoyAddresses:Paths: {problem}"));
        failures.AddRange(options.DecoyAccounts.Emails.Where(IsNotAnEmailAddress)
            .Select(e => $"{Section}:DecoyAccounts:Emails contains '{e}', which is not an email address."));

        // The value is not repeated: someone may have put a real token here by mistake.
        failures.AddRange(options.DecoyTokens.Tokens.Select((token, i) => (Token: token, Index: i)).Where(t => ApiTokenSecret.TryParse(t.Token.Trim()) is null)
            .Select(t => string.Create(CultureInfo.InvariantCulture, $"{Section}:DecoyTokens:Tokens:{t.Index} does not look like a token of Nabu's, so nobody would try it. Make one with \"honey-traps new-token\".")));
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void CheckAlerts(HoneyTrapAlertOptions alerts, List<string> failures)
    {
        if (alerts.Recipients.Count == 0)
        {
            failures.Add($"{Section}:Enabled is true, so {Section}:Alerts:To must say which email address the alerts go to.");
        }

        failures.AddRange(alerts.Recipients.Where(IsNotAnEmailAddress).Select(r => $"{Section}:Alerts:To contains '{r}', which is not an email address."));
        if (alerts.Prefix.Length > 50 || alerts.Prefix.Any(char.IsControl))
        {
            failures.Add($"{Section}:Alerts:Prefix must be one line of at most 50 characters.");
        }

        if (alerts.MaxPerHour is < 1 or > 1000)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{Section}:Alerts:MaxPerHour is {alerts.MaxPerHour}; it must be between 1 and 1000."));
        }
    }

    private static void CheckCloudflare(HoneyTrapCloudflareOptions cloudflare, List<string> failures)
    {
        if (!cloudflare.Enabled)
        {
            return;
        }

        if (cloudflare.AccountId.Trim() is not { Length: 32 } id || !id.All(char.IsAsciiHexDigit))
        {
            failures.Add($"{Section}:Cloudflare:AccountId must be your Cloudflare account's ID, 32 hexadecimal digits (docs/honey-traps.md).");
        }

        if (string.IsNullOrWhiteSpace(cloudflare.ApiToken))
        {
            failures.Add($"{Section}:Cloudflare:Enabled is true, so an API token is needed: supply it as {Section}__Cloudflare__ApiToken (docs/honey-traps.md).");
        }

        if (string.IsNullOrWhiteSpace(cloudflare.ListName))
        {
            failures.Add($"{Section}:Cloudflare:ListName must name the Zero Trust list the blocked addresses go on.");
        }

        if (cloudflare.MaxEntries is < 1 or > 5000)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{Section}:Cloudflare:MaxEntries is {cloudflare.MaxEntries}; it must be between 1 and 5000."));
        }

        if (!Uri.TryCreate(cloudflare.ApiBaseUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || !cloudflare.ApiBaseUrl.EndsWith('/'))
        {
            failures.Add($"{Section}:Cloudflare:ApiBaseUrl must be an https address that ends in /, such as https://api.cloudflare.com/client/v4/.");
        }
    }

    private static bool IsNotAnEmailAddress(string text) => !MailAddress.TryCreate(text.Trim(), out var address) || address.Address != text.Trim();
}
