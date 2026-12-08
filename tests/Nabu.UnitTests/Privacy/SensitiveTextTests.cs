using System.Diagnostics;
using System.Text.RegularExpressions;
using Nabu.Core.Guides;
using Nabu.Core.Privacy;

namespace Nabu.UnitTests.Privacy;

/// <summary>PRV-03, PRV-05 and PRV-06 (ADR 0042): the detectors of sensitive text, and where their matches are in a screenshot.</summary>
public sealed class SensitiveTextTests
{
    [Theory]
    [InlineData("Write to anna.smith+nabu@example.co.uk today", "anna.smith+nabu@example.co.uk", RedactionKind.Email)]
    [InlineData("Call +1 (555) 123-4567 now", "+1 (555) 123-4567", RedactionKind.Phone)]
    [InlineData("Tel: +44 20 7946 0958", "+44 20 7946 0958", RedactionKind.Phone)]
    [InlineData("Bureau 01.23.45.67.89", "01.23.45.67.89", RedactionKind.Phone)]
    [InlineData("Card 4111 1111 1111 1111 exp 12/29", "4111 1111 1111 1111", RedactionKind.CardNumber)]
    [InlineData("IBAN GB82 WEST 1234 5698 7654 32.", "GB82 WEST 1234 5698 7654 32", RedactionKind.Iban)]
    [InlineData("SSN 123-45-6789", "123-45-6789", RedactionKind.NationalId)]
    [InlineData("NI number AB 12 34 56 C", "AB 12 34 56 C", RedactionKind.NationalId)]
    [InlineData("DNI 12345678Z", "12345678Z", RedactionKind.NationalId)]
    [InlineData("key AKIAIOSFODNN7EXAMPLE", "AKIAIOSFODNN7EXAMPLE", RedactionKind.ApiKey)]
    [InlineData("token ghp_aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5", "ghp_aB3dE5fG7hJ9kL1mN3pQ5rS7tU9vW1xY3zA5", RedactionKind.ApiKey)]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U", RedactionKind.ApiKey)]
    [InlineData("secret: Zq3XvB9kLm2Rt7Yw4Pn8Hs6Jd1Gf5Ka0", "Zq3XvB9kLm2Rt7Yw4Pn8Hs6Jd1Gf5Ka0", RedactionKind.ApiKey)]
    public void Finds_sensitive_text(string text, string expected, RedactionKind kind)
    {
        var match = SensitiveText.Find(text).Should().ContainSingle().Subject;
        text.Substring(match.Start, match.Length).Should().Be(expected);
        match.Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData("Updated 2026-12-07 10:00 by Kim")]
    [InlineData("Server 192.168.100.200 is up")]
    [InlineData("Windows 10.0.19045.3803")]
    [InlineData("Order 12345 shipped, total 1,234,567")]
    [InlineData("Card 4111 1111 1111 1112")]
    [InlineData("DNI 12345678A, BSN 111222334")]
    [InlineData("Id 0f8fad5b-d9cb-469f-a165-70867728950e, VeryLongIdentifierWithoutAnyDigitsInIt")]
    [InlineData("Customer reference 111222333")]
    public void Leaves_ordinary_text_alone(string text) => SensitiveText.Find(text).Should().BeEmpty();

    [Fact]
    public void An_id_number_with_a_wrong_check_is_not_an_id()
    {
        SensitiveText.Find("SSN 000-12-3456").Should().NotContain(m => m.Kind == RedactionKind.NationalId, "no SSN starts with 000");
        SensitiveText.Find("IBAN GB82 WEST 1234 5698 7654 33").Should().NotContain(m => m.Kind == RedactionKind.Iban);
    }

    [Fact]
    public void Nine_digit_national_ids_are_found_only_when_the_workspace_asks()
    {
        SensitiveText.Find("BSN 111222333", new DetectionOptions { NationalIdFormats = ["nl-bsn"] }).Should().ContainSingle()
            .Which.Detail.Should().Be("nl-bsn");
        SensitiveText.Find("SIN 046 454 286", new DetectionOptions { NationalIdFormats = ["ca-sin"] }).Should().ContainSingle();
        NationalIds.DefaultFormats.Should().Equal("us-ssn", "uk-nino", "es-dni");
    }

