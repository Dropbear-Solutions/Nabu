using System.Net;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Pages;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// ADR 0074: the export of a page, as PDF, Word, HTML or Markdown, by the guides' exporters, branding (not in Markdown,
/// as for guides) and print view. The page is
/// exported as the requester reads it (COL-04: the published version, for its readers in a folder that requires
/// approvals); its own blocks become rows without a number, and each guide on it a heading followed by its steps,
/// numbered from 1, with their flattened screenshots (PRV-02). As in the viewer (PAG-03), a guide shows only if the
/// requester can read it in Nabu now, and as they would read it; otherwise its place says so without naming it.
/// </summary>
internal sealed partial class ExportGuideJobHandler
{
    /// <summary>
    /// Writes the export of <paramref name="page"/> in <paramref name="format"/> to <paramref name="file"/>, with its
    /// images in <paramref name="folder"/>, in the language of the person who asked for it. Progress: the images 0–60%,
    /// the file 60–95%. The caller has checked that the person may still read the page.
    /// </summary>
    /// <exception cref="ExportUnavailableException">The format is not one pages are exported in, or this server cannot produce it.</exception>
    internal async Task<ExportDocument> WritePageFileAsync(
        Page page,
        ExportFormat format,
        Guid requesterId,
        string folder,
        string file,
        ExportProgress progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(progress);
        if (!ExportService.PagesExportAs(format))
        {
            throw new ExportUnavailableException(GenericFailure);
        }

        var seesDraft = await permissions.GetLevelAsync(requesterId, ItemRef.Page(page.Id), cancellationToken) >= AccessLevel.Edit;
        var readable = await pageReaders.ReadAsync(page, seesDraft, cancellationToken)
            ?? throw new ExportUnavailableException(PageNotPublished);
        var requester = await RequesterAsync(requesterId, cancellationToken);
        ExportDocument document;
        using (Localization.CultureScope.For(requester.Culture))
        {
            // The words written in place of videos, files and guides the requester cannot read, in their language.
            document = await LoadPageAsync(page, readable, requesterId, format, folder, progress.Part(0, 60), cancellationToken) with { TimeZone = requester.TimeZone };
        }

        await WriteDocumentAsync(document, format, requester.Culture, file, progress.Part(60, 95), cancellationToken);
        return document;
    }

