using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Wordprocessing;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-04 (ADR 0061): the list definitions of a guide's Word document. Steps are one numbered list (1, 2, 3 and on,
/// straight through section headings and callouts); bulleted lists share one definition; each numbered list in rich
/// text gets an instance of its own that starts at 1.
/// </summary>
internal sealed class WordNumbering
{
    public const int StepsId = 1;

    public const int BulletsId = 2;

    public const int MaxLevel = 8;

    private const int StepsDefinition = 0;
    private const int BulletsDefinition = 1;
    private const int OrderedDefinition = 2;

    /// <summary>The bullets of the levels of a list, in turn.</summary>
    public static readonly string[] Bullets = ["•", "◦", "▪"];

    private int _next = 3;

    public WordNumbering(string stepNumberColour, int stepIndent)
    {
        Element = new Numbering(
            new AbstractNum(
                new MultiLevelType { Val = MultiLevelValues.SingleLevel },
                new Level(
                    new StartNumberingValue { Val = 1 },
                    new NumberingFormat { Val = NumberFormatValues.Decimal },
                    new LevelText { Val = "%1." },
                    new LevelJustification { Val = LevelJustificationValues.Left },
                    new PreviousParagraphProperties(new Indentation { Left = Twips(stepIndent), Hanging = Twips(stepIndent) }),
                    new NumberingSymbolRunProperties(new Bold(), new Color { Val = stepNumberColour }))
                { LevelIndex = 0 })
            { AbstractNumberId = StepsDefinition },
            List(BulletsDefinition, ordered: false),
            List(OrderedDefinition, ordered: true),
            new NumberingInstance(new AbstractNumId { Val = StepsDefinition }) { NumberID = StepsId },
            new NumberingInstance(new AbstractNumId { Val = BulletsDefinition }) { NumberID = BulletsId });
    }

    public Numbering Element { get; }

    /// <summary>ADR 0074: a new list of steps that starts at 1, for the next guide on a page.</summary>
    public int NewStepsList()
    {
        var id = _next++;
        Element.Append(new NumberingInstance(
            new AbstractNumId { Val = StepsDefinition },
            new LevelOverride(new StartOverrideNumberingValue { Val = 1 }) { LevelIndex = 0 })
        { NumberID = id });
        return id;
    }

    /// <summary>A new numbered list whose <paramref name="level"/> starts at 1.</summary>
    public int NewOrderedList(int level)
    {
        var id = _next++;
        Element.Append(new NumberingInstance(
            new AbstractNumId { Val = OrderedDefinition },
            new LevelOverride(new StartOverrideNumberingValue { Val = 1 }) { LevelIndex = level })
        { NumberID = id });
        return id;
    }

    private static AbstractNum List(int definition, bool ordered)
    {
        var list = new AbstractNum(new MultiLevelType { Val = MultiLevelValues.HybridMultilevel }) { AbstractNumberId = definition };
        for (var level = 0; level <= MaxLevel; level++)
        {
            var indent = HtmlToWord.ListIndent * (level + 1);
            list.Append(new Level(
                new StartNumberingValue { Val = 1 },
                new NumberingFormat { Val = ordered ? NumberFormatValues.Decimal : NumberFormatValues.Bullet },
                new LevelText { Val = ordered ? "%" + (level + 1).ToString(CultureInfo.InvariantCulture) + "." : Bullets[level % Bullets.Length] },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(new Indentation { Left = Twips(indent), Hanging = Twips(HtmlToWord.ListIndent) }))
            { LevelIndex = level });
        }

        return list;
    }

