using System.Net.Mail;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;

namespace Nabu.Infrastructure.Email;

public enum EmailProvider
{
    Graph,
    Smtp,
}

public enum SmtpSecurity
{
    None,
    StartTls,
    SslOnConnect,
    Auto,
}

/// <summary>ADM-10: system-wide email settings from <c>appsettings.json</c> (section <c>Email</c>).</summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public EmailProvider Provider { get; set; } = EmailProvider.Graph;

    public string FromAddress { get; set; } = string.Empty;

    public string FromName { get; set; } = "Nabu";

    public GraphEmailOptions Graph { get; set; } = new();

    public SmtpEmailOptions Smtp { get; set; } = new();
}

public sealed class GraphEmailOptions
{
    /// <summary>The mailbox that sends, by user ID or UPN. Limit the app's Mail.Send permission to this mailbox.</summary>
    public string SenderUserIdOrUpn { get; set; } = string.Empty;

    /// <summary>Required when Authentication:Microsoft:TenantId is <c>common</c> or <c>organizations</c>.</summary>
    public string TenantId { get; set; } = string.Empty;

    public bool SaveToSentItems { get; set; }

    /// <summary>Graph endpoint; change only for national clouds (for example https://graph.microsoft.us/v1.0).</summary>
    public string BaseUrl { get; set; } = "https://graph.microsoft.com/v1.0";
}

public sealed class SmtpEmailOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;

    public string Username { get; set; } = string.Empty;

    /// <summary>Secret: supply as <c>Email__Smtp__Password</c>, never in a committed file.</summary>
    public string Password { get; set; } = string.Empty;
}

/// <summary>Fails startup with a clear message when the email settings cannot work.</summary>
internal sealed class EmailOptionsValidator(IOptions<MicrosoftAuthenticationOptions> microsoft) : IValidateOptions<EmailOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        var failures = new List<string>();
        if (!MailAddress.TryCreate(options.FromAddress, out _))
        {
            failures.Add("Email:FromAddress must be a valid email address.");
        }

        if (options.Provider == EmailProvider.Graph)
        {
            var ms = microsoft.Value;
            if (string.IsNullOrWhiteSpace(ms.ClientId) || (string.IsNullOrWhiteSpace(ms.ClientSecret) && !ms.Certificate.IsSet))
            {
                failures.Add("Email:Provider is Graph, which sends with the Microsoft app registration: set Authentication:Microsoft:ClientId " +
                    "and either the secret Authentication__Microsoft__ClientSecret or a certificate (Authentication:Microsoft:Certificate:Path), " +
                    "or set Email:Provider to Smtp.");
            }

            if (string.IsNullOrWhiteSpace(options.Graph.SenderUserIdOrUpn))
            {
                failures.Add("Email:Graph:SenderUserIdOrUpn must name the mailbox that sends email.");
            }

            var tenant = GraphTenant(options, ms);
            if (string.IsNullOrWhiteSpace(tenant))
            {
                failures.Add("Email:Provider is Graph but no tenant is set: set Authentication:Microsoft:TenantId or Email:Graph:TenantId.");
            }
            else if (MicrosoftAuthenticationOptions.IsMultiTenantAlias(tenant))
            {
                failures.Add($"Authentication:Microsoft:TenantId is '{ms.TenantId}', which works for sign-in but not for sending email: " +
                    "client credentials need a real tenant. Set Email:Graph:TenantId to your directory (tenant) ID.");
            }

            if (!Uri.TryCreate(options.Graph.BaseUrl, UriKind.Absolute, out var baseUrl) || baseUrl.Scheme != Uri.UriSchemeHttps)
            {
                failures.Add("Email:Graph:BaseUrl must be an absolute https URL.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(options.Smtp.Host))
            {
                failures.Add("Email:Provider is Smtp, so Email:Smtp:Host is required.");
            }

            if (options.Smtp.Port is < 1 or > 65535)
            {
                failures.Add("Email:Smtp:Port must be between 1 and 65535.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>The tenant used for client credentials: Email:Graph:TenantId if set, otherwise the sign-in tenant.</summary>
    internal static string GraphTenant(EmailOptions options, MicrosoftAuthenticationOptions microsoft) =>
        string.IsNullOrWhiteSpace(options.Graph.TenantId) ? microsoft.TenantId : options.Graph.TenantId;
}
