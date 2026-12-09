using System.Text;
using System.Text.RegularExpressions;

namespace Nabu.UnitTests.Localization;

/// <summary>
/// L10N-01 (ADR 0029): scripts show no English of their own. Every string literal that reads like text for a person
/// (a capitalised word or sentence, or the text and labels inside an HTML template) must be the key of a
/// <c>t('…')</c> call. Words scripts compare rather than show (keys, enum values, HTTP methods) are listed below.
/// </summary>
public sealed partial class ScriptTextTests
{
    /// <summary>Values scripts compare or send, never show: keyboard keys, enum names from the API, data transfer types.</summary>
    private static readonly HashSet<string> Technical = new(StringComparer.Ordinal)
    {
        "Enter", "Escape", "Tab", "Backspace", "Delete", "Home", "End", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "PageUp", "PageDown",
        "Files", "Content-Type", "Retry-After",
        "Owner", "Admin", "Editor", "Viewer", "Guest",
        "None", "View", "Comment", "Edit", "Manage", "User", "Team",
        "Workspace", "Anyone",
        "Draft", "Published",
        "Queued", "Running", "Succeeded", "Completed", "Failed",
        "Markdown", "Html", "Pdf", "Docx", "Zip",
        "Click", "Type", "Navigate", "Select", "Manual", "Section", "Callout", "Tip", "Note", "Warning", "Danger",
        "Email", "Phone", "CardNumber", "Iban", "NationalId", "ApiKey", "Custom",
        "Length", "UniqueChars", "Digit", "Lowercase", "Uppercase", "NonAlphanumeric",

        // ADR 0055: annotation kinds and sizes (Nabu.Core.Guides.AnnotationKind, AnnotationSize), and the letters a
        // label's font is measured with.
        "Arrow", "Rectangle", "Ellipse", "Line", "Freehand", "Text", "Badge", "Spotlight", "Small", "Medium", "Large", "Hg",

        // ADR 0057: what a version is (GuideVersionKind) and what happened to a row or words between two (RowChange, DiffSpanKind).
        "Automatic", "Named", "BeforeRestore", "Restored", "Same", "Added", "Removed", "Changed", "Moved",

        // ADR 0058 and 0074: the version a review keeps (GuideVersionKind.Review), which the page history names.
        "Review",

        // ADR 0074: the kind of item a shared panel is about (ItemType).
        "Page",

        // ADR 0058: what a reviewer decided (ReviewDecision).
        "Approved", "ChangesRequested",

        // ADR 0059: the kinds of page blocks (PageBlockKind) and where a video comes from (VideoProvider).
        "Heading", "Guide", "Video", "Image", "File", "Upload", "YouTube",

        // ADR 0062: what an AI suggestion would change (AiSuggestionKind), and the versions kept around AI changes and
        // reviews (GuideVersionKind).
        "StepText", "ControlLabel", "Title", "Description", "Summary", "Prerequisite", "BeforeAiChange", "Review",
        // ADR 0074: the page blocks added in v1.0 (PageBlockKind).
        "Divider",

        // EDT-10: the DOMException a browser raises when the person cancels screen sharing.
        "NotAllowedError",
    };

    [Fact]
    public void Scripts_show_no_text_except_through_t()
    {
        var root = FindRoot();
        var folder = Path.Combine(root, "src", "Nabu.Web", "wwwroot", "js");
        var findings = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(folder, "*.js", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            foreach (var (line, text) in UntranslatedText(File.ReadAllText(file)))
            {
                findings.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{Path.GetRelativePath(root, file)}:{line}: {text}");
            }
        }

        findings.ToString().Should().BeEmpty("text a script shows must go through nabu.t('English text') (ADR 0029)");
    }

    [Fact]
    public void The_scan_finds_text_in_every_form_a_script_writes_it()
    {
        const string script = """
            const a = t('Saved');
            const b = 'Couldn\'t save the step.';
            if (event.key === 'Enter') { }
            $('<button type="button" aria-label="Close">Undo</button>');
            const c = `Step ${n} of the guide`;
            const d = nabu.t("It's done");
            // 'Not code'
            /* 'Nor this' */
            const e = '/api/v1/guides/' + id;
            const f = 'step-image is-zoomed';
            """;

        UntranslatedText(script).Select(f => f.Text).Should().Equal(
            "Couldn't save the step.",
            "aria-label=\"Close\"",
            "Undo",
            "Step ${n} of the guide");
    }

    internal static List<(int Line, string Text)> UntranslatedText(string source)
    {
        var findings = new List<(int, string)>();
        foreach (var literal in Literals(source))
        {
            if (literal.IsTemplate)
            {
                if (SentenceInTemplate().IsMatch(Regex.Replace(literal.Text, @"\$\{[^}]*\}", " ")))
                {
                    findings.Add((literal.Line, literal.Text));
                }

                continue;
            }

            if (TranslationCall().IsMatch(source[..literal.Start]))
            {
                continue;
            }

            if (literal.Text.Contains('<', StringComparison.Ordinal) && literal.Text.Contains('>', StringComparison.Ordinal))
            {
                foreach (Match attribute in VisibleAttribute().Matches(literal.Text))
                {
                    findings.Add((literal.Line, attribute.Value));
                }

                foreach (Match text in TextBetweenTags().Matches(literal.Text))
                {
                    findings.Add((literal.Line, text.Groups["text"].Value.Trim()));
                }

                continue;
            }

            if (Capitalised().IsMatch(literal.Text) && !Technical.Contains(literal.Text))
            {
                findings.Add((literal.Line, literal.Text));
            }
        }

        return findings;
    }

    private sealed record Literal(int Start, int Line, string Text, bool IsTemplate);

    /// <summary>String and template literals, outside comments, with their escapes resolved.</summary>
    private static IEnumerable<Literal> Literals(string source)
    {
        var line = 1;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '\n')
            {
                line++;
            }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }

                line++;
            }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end + 1;
                line += source.AsSpan(i, end - i).Count('\n');
                i = end;
            }
            else if (c is '\'' or '"' or '`')
            {
                var start = i;
                var startLine = line;
                var text = new StringBuilder();
                for (i++; i < source.Length && source[i] != c; i++)
                {
                    if (source[i] == '\\' && i + 1 < source.Length)
                    {
                        text.Append(source[++i]);
                        continue;
                    }

                    if (source[i] == '\n')
                    {
                        line++;
                    }

                    text.Append(source[i]);
                }

                yield return new Literal(start, startLine, text.ToString(), c == '`');
            }
        }
    }

    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Nabu.sln")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (with Nabu.sln) was not found.");
    }

    [GeneratedRegex(@"(?<![\w$])t\(\s*$")]
    private static partial Regex TranslationCall();

    [GeneratedRegex(@"^[A-Z][a-z’']")]
    private static partial Regex Capitalised();

    [GeneratedRegex(@"[A-Z][a-z’']+\s+[a-z]{2,}")]
    private static partial Regex SentenceInTemplate();

    [GeneratedRegex(@"\b(?:aria-label|title|placeholder|alt|data-confirm)=""[^""]*[A-Za-z]{2,}[^""]*""")]
    private static partial Regex VisibleAttribute();

    [GeneratedRegex(@">(?<text>[^<>]*[A-Za-z]{2,}[^<>]*)<")]
    private static partial Regex TextBetweenTags();
}
