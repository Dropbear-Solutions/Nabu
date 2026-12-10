using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-02: a zip with <c>guide.md</c> (CommonMark) and the step images in <c>images/</c>, linked relatively, so the
/// folder reads correctly on GitHub, in VS Code, Obsidian or any Markdown viewer once unzipped. ADR 0074 (amended
/// 2026-12-10): a page is written by the same code, as <c>page.md</c> with its images (PNG, as a guide's).
/// </summary>
internal sealed class MarkdownGuideExporter(IStringLocalizer l) : IGuideExporter
{
    public const string DocumentName = "guide.md";

    /// <summary>ADR 0074: the document of a page's Markdown export.</summary>
    public const string PageDocumentName = "page.md";

    public ExportFormat Format => ExportFormat.Markdown;

    public async Task WriteAsync(ExportDocument guide, Stream output, ExportProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        var name = guide.Type == Core.Permissions.ItemType.Page ? PageDocumentName : DocumentName;
        await ZipExport.AddTextAsync(zip, name, Render(guide, l), guide.ExportedUtc, cancellationToken);
        await progress.ReportAsync(10, cancellationToken);
        await ZipExport.AddImagesAsync(zip, guide, progress.Part(10, 100), cancellationToken);
    }

    /// <summary>
    /// The Markdown document, its words in the current language (the export job uses the requester's, L10N-01). Every
    /// piece of text is escaped, so nothing in the guide becomes markup. GEN-06: a section heading is a level-2
    /// heading and the steps under it level 3; a guide without sections keeps its steps at level 2. ADR 0074: a page's
    /// headings are level 2 and 3, its contents (PAG-04) a list of them after its details, its blocks as they are (rich
    /// text as Markdown, an image linked from <c>images/</c>, a divider a rule, a callout as a guide's), and each guide
    /// on it a level-2 heading with its steps under it, as a guide's are one level down.
    /// </summary>
    public static string Render(ExportDocument guide, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(l);
        var markdown = new StringBuilder();

        markdown.Append("# ").Append(Heading(guide.Title)).Append("\n\n");

        markdown.Append('*').Append(HtmlToMarkdown.Escape(ExportText.Details(guide, l))).Append("*\n\n");

        var description = HtmlToMarkdown.Convert(guide.DescriptionHtml);
        if (description.Length > 0)
        {
            markdown.Append(description).Append("\n\n");
        }

        if (guide.HasContents)
        {
            // PAG-04 (ADR 0074): a page's table of contents, a list of its headings. Without links: each Markdown viewer
            // makes its own ids for headings.
            markdown.Append("## ").Append(Heading(l["Contents"])).Append("\n\n");
            var underTop = false;
            foreach (var entry in guide.Contents)
            {
                var nested = entry.Level >= 2 && underTop;
                underTop |= entry.Level < 2;
                markdown.Append(nested ? "  - " : "- ").Append(HtmlToMarkdown.Escape(entry.InstructionText)).Append('\n');
            }

            markdown.Append('\n');
        }

        var page = guide.Type == Core.Permissions.ItemType.Page;
        var inSection = false;
        foreach (var step in guide.Steps)
        {
            if (step.Kind == StepKind.Section)
            {
                // ADR 0074: in a page, its smaller headings and the sections of a guide on it are one level down; a
                // heading of the page itself (or a guide's title) ends the sections of the guide before it.
                markdown.Append(page && step.Level >= 2 ? "### " : "## ").Append(Heading(step.InstructionText)).Append("\n\n");
                inSection = !page || step.Group > 0;
                continue;
            }

            if (step.Kind == StepKind.Callout)
            {
                // EDT-07: a quote that starts with its label in bold, which any Markdown reader shows.
                var label = HtmlToMarkdown.Escape(Callouts.Label(step.CalloutStyle ?? CalloutStyle.Note, l));
                var lines = HtmlToMarkdown.Convert(step.InstructionHtml).Split('\n');
                markdown.Append("> **").Append(label).Append(":** ").Append(lines[0]).Append('\n');
                foreach (var line in lines.Skip(1))
                {
                    markdown.Append(line.Length == 0 ? ">" : "> " + line).Append('\n');
                }

                markdown.Append('\n');
                continue;
            }

            if (step.Number is not { } number)
            {
                // ADR 0074: a block of a page, as it is: its rich text (a divider is a rule), or its image and what it shows.
                var content = HtmlToMarkdown.Convert(step.InstructionHtml);
                if (content.Length > 0)
                {
                    markdown.Append(content).Append("\n\n");
                }

                if (step.Image is { } picture)
                {
                    markdown.Append("![").Append(HtmlToMarkdown.Escape(step.InstructionText)).Append(CultureInfo.InvariantCulture, $"]({picture.RelativePath})\n\n");
                }

                continue;
            }

            // A guide on a page has its steps one level further down than in its own export, under its title.
            var stepLevel = (inSection ? 3 : 2) + (page ? 1 : 0);
            markdown.Append('#', stepLevel).Append(' ').Append(HtmlToMarkdown.Escape(l["Step {0}", number])).Append("\n\n");
            var instruction = HtmlToMarkdown.Convert(step.InstructionHtml, l);
            if (instruction.Length > 0)
            {
                markdown.Append(instruction).Append("\n\n");
            }

            if (step.Image is { } image)
            {
                markdown.Append("![").Append(HtmlToMarkdown.Escape(ScreenshotText.Alt(l, number, step.InstructionText))).Append(CultureInfo.InvariantCulture, $"]({image.RelativePath})\n\n");
            }
        }

        return markdown.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>Text for a heading line. '#' is escaped too: a trailing "#" would otherwise close the heading.</summary>
    private static string Heading(string text) => HtmlToMarkdown.Escape(text).Replace("#", "\\#", StringComparison.Ordinal);
}