    [Fact]
    public void Custom_patterns_are_found_and_a_slow_one_finds_nothing_in_time()
    {
        var rule = Guid.NewGuid();
        var options = new DetectionOptions { CustomPatterns = [new CustomPattern(rule, @"EMP-\d{5}")] };
        SensitiveText.Find("Badge emp-12345 issued", options).Should().ContainSingle()
            .Which.Should().Be(new TextMatch(6, 9, RedactionKind.Custom, rule.ToString("D")));

        SensitiveText.TryCompile("([unclosed", out _).Should().BeFalse();
        var slow = new DetectionOptions { CustomPatterns = [new CustomPattern(rule, "(a+)+$")], Emails = false, Phones = false, ApiKeys = false };
        var timer = Stopwatch.StartNew();
        SensitiveText.Find(new string('a', 40) + "!", slow).Should().BeEmpty();
        timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "every pattern has a time limit");
    }

    [Fact]
    public void A_pattern_that_does_not_compile_says_why_and_where()
    {
        SensitiveText.TryCompile(@"(EMP-\d{5}", out var regex, out var error).Should().BeFalse();
        regex.Should().BeNull();
        error!.Error.Should().Be(RegexParseError.InsufficientClosingParentheses);
        error.Offset.Should().Be(10, "the parser stops at the end, still looking for the )");

        SensitiveText.TryCompile(@"EMP-\d{5}", out regex, out error).Should().BeTrue();
        error.Should().BeNull();
        regex!.IsMatch("Badge emp-12345").Should().BeTrue("patterns ignore case");
        regex.MatchTimeout.Should().Be(SensitiveText.PatternTimeout);

        SensitiveText.TryCompile("   ", out _, out error).Should().BeFalse();
        error.Should().BeNull("an empty pattern is not a parser error");
        SensitiveText.TryCompile(new string('a', RedactionRule.ValueMaxLength + 1), out _, out _).Should().BeFalse();
    }

    [Fact]
    public void A_detector_that_runs_out_of_time_is_reported_once_and_finds_nothing()
    {
        var rule = Guid.NewGuid();
        var options = new DetectionOptions { CustomPatterns = [new CustomPattern(rule, "(a+)+$"), new CustomPattern(Guid.NewGuid(), "a{3}!")] };
        var timeouts = new List<DetectorTimeout>();

        var found = SensitiveText.Find(new string('a', 40) + "!", options, timeouts);

        found.Should().ContainSingle("the other pattern still works").Which.Kind.Should().Be(RedactionKind.Custom);
        timeouts.Should().Equal(new DetectorTimeout(RedactionKind.Custom, rule.ToString("D")));
        SensitiveText.Find("Nothing slow here", options, timeouts).Should().BeEmpty();
        timeouts.Should().ContainSingle();
    }

    [Fact]
    public void Matches_are_masked_where_they_were_found()
    {
        const string text = "Mail anna@example.com or bob@example.com today";

        SensitiveText.MaskMatches(text, SensitiveText.Find(text)).Should().Be("Mail •••••• or •••••• today").And.Be(SensitiveText.MaskText(text));
        SensitiveText.MaskMatches(text, []).Should().BeSameAs(text);
    }

    [Fact]
    public void A_specific_detector_wins_over_a_general_one_and_text_is_masked()
    {
        SensitiveText.Find("SSN 123-45-6789").Single().Kind.Should().Be(RedactionKind.NationalId, "not a phone number");
        SensitiveText.MaskText("Email anna@example.com, call +1 555 123 4567.").Should().Be("Email ••••••, call ••••••.");
        SensitiveText.MaskText("Nothing to hide").Should().Be("Nothing to hide");
        SensitiveText.Find("anna@example.com", new DetectionOptions { Emails = false }).Should().BeEmpty();
    }

    [Fact]
    public void Matches_cover_every_word_they_touch_with_a_margin()
    {
        OcrWord Word(string text, int x) => new(text, new ImageRect(x, 100, text.Length * 10, 20), 90);
        var line = new OcrLine([Word("Phone:", 10), Word("+44", 80), Word("20", 120), Word("7946", 150), Word("0958", 200), Word("today", 260)]);

        var region = OcrLayout.Detect([line], DetectionOptions.Default, 1000, 500).Should().ContainSingle().Subject;
        region.Kind.Should().Be(RedactionKind.Phone);
        region.Box.Should().Be(new ImageRect(80 - OcrLayout.Margin, 100 - OcrLayout.Margin, 240 - 80 + (2 * OcrLayout.Margin), 20 + (2 * OcrLayout.Margin)));

        var edge = new OcrLine([new OcrWord("anna@example.com", new ImageRect(0, 0, 160, 18), 95)]);
        OcrLayout.Detect([edge], DetectionOptions.Default, 1000, 500).Single().Box.Should().Be(new ImageRect(0, 0, 164, 22), "boxes stay inside the image");
    }
}
