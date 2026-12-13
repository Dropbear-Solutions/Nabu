using Nabu.Core.Workspaces;

namespace Nabu.UnitTests.Workspaces;

/// <summary>BRD-02 (ADR 0061): a workspace's colour and footer text, and how the colour is kept readable.</summary>
public sealed class BrandingTests
{
    [Theory]
    [InlineData("#1A73E8", "#1a73e8")]
    [InlineData("1a73e8", "#1a73e8")]
    [InlineData("  #abc ", "#aabbcc")]
    [InlineData("FFF", "#ffffff")]
    public void Colours_are_kept_as_six_lower_case_digits(string value, string expected)
    {
        Branding.NormaliseColour(value, out var valid).Should().Be(expected);
        valid.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_colour_is_none(string? value)
    {
        Branding.NormaliseColour(value, out var valid).Should().BeNull();
        valid.Should().BeTrue();
    }

    [Theory]
    [InlineData("blue")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#ggg")]
    [InlineData("red; background: url(x)")]
    [InlineData("#fff\"><script>")]
    public void Anything_else_is_refused(string value)
    {
        Branding.NormaliseColour(value, out var valid).Should().BeNull();
        valid.Should().BeFalse();
    }

    [Fact]
    public void Footer_text_is_one_line_without_control_characters()
    {
        Branding.NormaliseFooter("  Contoso Ltd.\r\n  For internal\tuse only \u0007 ").Should().Be("Contoso Ltd. For internal use only");
        Branding.NormaliseFooter(" \n ").Should().BeNull();
        Branding.NormaliseFooter(null).Should().BeNull();
    }

    [Fact]
    public void Contrast_follows_wcag()
    {
        Branding.Contrast("#ffffff", "#000000").Should().BeApproximately(21, 0.01);
        Branding.Contrast("#777777", "#ffffff").Should().BeApproximately(4.48, 0.01);
        Branding.Contrast("#0d6efd", "#0d6efd").Should().Be(1);
    }

    [Theory]
    [InlineData("#0d6efd", true)]
    [InlineData("#767676", true)]
    [InlineData("#000000", true)]
    [InlineData("#777777", false)]
    [InlineData("#ffcc00", false)]
    [InlineData("#ffffff", false)]
    public void BRD_01_the_settings_page_warns_about_colours_text_cannot_be_read_in_on_white(string colour, bool reads) =>
        Branding.ReadsOnWhite(colour).Should().Be(reads);

    [Theory]
    [InlineData(4.478, "4.4")]
    [InlineData(4.5, "4.5")]
    [InlineData(1.512, "1.5")]
    [InlineData(21, "21.0")]
    public void Ratios_show_one_decimal_rounded_down_so_a_shortfall_never_reads_as_4_5(double ratio, string shown) =>
        Branding.FormatRatio(ratio, System.Globalization.CultureInfo.InvariantCulture).Should().Be(shown);

    [Theory]
    [InlineData("#0d6efd", "#ffffff")]
    [InlineData("#ffc107", "#000000")]
    [InlineData("#ffffff", "#000000")]
    [InlineData("#000000", "#ffffff")]
    [InlineData("#767676", "#ffffff")]
    [InlineData("#777777", "#000000")]
    [InlineData("#595959", "#ffffff")]
    public void Numbers_take_white_digits_where_they_read_and_black_ones_elsewhere(string background, string expected) =>
        Branding.TextOn(background).Should().Be(expected);

    [Fact]
    public void The_text_colour_on_any_brand_colour_reads_at_4_5_to_1_or_better()
    {
        for (var grey = 0; grey <= 255; grey += 5)
        {
            var colour = $"#{grey:x2}{grey:x2}{grey:x2}";
            Branding.Contrast(colour, Branding.TextOn(colour)).Should().BeGreaterThanOrEqualTo(Branding.MinimumTextContrast, colour);
        }

        foreach (var colour in new[] { "#ff0000", "#00ff00", "#0000ff", "#ffff00", "#00ffff", "#ff00ff", "#ff8800", "#8a2be2" })
        {
            Branding.Contrast(colour, Branding.TextOn(colour)).Should().BeGreaterThanOrEqualTo(Branding.MinimumTextContrast, colour);
        }
    }

    [Theory]
    [InlineData("#0d6efd")]
    [InlineData("#ffc107")]
    [InlineData("#ffffff")]
    [InlineData("#00ff00")]
    [InlineData("#003366")]
    public void Colours_used_as_text_are_darkened_until_they_read_on_white(string colour)
    {
        var text = Branding.ReadableOnWhite(colour);

        Branding.Contrast(text, "#ffffff").Should().BeGreaterThanOrEqualTo(Branding.MinimumTextContrast);
        if (Branding.Contrast(colour, "#ffffff") >= Branding.MinimumTextContrast)
        {
            text.Should().Be(colour, "a colour that reads already is kept");
        }
    }

    [Theory]
    [InlineData("#0d6efd")]
    [InlineData("#003366")]
    [InlineData("#000000")]
    [InlineData("#ffd60a")]
    [InlineData("#ffffff")]
    public void Colours_used_as_text_on_the_dark_page_are_lightened_until_they_read(string colour)
    {
        var text = Branding.ReadableOnDark(colour);

        Branding.Contrast(text, Branding.DarkBackground).Should().BeGreaterThanOrEqualTo(Branding.MinimumTextContrast);
        if (Branding.Contrast(colour, Branding.DarkBackground) >= Branding.MinimumTextContrast)
        {
            text.Should().Be(colour, "a colour that reads already is kept");
        }
    }

    [Fact]
    public void Lighter_and_darker_move_towards_white_and_black()
    {
        Branding.Lighter("#000000", 0.2).Should().Be("#333333");
        Branding.Lighter("#ffffff", 0.5).Should().Be("#ffffff");
        Branding.Darker("#ffffff", 0.85).Should().Be("#d8d8d8");
        Branding.Rgb("#0d6efd").Should().Be("13, 110, 253");
    }

    [Theory]
    [InlineData("#0d6efd")]
    [InlineData("#ffd60a")]
    [InlineData("#00ff00")]
    [InlineData("#003366")]
    [InlineData("#ffffff")]
    [InlineData("#000000")]
    [InlineData("#e8590c")]
    public void The_app_wears_a_brand_colour_only_in_readable_forms(string colour)
    {
        // BRD-01 (ADR 0066): every colour the sheet sets reads where it is used (WCAG 2.2 AA, 4.5:1).
        var css = Nabu.Web.Workspaces.BrandStyles.Css(colour);
        string Value(string name, bool dark = false)
        {
            var block = dark ? css[css.IndexOf("html.branded[data-bs-theme=dark]", StringComparison.Ordinal)..] : css;
            var match = System.Text.RegularExpressions.Regex.Match(block, "--" + name + @": (#[0-9a-f]{6});");
            match.Success.Should().BeTrue(name);
            return match.Groups[1].Value;
        }

        var brand = Value("nabu-brand");
        Branding.Contrast(brand, "#ffffff").Should().BeGreaterThanOrEqualTo(4.5, "buttons and controls stand out on the light page");
        Branding.Contrast(Value("nabu-brand-text"), brand).Should().BeGreaterThanOrEqualTo(4.5, "button text reads on the colour");
        Branding.Contrast(Value("nabu-brand-text"), Value("nabu-brand-hover")).Should().BeGreaterThanOrEqualTo(4.5, "and on its hover");
        Branding.Contrast(Value("nabu-brand-link"), "#ffffff").Should().BeGreaterThanOrEqualTo(4.5, "links read on the light page");
        Branding.Contrast(Value("nabu-brand-link", dark: true), Branding.DarkBackground).Should().BeGreaterThanOrEqualTo(4.5, "links read on the dark page");
        Branding.Contrast(Value("nabu-brand-link-hover", dark: true), Branding.DarkBackground).Should().BeGreaterThanOrEqualTo(4.5, "and so do they hovered");
        Nabu.Web.Workspaces.BrandStyles.PathFor(colour.ToUpperInvariant()).Should().Be("/brand/" + colour[1..] + ".css");
    }
}