    private async Task<ExportDocument> LoadPageAsync(Page page, ReadablePage readable, Guid requesterId, ExportFormat format, string folder, ExportProgress progress, CancellationToken cancellationToken)
    {
        var ownerName = await db.Users.Where(u => u.Id == page.OwnerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        var imageFolder = Directory.CreateDirectory(Path.Combine(folder, ExportImage.Folder)).FullName;
        var rows = new List<ExportStep>();
        var pending = new List<ImageToWrite>();
        var found = progress.Part(0, 50);
        var guides = 0;
        var pictures = 0;
        var embedded = new List<Guid>();
        for (var i = 0; i < readable.Blocks.Count; i++)
        {
            var block = readable.Blocks[i];
            switch (block.Kind)
            {
                case PageBlockKind.Heading:
                    // PAG-04: the viewer's id for the heading, which the table of contents links to.
                    rows.Add(Section(block.Id, block.Text, block.Level >= 3 ? 2 : 1) with { Anchor = $"h-{block.Id:N}" });
                    break;

                case PageBlockKind.Text:
                    rows.Add(Content(block.Id, block.Html, block.Text));
                    break;

                case PageBlockKind.Callout:
                    rows.Add(new ExportStep(block.Id, null, default, block.Html, block.Text, null, null, null, null, StepKind.Callout, block.CalloutStyle ?? CalloutStyle.Note));
                    break;

                case PageBlockKind.Divider:
                    rows.Add(Content(block.Id, "<hr>", string.Empty));
                    break;

                case PageBlockKind.Image when block.FileKey is { } key:
                    // Stored re-encoded, as screenshots are (PAG-02): there is nothing to flatten.
                    pending.Add(new ImageToWrite(rows.Count, block.Id, key, block.Width ?? 1, block.Height ?? 1, ImageName("image", ++pictures)));
                    rows.Add(Content(block.Id, string.Empty, block.Text));
                    break;

                case PageBlockKind.Video when block.FileKey is not null || block.VideoId is not null:
                    rows.Add(Content(block.Id, VideoHtml(block), block.Text));
                    break;

                case PageBlockKind.File when block.FileName is { } name:
                    rows.Add(Content(block.Id, Paragraph(l["Attached file: {0}. Download it from the page in Nabu.", name]), name));
                    break;

                case PageBlockKind.Guide when block.GuideId is { } guideId:
                    if (await AddGuideAsync(rows, pending, block, guideId, requesterId, ++guides, cancellationToken))
                    {
                        embedded.Add(guideId);
                    }

                    break;
            }

            await found.ReportAsync((i + 1) * 100 / readable.Blocks.Count, cancellationToken);
        }

        var images = await WriteImagesAsync(pending, rows.Count, imageFolder, KeepsWebP(format), progress.Part(50, 100), cancellationToken);
        return new ExportDocument(
            page.Id,
            readable.Title,
            string.Empty,
            string.Empty,
            ownerName,
            null,
            page.Status,
            page.CreatedUtc,
            readable.UpdatedUtc,
            time.GetUtcNow().UtcDateTime,
            imageFolder,
            [.. rows.Select((row, i) => images[i] is { } image ? row with { Image = image } : row)])
        {
            Type = ItemType.Page,
            Language = page.Language,
            Branding = ExportBranding.AppliesTo(format)
                ? await LoadBrandingAsync(page.WorkspaceId, imageFolder, cancellationToken)
                : ExportBranding.None,
            EmbeddedGuides = embedded,
        };
    }

    /// <summary>
    /// PAG-03: a guide on the page, as its readers read it now (the version a block is pinned to, if it is pinned):
    /// a heading with its title, its description, then its rows, its steps numbered from 1 as group <paramref name="group"/>.
    /// Returns whether anything of the guide went in (WP-1.1: the file is then served only while the requester can read it).
    /// </summary>
    private async Task<bool> AddGuideAsync(List<ExportStep> rows, List<ImageToWrite> pending, PageBlock block, Guid guideId, Guid requesterId, int group, CancellationToken cancellationToken)
    {
        var level = await permissions.GetLevelAsync(requesterId, ItemRef.Guide(guideId), cancellationToken);
        var guide = level >= AccessLevel.View
            ? await db.Guides.AsNoTracking().SingleOrDefaultAsync(g => g.Id == guideId && g.DeletedUtc == null, cancellationToken)
            : null;
        if (guide is null)
        {
            // One answer for a guide the requester may not see and one that is gone: nothing about it shows.
            rows.Add(Content(block.Id, Paragraph(l["The guide shown here is not available to you."]), string.Empty));
            return false;
        }

        // PAG-03 (ADR 0080): a live block is what the guide's readers get, for everyone, as in the page viewer.
        var pinned = block.GuideVersionNumber;
        var readable = pinned is { } number
            ? await readers.VersionAsync(guide, number, level >= AccessLevel.Edit, cancellationToken)
            : await readers.ReadAsync(guide, seesDraft: false, cancellationToken);
        if (readable is null)
        {
            rows.Add(Content(block.Id, Paragraph(pinned is null ? l["The guide shown here is waiting for approval."] : l["The version of the guide shown here is not available to you."]), string.Empty));
            return false;
        }

        rows.Add(Section(block.Id, readable.Title, 1) with { Anchor = $"g{group}-guide-title" });
        if (!string.IsNullOrWhiteSpace(readable.DescriptionHtml))
        {
            rows.Add(Content(block.Id, readable.DescriptionHtml, readable.DescriptionText));
        }

        var steps = readable.Rows;
        var numbers = StepNumbers.Of(steps.Select(s => s.Kind));
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (numbers[i] is { } stepNumber && step.ImageBlobKey is not null
                && (pinned is not { } version || await versions.ImageAsync(guideId, version, step.Id, cancellationToken) is not null)
                && await media.EnsureRenditionAsync(step, RenditionSizes.Full, cancellationToken) is { } rendition)
            {
                // PRV-02: the flattened rendition only; a pinned version's image only if it was not redacted since.
                pending.Add(new ImageToWrite(rows.Count, step.Id, rendition.BlobKey, rendition.Width, rendition.Height, ImageName($"g{group}-step", stepNumber)));
            }

            rows.Add(new ExportStep(step.Id, numbers[i], step.ActionType, step.InstructionHtml, step.InstructionText, step.PageUrl, step.PageTitle, step.TypedValue, null, step.Kind, step.CalloutStyle)
            {
                Level = 2,
                Group = group,
            });
        }

        return true;
    }

    /// <summary>
    /// PAG-02: a video cannot play on paper. A YouTube or Vimeo video is named with its address (on a server that shows
    /// them, ADR 0074); an uploaded one is left to the page in Nabu.
    /// </summary>
    private string VideoHtml(PageBlock block)
    {
        var caption = block.Text.Trim();
        var named = caption.Length > 0 ? l["Video: {0}", caption].Value : l["A video"].Value;
        if (block.VideoProvider is VideoProvider.YouTube or VideoProvider.Vimeo && block.VideoId is { } videoId)
        {
            if (!pageOptions.Value.AllowExternalVideos)
            {
                return Paragraph(named);
            }

            var address = VideoLinks.WatchUrl(block.VideoProvider.Value, videoId);
            return "<p>" + WebUtility.HtmlEncode(named) + "<br><a href=\"" + WebUtility.HtmlEncode(address) + "\">" + WebUtility.HtmlEncode(address) + "</a></p>";
        }

        return Paragraph(caption.Length > 0 ? l["Video: {0}. Watch it on the page in Nabu.", caption] : l["A video. Watch it on the page in Nabu."]);
    }

    private static ExportStep Section(Guid id, string title, int level) =>
        new(id, null, default, string.Empty, title, null, null, null, null, StepKind.Section) { Level = level };

    /// <summary>A block of the page as it is: rich text (sanitised, SEC-14), or an image with <paramref name="text"/> describing it.</summary>
    private static ExportStep Content(Guid id, string html, string text) =>
        new(id, null, default, html, text, null, null, null, null);

    private static string Paragraph(string text) => "<p>" + WebUtility.HtmlEncode(text) + "</p>";
}
