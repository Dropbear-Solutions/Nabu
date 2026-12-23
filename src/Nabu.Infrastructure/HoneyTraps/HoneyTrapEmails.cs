using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Email;

namespace Nabu.Infrastructure.HoneyTraps;

/// <summary>SEC-20: where an alert goes and how it is signed.</summary>
/// <param name="To">The recipient.</param>
/// <param name="Prefix">What the subject and the signature start with (<see cref="HoneyTrapAlertOptions.Prefix"/>).</param>
/// <param name="Host">This Nabu server, for someone who gets alerts from several.</param>
/// <param name="TimeZone">The time zone times are shown in (an IANA id), or null for UTC.</param>
/// <param name="Page">The honey traps page, when the server's workspace is known.</param>
public sealed record HoneyTrapEnvelope(string To, string Prefix, string Host, string? TimeZone, Uri? Page);

/// <summary>SEC-20: an incident as its alert tells it.</summary>
public sealed record HoneyTrapReport(HoneyTrapIncident Incident)
{
    /// <summary>The name of whoever was signed in, or of the API key.</summary>
    public string? UserName { get; init; }

    public string? UserEmail { get; init; }

    /// <summary>The address as it is blocked: an IPv6 visitor's whole network.</summary>
    public string? Network { get; init; }

    /// <summary>When the address is let back in by itself; null when someone has to.</summary>
    public DateTime? UntilUtc { get; init; }

    /// <summary>How the address stands at Cloudflare, in the recipient's language; null when that is switched off.</summary>
    public Func<IStringLocalizer, string>? Cloudflare { get; init; }

    /// <summary>With nobody signed in: accounts last used from the same address, which may say who it was, or who else is shut out.</summary>
    public IReadOnlyList<string> SeenAtAddress { get; init; } = [];
}

/// <summary>SEC-20: how often one trap was triggered, for a summary.</summary>
public sealed record HoneyTrapCount(HoneyTrapKind Trap, int Incidents, int UsersBlocked, int AddressesBlocked, DateTime FirstUtc, DateTime LastUtc);

/// <summary>
/// SEC-20 (ADR 0091): the alerts. Their subject and signature start with the operator's prefix. What the visitor sent (an
/// address, a browser's name, a page) is shown so that no mail app makes a link of it: an attacker writes it, and the
/// reader must neither follow it nor, by clicking the bait, fall into the trap. Every sentence comes from the localiser.
/// </summary>
public static partial class HoneyTrapEmails
{
    /// <summary>The most addresses a summary lists.</summary>
    public const int MaxAddresses = 20;

    /// <summary>One incident: what was triggered, by whom, from where, and who is blocked now.</summary>
    public static EmailMessage Triggered(IStringLocalizer l, HoneyTrapEnvelope envelope, HoneyTrapReport report)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(report);
        var incident = report.Incident;
        var who = report.UserEmail ?? report.UserName ?? incident.ClientIp ?? l["an unknown visitor"];
        string subject = (incident.UserBlocked, incident.AddressBlocked) switch
        {
            (true, true) => l["Honey trap triggered by {0}: account and address blocked", who],
            (true, false) => l["Honey trap triggered by {0}: account blocked", who],
            (false, true) => l["Honey trap triggered by {0}: address blocked", who],
            _ => l["Honey trap triggered by {0}: nobody blocked", who],
        };

        var facts = new List<(string Name, string Value)>
        {
            (l["Honey trap"], l.Name(incident.Trap)),
            (l["What"], Plain(incident.Method is null ? incident.What : incident.Method + " " + incident.What)),
            (l["Who"], incident.UserId is null ? l["Nobody was signed in"]
                : report.UserEmail is null ? Plain(report.UserName ?? incident.UserId.ToString()!)
                : Person(report.UserName ?? string.Empty, report.UserEmail)),
            (l["IP address"], incident.ClientIp ?? l["Not known"]),
        };
        Add(facts, l["Country"], incident.Country);
        facts.Add((l["When"], When(l, incident.OccurredUtc, envelope.TimeZone)));
        Add(facts, l["Browser or program"], incident.UserAgent);
        Add(facts, l["Came from"], incident.Referrer);
        Add(facts, l["Cloudflare Ray ID"], incident.RayId);
        if (report.SeenAtAddress.Count > 0)
        {
            facts.Add((l["Accounts seen at this address"], string.Join(", ", report.SeenAtAddress)));
        }

