using System.Globalization;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-01: the dedicated print view a PDF is printed from, and EXP-03: the page of an HTML export. Titles and names are
/// HTML-encoded; instructions and the description are stored sanitised (SEC-14), so they are written as HTML. Images
/// are always the flattened ones (PRV-02): referenced relatively (<c>images/step-001.png</c>) for printing, or held in
/// the page itself for an HTML export. The page has no script and allows no resource from anywhere but the export's
/// own origin (or, for HTML, from itself). GEN-06: a section heading is an <c>h2</c> under the guide's <c>h1</c> (so it
/// is in the PDF's outline), followed by its own list of steps, which carries on the numbering. EDT-07: a callout ends
/// the list it interrupts and is a box that starts with its label, so it reads the same in black and white; a callout
/// inside a step's text (ADR 0077) is the same box, within the step. BRD-02
/// (ADR 0061): the workspace's logo heads the page, its colour draws the rule under the title and the step numbers'
/// badges (their digits white or black, whichever reads better), and its footer text ends every page. ADR 0074: a
/// page is printed the same way: its blocks as they are (a heading is an <c>h2</c> or <c>h3</c>), and each guide on
/// it under its own heading, its steps numbered from 1; PAG-04: its table of contents follows the title, linking to
/// the headings, which carry the viewer's ids. SHR-10 (ADR 0080): the viewer's Print button prints the same view in the
/// browser (<see cref="RenderForBrowser"/>).
/// </summary>
public static class GuidePrintView
{
    private const string Styles = """
        html { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
        body { margin: 0; color: #212529; font: 10.5pt/1.45 "Segoe UI", "Helvetica Neue", Arial, "Liberation Sans", "Noto Sans", "DejaVu Sans", sans-serif; }
        header { border-bottom: 2pt solid var(--accent); margin: 0 0 4pt; }
        .logo { display: block; width: auto; height: auto; max-width: 50%; max-height: 40pt; margin: 0 0 8pt; border: 0; border-radius: 0; }
        h1 { font-size: 20pt; line-height: 1.2; margin: 0 0 4pt; overflow-wrap: anywhere; }
        .details { color: #6c757d; font-size: 9pt; margin: 0 0 10pt; }
        .description { margin: 0 0 12pt; overflow-wrap: anywhere; }
        .description p, .text p { margin: 0 0 4pt; }
        h2 { font-size: 14pt; line-height: 1.25; margin: 16pt 0 2pt; overflow-wrap: anywhere; break-after: avoid; page-break-after: avoid; }
        .steps { list-style: none; margin: 0; padding: 0; }
        .step { break-inside: avoid; page-break-inside: avoid; border-top: 1px solid #dee2e6; padding: 10pt 0; }
        header + .steps > .step:first-child { border-top: 0; }
        .step-head { display: flex; align-items: flex-start; gap: 8pt; }
        .number { flex: none; box-sizing: border-box; min-width: 18pt; height: 18pt; padding: 0 5pt; border-radius: 9pt; background: var(--accent); color: var(--on-accent); font-size: 9pt; font-weight: 600; line-height: 18pt; text-align: center; }
        .text { flex: 1; min-width: 0; overflow-wrap: anywhere; }
        figure { margin: 8pt 0 0; text-align: center; }
        img { box-sizing: border-box; width: auto; height: auto; max-width: 100%; max-height: 190mm; border: 1px solid #dee2e6; border-radius: 3pt; }
        a { color: #0a58ca; }
        code, pre { font-family: "Cascadia Mono", Consolas, "Liberation Mono", "DejaVu Sans Mono", monospace; font-size: 9pt; }
        pre { white-space: pre-wrap; background: #f8f9fa; border-radius: 3pt; padding: 6pt; }
        blockquote { margin: 0 0 4pt; padding-left: 8pt; border-left: 3px solid #dee2e6; color: #495057; }
        ul, ol { margin: 0 0 4pt; padding-left: 16pt; }
        .callout { break-inside: avoid; page-break-inside: avoid; margin: 8pt 0; padding: 6pt 9pt; border: 1px solid; border-left-width: 4pt; border-radius: 3pt; overflow-wrap: anywhere; }
        .callout p { margin: 0 0 4pt; }
        .callout > :last-child, .callout .text > :last-child { margin-bottom: 0; }
        .callout a { color: inherit; }
        .callout-label { font-weight: 600; }
        .callout-tip { background: #d1e7dd; border-color: #198754; color: #0a3622; }
        .callout-note { background: #cfe2ff; border-color: #0d6efd; color: #052c65; }
        .callout-warning { background: #fff3cd; border-color: #ffc107; color: #664d03; }
        .callout-danger { background: #f8d7da; border-color: #dc3545; color: #58151c; }
        h3 { font-size: 12pt; line-height: 1.25; margin: 12pt 0 2pt; overflow-wrap: anywhere; break-after: avoid; page-break-after: avoid; }
        .content { margin: 8pt 0; overflow-wrap: anywhere; }
        .content p { margin: 0 0 4pt; }
        hr { border: 0; border-top: 1px solid #adb5bd; margin: 12pt 0; }
        .contents { margin: 0 0 12pt; }
        .contents h2 { margin-top: 8pt; }
        .contents ol { list-style: none; margin: 0; padding: 0; }
        .contents li { margin: 0 0 2pt; overflow-wrap: anywhere; }
        .contents li.sub { padding-left: 12pt; }
        """;

