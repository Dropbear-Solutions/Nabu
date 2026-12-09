using Microsoft.Extensions.Localization;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01 (ADR 0029): messages that background jobs save in English (why an export or a guide generation failed)
/// and that are translated when someone reads them. The stored English text is the key; text saved by an older
/// version, or not listed below, is shown as it is.
/// </summary>
public static class StoredText
{
    public static string? Translate(this IStringLocalizer l, string? stored)
    {
        ArgumentNullException.ThrowIfNull(l);
        return stored is null ? null : l[stored].Value;
    }

    /// <summary>
    /// The messages jobs store, written here as literals so the resource file lists them. Keep in step with
    /// <c>ExportGuideJobHandler</c>, <c>PdfGuideExporter</c>, <c>GenerateGuideJobHandler</c> and
    /// <c>BulkActionService</c> (a test checks it).
    /// </summary>
    internal static IReadOnlyList<string> Keys(IStringLocalizer l) =>
    [
        l["The export could not be created. Try again."],
        l["You can no longer open this guide."],
        l["This guide is waiting for approval; it can be exported once a version of it is approved."],
        l["You can no longer open this page."],
        l["This page is waiting for approval; it can be exported once a version of it is approved."],
        l["PDF export is not available on this server. Ask your administrator to install Chromium for Nabu, or export to Word, HTML or Markdown instead."],
        l["The guide could not be generated. Try recording again."],
        l["You can no longer create guides in this workspace."],
        l["No steps were recorded: clicks on empty parts of a page are skipped."],
        l["The bulk action stopped before it finished. The guides it had not reached were left as they were."],
    ];
}
