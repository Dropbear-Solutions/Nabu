using System.Globalization;
using System.Text;
using Microsoft.Extensions.Localization;

namespace Nabu.Infrastructure.Audit;

/// <summary>
/// ADM-04 (ADR 0044): the audit log as CSV (RFC 4180, UTF-8 with a byte order mark so spreadsheets read it as UTF-8).
/// Every cell is quoted, and a cell that a spreadsheet would run as a formula (starting with <c>=</c>, <c>+</c>,
/// <c>-</c>, <c>@</c>, a tab or a carriage return) starts with an apostrophe instead: names and titles come from
/// people, and a downloaded log must not run what they typed.
/// </summary>
public static class AuditCsv
{
    public const string ContentType = "text/csv; charset=utf-8";

    public static async Task WriteAsync(TextWriter writer, IAsyncEnumerable<AuditLogEntry> entries, IStringLocalizer l, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(l);
        await WriteRowAsync(writer, [
            l["Time (UTC)"], l["Action"], l["Description"], l["Person ID"], l["Person"], l["Email"],
            l["Target type"], l["Target ID"], l["Target name"], l["Details"], l["IP address"], l["Browser"]]);
        await foreach (var entry in entries.WithCancellation(cancellationToken))
        {
            await WriteRowAsync(writer, [
                entry.OccurredUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                entry.Action,
                entry.Description,
                entry.ActorUserId?.ToString(),
                entry.ActorName,
                entry.ActorEmail,
                entry.TargetType,
                entry.TargetId?.ToString(),
                entry.TargetName,
                string.Join("; ", entry.Details.Select(d => d.Key + "=" + d.Value)),
                entry.ClientIp,
                entry.UserAgent]);
        }

        await writer.FlushAsync(cancellationToken);
    }

    /// <summary>One cell as written: quoted, quotes doubled, and never read as a formula.</summary>
    public static string Cell(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static Task WriteRowAsync(TextWriter writer, IEnumerable<string?> cells) =>
        writer.WriteAsync(new StringBuilder().AppendJoin(',', cells.Select(Cell)).Append("\r\n").ToString());
}
