using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;

namespace Nabu.Infrastructure.Email;

/// <summary>ADM-10: the active email settings as shown on the read-only admin panel. Never includes secrets.</summary>
public sealed class EmailSettingsSummary(IOptions<EmailOptions> email, IOptions<MicrosoftAuthenticationOptions> microsoft, IStringLocalizer l)
{
    public string Provider => email.Value.Provider == EmailProvider.Graph ? l["Microsoft Graph"] : l["SMTP"];

    public string FromAddress => email.Value.FromAddress;

    public string FromName => email.Value.FromName;

    /// <summary>Provider-specific settings (label, value) pairs.</summary>
    public IReadOnlyList<(string Label, string Value)> Details
    {
        get
        {
            var options = email.Value;
            if (options.Provider == EmailProvider.Graph)
            {
                return
                [
                    (l["Sender mailbox"], options.Graph.SenderUserIdOrUpn),
                    (l["Tenant"], EmailOptionsValidator.GraphTenant(options, microsoft.Value)),
                    (l["Client ID"], microsoft.Value.ClientId),
                    (l["Save to Sent Items"], options.Graph.SaveToSentItems ? l["Yes"] : l["No"]),
                ];
            }

            return
            [
                (l["Server"], $"{options.Smtp.Host}:{options.Smtp.Port}"),
                (l["Security"], options.Smtp.Security switch
                {
                    SmtpSecurity.None => l["None (not encrypted)"],
                    SmtpSecurity.SslOnConnect => l["SSL/TLS on connect"],
                    SmtpSecurity.Auto => l["Automatic"],
                    _ => l["STARTTLS"],
                }),
                (l["User name"], string.IsNullOrEmpty(options.Smtp.Username) ? l["(none)"] : options.Smtp.Username),
            ];
        }
    }
}
