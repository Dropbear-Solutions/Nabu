using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Nabu.Core.Guides;
using Nabu.Core.Storage;

namespace Nabu.Infrastructure.Exports;

/// <summary>Names of exported files: after the guide's title, safe on Windows, macOS and Linux.</summary>
public static partial class ExportFileNames
{
    public const string Folder = "exports";

    private const int MaxBaseLength = 100;

    private static readonly SearchValues<char> Invalid = SearchValues.Create("<>:\"/\\|?*");

    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The name the browser saves the export under, for example <c>Ordering a laptop.pdf</c>.</summary>
    public static string For(string title, ExportFormat format) => BaseName(title) + Suffix(format);

    /// <summary>What follows the title in an export's file name: <c>.pdf</c>, <c> (Markdown).zip</c> and so on.</summary>
    public static string Suffix(ExportFormat format) => format switch
    {
        ExportFormat.Pdf => ".pdf",
        ExportFormat.Markdown => " (Markdown).zip",
        ExportFormat.Native => ".nabu.zip",
        ExportFormat.Html => ".html",
        ExportFormat.Word => ".docx",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static string ContentType(ExportFormat format) => format switch
    {
        ExportFormat.Pdf => "application/pdf",
        ExportFormat.Html => "text/html",
        ExportFormat.Word => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/zip",
    };

    /// <summary>The extension of an export's blob: <c>pdf</c>, <c>html</c>, <c>docx</c>, or <c>zip</c> for the zipped ones.</summary>
    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Pdf => "pdf",
        ExportFormat.Html => "html",
        ExportFormat.Word => "docx",
        _ => "zip",
    };

    /// <summary>The blob key of an export: <c>exports/{guideId}/{exportId}.pdf</c>. Never served by <c>/media</c>.</summary>
    public static string BlobKey(Guid guideId, Guid exportId, ExportFormat format)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{Folder}/{guideId:N}/{exportId:N}.{Extension(format)}");
        BlobKeys.EnsureValid(key);
        return key;
    }

    /// <summary>The title without characters that file systems refuse, at most 100 characters; "Guide" if nothing is left.</summary>
    internal static string BaseName(string? title)
    {
        var builder = new StringBuilder(title?.Length ?? 0);
        foreach (var c in title ?? string.Empty)
        {
            builder.Append(char.IsControl(c) || Invalid.Contains(c) ? ' ' : c);
        }

        var name = Whitespace().Replace(builder.ToString(), " ").Trim().Trim('.', ' ');
        if (name.Length > MaxBaseLength)
        {
            name = name[..MaxBaseLength];
            if (char.IsHighSurrogate(name[^1]))
            {
                name = name[..^1];
            }

            name = name.TrimEnd('.', ' ');
        }

        if (name.Length == 0)
        {
            return "Guide";
        }

        return Reserved.Contains(name.Split('.')[0].TrimEnd()) ? name + " guide" : name;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
