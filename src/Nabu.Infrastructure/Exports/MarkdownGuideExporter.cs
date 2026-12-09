using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-02: a zip with <c>guide.md</c> (CommonMark) and the step images in <c>images/</c>, linked relatively, so the
/// folder reads correctly on GitHub, in VS Code, Obsidian or any Markdown viewer once unzipped.
/// </summary>
internal sealed class MarkdownGuideExporter(IStringLocalizer l) : IGuideExporter
{
    public const string DocumentName = "guide.md";

    public ExportFormat Format => ExportFormat.Markdown;

    public async Task WriteAsync(ExportDocument guide, Stream output, ExportProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        await ZipExport.AddTextAsync(zip, DocumentName, Render(guide, l), guide.ExportedUtc, cancellationToken);
        await progress.ReportAsync(10, cancellationToken);
        await ZipExport.AddImagesAsync(zip, guide, progress.Part(10, 100), cancellationToken);
    }

    /// <summary>
    /// The Markdown document, its words in the current language (the export job uses the requester's, L10N-01). Every
    /// piece of text is escaped, so nothing in the guide becomes markup. GEN-06: a section heading is a level-2
    /// heading and the steps under it level 3; a guide without sections keeps its steps at level 2.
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

        var inSection = false;
        foreach (var step in guide.Steps)
        {
            if (step.Kind == StepKind.Section)
            {
                markdown.Append("## ").Append(Heading(step.InstructionText)).Append("\n\n");
                inSection = true;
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
                continue;
            }

            markdown.Append(inSection ? "### " : "## ").Append(HtmlToMarkdown.Escape(l["Step {0}", number])).Append("\n\n");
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