    /// <summary>EXP-03: an HTML export is read on screens as well as printed, so its text is kept to a readable width.</summary>
    private const string PageStyles = """
        body { max-width: 52rem; margin: 2rem auto; padding: 0 1.25rem 2rem; }
        .brand-footer { margin: 16pt 0 0; padding-top: 6pt; border-top: 1px solid #dee2e6; color: #6c757d; font-size: 9pt; overflow-wrap: anywhere; }
        .brand-footer p { margin: 0 0 2pt; }
        @media print { body { max-width: none; margin: 0; padding: 0; } }
        """;

    /// <summary>The print view of <paramref name="guide"/>, allowed to load images only from <paramref name="origin"/>.</summary>
    public static string Render(ExportDocument guide, string origin, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(origin);
        return Render(guide, l, "img-src " + origin, image => image.RelativePath, page: false);
    }

    /// <summary>
    /// SHR-10 (ADR 0080): the print view in the reader's browser, laid out as an HTML export is (for screens, and for
    /// paper with <c>@media print</c>), so it ends with the footer text and the credit. Images come from
    /// <paramref name="source"/>, on this server. The style carries <paramref name="nonce"/>, which the response's
    /// Content Security Policy names, and <paramref name="script"/> (on this server) prints the page when asked to.
    /// </summary>
    public static string RenderForBrowser(ExportDocument guide, IStringLocalizer l, Func<ExportImage, string> source, string nonce, string script) =>
        Render(guide, l, "img-src 'self'; script-src 'self'", source, page: true, nonce, script);

    /// <summary>
    /// The page of <paramref name="guide"/>: images (the logo too) take their address from <paramref name="source"/>,
    /// and <paramref name="imagePolicy"/> is the Content Security Policy that allows them. A <paramref name="page"/> (an
    /// HTML export) is laid out for screens too and ends with the workspace's footer text; for printing, the footer
    /// text goes in every page's footer instead (<see cref="Footer"/>).
    /// </summary>
    internal static string Render(ExportDocument guide, IStringLocalizer l, string imagePolicy, Func<ExportImage, string> source, bool page, string? nonce = null, string? script = null)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(source);
        var brand = guide.Branding;
        var html = new StringBuilder();
        html.Append("<!doctype html>\n<html lang=\"").Append(Encode(CultureInfo.CurrentUICulture.Name)).Append("\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; ").Append(Encode(imagePolicy)).Append("; style-src 'unsafe-inline'\">\n");
        if (page)
        {
            html.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        }