    private static string Twips(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// EXP-04 (ADR 0061): the styles of a guide's Word document. Built-in styles keep their built-in names (so Word shows
/// them in its own language and the navigation pane finds the headings); Nabu's own start with "Nabu".
/// </summary>
internal static class WordStyles
{
    public const string Normal = "Normal";
    public const string Title = "Title";
    public const string Heading1 = "Heading1";

    /// <summary>ADR 0074: a page's smaller headings, and the sections of a guide on a page.</summary>
    public const string Heading2 = "Heading2";
    public const string Details = "NabuDetails";
    public const string Quote = "Quote";
    public const string CodeBlock = "HTMLPreformatted";
    public const string Code = "HTMLCode";
    public const string Hyperlink = "Hyperlink";
    public const string Footer = "Footer";
    public const string Picture = "NabuPicture";

    /// <summary>The paragraph style of a callout of <paramref name="style"/>: NabuCalloutTip and so on.</summary>
    public static string Callout(CalloutStyle style) => "NabuCallout" + (Enum.IsDefined(style) ? style : CalloutStyle.Note);

    /// <summary>The styles part: body text in the document's language, the title ruled in <paramref name="accent"/>.</summary>
    public static Styles Create(string language, string accent)
    {
        var styles = new Styles(
            new DocDefaults(
                new RunPropertiesDefault(new RunPropertiesBaseStyle(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", ComplexScript = "Calibri", EastAsia = "Calibri" },
                    new FontSize { Val = "22" },
                    new FontSizeComplexScript { Val = "22" },
                    new Languages { Val = language, EastAsia = language, Bidi = language })),
                new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(
                    new SpacingBetweenLines { After = "120", Line = "264", LineRule = LineSpacingRuleValues.Auto }))),
            ParagraphStyle(Normal, "Normal", basedOn: null, isDefault: true),
            ParagraphStyle(Title, "Title", Normal,
                paragraph: new StyleParagraphProperties(
                    new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 12, Space = 4, Color = accent }),
                    new SpacingBetweenLines { After = "80" },
                    new ContextualSpacing()),
                run: new StyleRunProperties(new Bold(), new Kern { Val = 28 }, new FontSize { Val = "40" }, new FontSizeComplexScript { Val = "40" })),
            ParagraphStyle(Heading1, "heading 1", Normal,
                paragraph: new StyleParagraphProperties(
                    new KeepNext(),
                    new KeepLines(),
                    new SpacingBetweenLines { Before = "360", After = "120" },
                    new OutlineLevel { Val = 0 }),
                run: new StyleRunProperties(new Bold(), new FontSize { Val = "28" }, new FontSizeComplexScript { Val = "28" })),
            ParagraphStyle(Heading2, "heading 2", Normal,
                paragraph: new StyleParagraphProperties(
                    new KeepNext(),
                    new KeepLines(),
                    new SpacingBetweenLines { Before = "240", After = "80" },
                    new OutlineLevel { Val = 1 }),
                run: new StyleRunProperties(new Bold(), new FontSize { Val = "24" }, new FontSizeComplexScript { Val = "24" })),
            ParagraphStyle(Details, "Nabu guide details", Normal,
                paragraph: new StyleParagraphProperties(new SpacingBetweenLines { After = "240" }),
                run: new StyleRunProperties(new Color { Val = "595959" }, new FontSize { Val = "18" }, new FontSizeComplexScript { Val = "18" })),
            ParagraphStyle(Quote, "Quote", Normal,
                paragraph: new StyleParagraphProperties(
                    new ParagraphBorders(new LeftBorder { Val = BorderValues.Single, Size = 18, Space = 8, Color = "DEE2E6" })),
                run: new StyleRunProperties(new Color { Val = "495057" })),
            ParagraphStyle(CodeBlock, "HTML Preformatted", Normal,
                paragraph: new StyleParagraphProperties(
                    new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = "F2F2F2" },
                    new SpacingBetweenLines { After = "120", Line = "240", LineRule = LineSpacingRuleValues.Auto }),
                run: new StyleRunProperties(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas", ComplexScript = "Consolas" }, new FontSize { Val = "19" }, new FontSizeComplexScript { Val = "19" })),
            ParagraphStyle(Picture, "Nabu screenshot", Normal,
                paragraph: new StyleParagraphProperties(new SpacingBetweenLines { Before = "120", After = "240" })),
            ParagraphStyle(Footer, "footer", Normal,
                paragraph: new StyleParagraphProperties(new SpacingBetweenLines { After = "0" }),
                run: new StyleRunProperties(new Color { Val = "6C757D" }, new FontSize { Val = "16" }, new FontSizeComplexScript { Val = "16" })),
            CharacterStyle(Hyperlink, "Hyperlink", new StyleRunProperties(new Color { Val = "0A58CA" }, new Underline { Val = UnderlineValues.Single })),
            CharacterStyle(Code, "HTML Code", new StyleRunProperties(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas", ComplexScript = "Consolas" }, new FontSize { Val = "19" }, new FontSizeComplexScript { Val = "19" })));

        // EDT-07: the colours of the print view's callouts; consecutive paragraphs of one callout share its box.
        foreach (var (style, fill, border, text) in new[]
        {
            (CalloutStyle.Tip, "D1E7DD", "198754", "0A3622"),
            (CalloutStyle.Note, "CFE2FF", "0D6EFD", "052C65"),
            (CalloutStyle.Warning, "FFF3CD", "FFC107", "664D03"),
            (CalloutStyle.Danger, "F8D7DA", "DC3545", "58151C"),
        })
        {
            styles.Append(ParagraphStyle(Callout(style), "Nabu callout " + Callouts.Name(style), Normal,
                paragraph: new StyleParagraphProperties(
                    new ParagraphBorders(
                        new TopBorder { Val = BorderValues.Single, Size = 4, Space = 4, Color = border },
                        new LeftBorder { Val = BorderValues.Single, Size = 24, Space = 6, Color = border },
                        new BottomBorder { Val = BorderValues.Single, Size = 4, Space = 4, Color = border },
                        new RightBorder { Val = BorderValues.Single, Size = 4, Space = 6, Color = border }),
                    new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = fill },
                    new SpacingBetweenLines { After = "0" },
                    new Indentation { Left = "170", Right = "170" }),
                run: new StyleRunProperties(new Color { Val = text })));
        }

        return styles;
    }

    private static Style ParagraphStyle(string id, string name, string? basedOn, bool isDefault = false, StyleParagraphProperties? paragraph = null, StyleRunProperties? run = null)
    {
        var style = new Style { Type = StyleValues.Paragraph, StyleId = id, Default = isDefault ? OnOffValue.FromBoolean(true) : null };
        style.Append(new StyleName { Val = name });
        if (basedOn is not null)
        {
            style.Append(new BasedOn { Val = basedOn });
            style.Append(new NextParagraphStyle { Val = Normal });
        }

        style.Append(new PrimaryStyle());
        if (paragraph is not null)
        {
            style.Append(paragraph);
        }

        if (run is not null)
        {
            style.Append(run);
        }

        return style;
    }

    private static Style CharacterStyle(string id, string name, StyleRunProperties run)
    {
        var style = new Style { Type = StyleValues.Character, StyleId = id };
        style.Append(new StyleName { Val = name });
        style.Append(run);
        return style;
    }
}