        if (incident.UserBlocked)
        {
            facts.Add((l["The account"], l["Blocked until someone lets it back in."]));
        }

        if (incident.AddressBlocked)
        {
            facts.Add((l["The address, in Nabu"], report.UntilUtc is { } until
                ? l["{0} is blocked until {1}.", report.Network ?? incident.ClientIp!, When(l, until, envelope.TimeZone)]
                : l["{0} is blocked until someone lets it back in.", report.Network ?? incident.ClientIp!]));
            facts.Add((l["The address, at Cloudflare"], report.Cloudflare is null ? l["Not blocked there: HoneyTraps:Cloudflare is switched off."] : report.Cloudflare(l)));
        }

        if (!incident.UserBlocked && !incident.AddressBlocked)
        {
            facts.Add((l["Blocked"], l["Nobody"]));
        }

        if (l.WhyNot(incident.Restraint) is { } why)
        {
            facts.Add((l["Why"], why));
        }

        var commands = new List<string>();
        if (incident.UserBlocked)
        {
            commands.Add(Unblock(report.UserEmail ?? incident.UserId!.Value.ToString()));
        }

        if (incident.AddressBlocked)
        {
            commands.Add(Unblock(report.Network ?? incident.ClientIp!));
        }

        return Write(l, envelope, subject, l["A honey trap was triggered"], l.WhatHappened(incident.Trap), facts, commands);
    }

    /// <summary>
    /// The incidents that had no alert of their own, because there were too many in the hour. <paramref name="addresses"/>
    /// are the first of the visitors', one more than <see cref="MaxAddresses"/> when there are more.
    /// </summary>
    public static EmailMessage Summary(IStringLocalizer l, HoneyTrapEnvelope envelope, IReadOnlyList<HoneyTrapCount> traps, IReadOnlyList<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(traps);
        ArgumentNullException.ThrowIfNull(addresses);
        var count = traps.Sum(t => t.Incidents);
        string subject = count == 1 ? l["1 more honey trap triggered"] : l["{0} more honey traps triggered", Number(count)];
        var facts = traps.OrderByDescending(t => t.Incidents).Select(t => (Name: l.Name(t.Trap), Value: Number(t.Incidents))).ToList();
        facts.Add((l["First"], When(l, traps.Min(t => t.FirstUtc), envelope.TimeZone)));
        facts.Add((l["Last"], When(l, traps.Max(t => t.LastUtc), envelope.TimeZone)));
        facts.Add((l["Accounts blocked"], Number(traps.Sum(t => t.UsersBlocked))));
        facts.Add((l["Addresses blocked"], Number(traps.Sum(t => t.AddressesBlocked))));
        if (addresses.Count > 0)
        {
            facts.Add((l["IP addresses"], string.Join(", ", addresses.Take(MaxAddresses)) + (addresses.Count > MaxAddresses ? " …" : string.Empty)));
        }

        return Write(
            l,
            envelope,
            subject,
            l["More honey traps were triggered"],
            l["There were too many for an alert each. The accounts and addresses were blocked all the same; the Honey traps page lists them."],
            facts,
            []);
    }

    /// <summary>A test, from the operator's command: whether alerts arrive, and whether Cloudflare's list can be used.</summary>
    public static EmailMessage Test(IStringLocalizer l, HoneyTrapEnvelope envelope, string? cloudflare)
    {
        ArgumentNullException.ThrowIfNull(l);
        ArgumentNullException.ThrowIfNull(envelope);
        return Write(
            l,
            envelope,
            l["Test of the honey trap alerts"],
            l["Honey trap alerts arrive here"],
            l["This is a test, sent by the \"honey-traps test\" command. No trap was triggered and nobody was blocked."],
            cloudflare is null ? [] : [(l["Cloudflare"], cloudflare)],
            []);
    }

    /// <summary>An account as the alerts name it. People choose their own display name, so it is not to become a link either.</summary>
    internal static string Person(string displayName, string email) => $"{Plain(displayName)} ({email})";

    /// <summary>
    /// Visitors' text without anything a mail app would turn into a link: <c>http[:]//evil[.]example/x</c>. A plain path,
    /// such as <c>/wp-login.php</c>, stays as it is, and so do initials: no domain ends in one letter.
    /// </summary>
    internal static string Plain(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return string.Join(' ', text.Split(' ').Select(word => word.StartsWith('/') && !word.Contains("//", StringComparison.Ordinal)
            ? word
            : DotInDomain().Replace(word.Replace("://", "[:]//", StringComparison.Ordinal), "[.]")));
    }

    private static EmailMessage Write(
        IStringLocalizer l,
        HoneyTrapEnvelope envelope,
        string subject,
        string heading,
        string first,
        List<(string Name, string Value)> facts,
        List<string> commands)
    {
        subject = Prefixed(envelope.Prefix, subject);
        string signature = Prefixed(envelope.Prefix, l["Nabu at {0}", envelope.Host]);
        var html = new StringBuilder();
        var text = new StringBuilder().AppendLine(heading).AppendLine().AppendLine(first);
        EmailLayout.Paragraph(html, first);
        if (facts.Count > 0)
        {
            EmailLayout.Facts(html, facts);
            text.AppendLine();
            foreach (var (name, value) in facts)
            {
                text.Append(name).Append(": ").AppendLine(value);
            }
        }

        if (commands.Count > 0)
        {
            string undo = l["If this was a mistake, let them back in on the Honey traps page, or with this command in the deploy folder on the server:"];
            EmailLayout.Paragraph(html, undo);
            text.AppendLine().AppendLine(undo).AppendLine();
            foreach (var command in commands)
            {
                EmailLayout.Command(html, command);
                text.Append("  ").AppendLine(command);
            }
        }

        if (envelope.Page is { } page)
        {
            string open = l["Open the Honey traps page"];
            EmailLayout.Button(html, open, page, l["If the button does not work, copy this link into your browser:"]);
            text.AppendLine().Append(open).Append(": ").AppendLine(page.AbsoluteUri);
        }

        // The signature starts with the prefix too, so an alert is told apart wherever its last lines are quoted.
        EmailLayout.Note(html, signature);
        EmailLayout.TextFooter(l, text, signature);
        return new EmailMessage(envelope.To, subject, EmailLayout.Document(l, subject, heading, first, html.ToString(), footer: null), text.ToString());
    }

    private static string Prefixed(string prefix, string text) => string.IsNullOrWhiteSpace(prefix) ? text : prefix.Trim() + " " + text;

    private static string Unblock(string whom) => "docker compose exec web nabu honey-traps unblock " + whom;

    private static string Number(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static void Add(List<(string, string)> facts, string name, string? value)
    {
        if (value is not null)
        {
            facts.Add((name, Plain(value)));
        }
    }

    private static string When(IStringLocalizer l, DateTime utc, string? timeZone)
    {
        var (local, zone) = EmailTemplates.InTimeZone(utc, timeZone);
        return l["{0} at {1} ({2})", local.ToString("D", CultureInfo.CurrentCulture), local.ToString("T", CultureInfo.CurrentCulture), zone];
    }

    [GeneratedRegex(@"\.(?=\p{L}{2})")]
    private static partial Regex DotInDomain();
}