        html.Append("<title>").Append(Encode(guide.Title)).Append("</title>\n")
            .Append(nonce is null ? "<style>\n" : "<style nonce=\"" + Encode(nonce) + "\">\n")
            .Append(CultureInfo.InvariantCulture, $":root {{ --accent: {brand.Accent}; --on-accent: {brand.OnAccent}; }}\n")
            .Append(Styles).Append('\n');
        if (page)
        {
            html.Append(PageStyles).Append('\n');
        }

        html.Append("</style>\n");
        if (script is not null)
        {
            html.Append("<script src=\"").Append(Encode(script)).Append("\" defer></script>\n");
        }

        html.Append("</head>\n<body>\n<header>\n");
        if (brand.Logo is { } logo)
        {
            html.Append(CultureInfo.InvariantCulture, $"<img class=\"logo\" src=\"{Encode(source(logo))}\" width=\"{logo.Width}\" height=\"{logo.Height}\" alt=\"{Encode(brand.WorkspaceName ?? string.Empty)}\">\n");
        }

        html.Append("<h1>").Append(Encode(guide.Title)).Append("</h1>\n")
            .Append("<p class=\"details\">").Append(Encode(ExportText.Details(guide, l))).Append("</p>\n");
        if (!string.IsNullOrWhiteSpace(guide.DescriptionHtml))
        {
            html.Append("<div class=\"description\">").Append(guide.DescriptionHtml).Append("</div>\n");
        }

        html.Append("</header>\n");
        if (guide.HasContents)
        {
            // PAG-04 (ADR 0074): a page's table of contents, as in its viewer, linking to the headings' ids.
            html.Append("<nav class=\"contents\" aria-labelledby=\"contents-title\">\n<h2 id=\"contents-title\">").Append(Encode(l["Contents"])).Append("</h2>\n<ol>\n");
            foreach (var entry in guide.Contents)
            {
                html.Append(entry.Level >= 2 ? "<li class=\"sub\">" : "<li>")
                    .Append("<a href=\"#").Append(Encode(entry.Anchor!)).Append("\">").Append(Encode(entry.InstructionText)).Append("</a></li>\n");
            }

            html.Append("</ol>\n</nav>\n");
        }

        var listOpen = false;
        var group = 0;
        foreach (var step in guide.Steps)
        {
            if (step.Kind == StepKind.Section)
            {
                if (listOpen)
                {
                    html.Append("</ol>\n");
                    listOpen = false;
                }

                var heading = step.Level >= 2 ? "h3" : "h2";
                html.Append('<').Append(heading);
                if (step.Anchor is { } anchor)
                {
                    html.Append(" id=\"").Append(Encode(anchor)).Append('"');
                }

                html.Append('>').Append(Encode(step.InstructionText)).Append("</").Append(heading).Append(">\n");
                continue;
            }

            if (step.Kind == StepKind.Callout)
            {
                if (listOpen)
                {
                    html.Append("</ol>\n");
                    listOpen = false;
                }

                var style = step.CalloutStyle ?? CalloutStyle.Note;
                html.Append("<div class=\"callout callout-").Append(Callouts.Name(style)).Append("\" role=\"note\"><div class=\"callout-label\">")
                    .Append(Encode(Callouts.Label(style, l))).Append("</div><div class=\"text\">").Append(step.InstructionHtml).Append("</div></div>\n");
                continue;
            }

            if (step.Number is not { } number)
            {
                // ADR 0074: a block of a page, as it is: its rich text, or its image and what the image shows.
                if (listOpen)
                {
                    html.Append("</ol>\n");
                    listOpen = false;
                }

                if (!string.IsNullOrWhiteSpace(step.InstructionHtml))
                {
                    html.Append("<div class=\"content\">").Append(step.InstructionHtml).Append("</div>\n");
                }

                if (step.Image is { } picture)
                {
                    html.Append(CultureInfo.InvariantCulture, $"<figure><img src=\"{Encode(source(picture))}\" width=\"{picture.Width}\" height=\"{picture.Height}\" alt=\"{Encode(step.InstructionText)}\"></figure>\n");
                }

                continue;
            }

            if (listOpen && step.Group != group)
            {
                html.Append("</ol>\n");
                listOpen = false;
            }

            group = step.Group;
            if (!listOpen)
            {
                html.Append(number == 1 ? "<ol class=\"steps\">\n" : string.Create(CultureInfo.InvariantCulture, $"<ol class=\"steps\" start=\"{number}\">\n"));
                listOpen = true;
            }

            // ADR 0074: the steps of each guide on a page are numbered from 1, so their anchors name the guide too.
            var id = step.Group == 0 ? $"step-{number}" : $"g{step.Group}-step-{number}";
            html.Append(CultureInfo.InvariantCulture, $"<li class=\"step\" id=\"{id}\">\n<div class=\"step-head\"><span class=\"number\">{number}</span>")
                .Append("<div class=\"text\">").Append(Callouts.ForReaders(step.InstructionHtml, l, labelTag: "div")).Append("</div></div>\n");
            if (step.Image is { } image)
            {
                html.Append(CultureInfo.InvariantCulture, $"<figure><img src=\"{Encode(source(image))}\" width=\"{image.Width}\" height=\"{image.Height}\" alt=\"{Encode(ScreenshotText.Alt(l, number, step.InstructionText))}\"></figure>\n");
            }

            html.Append("</li>\n");
        }

        if (listOpen)
        {
            html.Append("</ol>\n");
        }

        // BRD-04 (ADR 0080): the credit, unless the workspace turned it off; printed, it is in every page's footer.
        if (page && (brand.Footer is not null || brand.Credit))
        {
            html.Append("<footer class=\"brand-footer\">");
            if (brand.Footer is { } footer)
            {
                html.Append("<p>").Append(Encode(footer)).Append("</p>");
            }

            if (brand.Credit)
            {
                html.Append("<p class=\"nabu-credit\">").Append(Encode(l["Made with Nabu"])).Append("</p>");
            }

            html.Append("</footer>\n");
        }

        return html.Append("</body>\n</html>\n").ToString();
    }

    /// <summary>
    /// The page footer: the guide's title and the page number, under the workspace's footer text if it has one
    /// (BRD-02), with <paramref name="credit"/> ("Made with Nabu", BRD-04) between them if given. Chromium fills in the
    /// page numbers.
    /// </summary>
    public static string Footer(string title, string? text = null, string? credit = null)
    {
        var footer = new StringBuilder("<div style=\"box-sizing:border-box;width:100%;padding:0 14mm;font:8px Arial,'Liberation Sans',sans-serif;color:#6c757d\">");
        if (!string.IsNullOrWhiteSpace(text))
        {
            footer.Append("<div style=\"margin:0 0 2px;text-align:center;overflow-wrap:anywhere\">").Append(Encode(text)).Append("</div>");
        }

        return footer.Append("<div style=\"display:flex;justify-content:space-between;gap:12px\">")
            .Append("<span style=\"overflow:hidden;white-space:nowrap;text-overflow:ellipsis\">").Append(Encode(title)).Append("</span>")
            .Append(string.IsNullOrWhiteSpace(credit) ? string.Empty : "<span style=\"white-space:nowrap\">" + Encode(credit) + "</span>")
            .Append("<span style=\"white-space:nowrap\"><span class=\"pageNumber\"></span> / <span class=\"totalPages\"></span></span></div></div>")
            .ToString();
    }

    /// <summary>Escapes the characters that matter in HTML text and attributes; the page is UTF-8, so the rest stay as they are.</summary>
    private static string Encode(string text)
    {
        var builder = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            builder.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#39;",
                _ => c.ToString(),
            });
        }

        return builder.ToString();
    }
}
