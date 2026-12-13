using Microsoft.Extensions.Localization;
using Nabu.Core.Events;
using Nabu.Core.Privacy;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Privacy;

namespace Nabu.UnitTests.Privacy;

/// <summary>
/// PRV-03, PRV-05 and PRV-07 (ADR 0042, ADR 0043): what Owners and Admins can enter on the redaction page and through
/// the API, and the reasons they are given when it cannot be used.
/// </summary>
public sealed class RedactionChecksTests
{
    private static readonly IStringLocalizer L = new NeutralStringLocalizer();

    [Theory]
    [InlineData(@"EMP-\d{5}")]
    [InlineData(@"(?<![\w-])ORD-[0-9]{6}(?![\w-])")]
    [InlineData(" with spaces ")]
    public void A_pattern_that_compiles_is_kept_exactly_as_typed(string pattern) =>
        RedactionChecks.CheckValue(RedactionRuleKind.Pattern, pattern, L).Should().Be((pattern, (string?)null));

    [Theory]
    [InlineData(@"(EMP-\d{5}", "A ( has no closing ). The problem is near character 10.")]
    [InlineData("EMP)", "A ) has no opening (. The problem is near character 4.")]
    [InlineData("[A-Z", "A [ has no closing ]. The problem is near character 4.")]
    [InlineData("*EMP", "A *, + or ? has nothing before it to repeat. The problem is near character 1.")]
    [InlineData("a**", "Two repeats follow each other, such as a**; put the first in a group, such as (a*)*. The problem is near character 3.")]
    [InlineData(@"EMP\", "The pattern ends with a backslash that escapes nothing. The problem is near character 4.")]
    [InlineData(@"\q", "A backslash comes before a character that has no meaning after one. The problem is near character 2.")]
    [InlineData("[z-a]", "A range such as [z-a] runs backwards. The problem is near character 4.")]
    [InlineData("a{5,2}", "A repeat such as a{5,2} has its minimum above its maximum. The problem is near character 6.")]
    [InlineData("(?z)", "A group starting with (? is not one .NET knows. The problem is near character 3.")]
    [InlineData(@"\k<nope>", "A back-reference names a group the pattern does not have. The problem is near character 8.")]
    [InlineData(@"\p{Nope}", @"A Unicode category such as \p{L} is not one .NET knows. The problem is near character 8.")]
    public void A_pattern_that_does_not_compile_is_refused_with_the_reason(string pattern, string reason) =>
        RedactionChecks.CheckValue(RedactionRuleKind.Pattern, pattern, L).Should().Be(((string?)null, reason));

    [Theory]
    [InlineData(RedactionRuleKind.Pattern, "Enter a pattern of up to 500 characters.")]
    [InlineData(RedactionRuleKind.CssSelector, "Enter a CSS selector of up to 500 characters.")]
    [InlineData(RedactionRuleKind.WindowName, "Enter a window name of up to 500 characters.")]
    [InlineData(RedactionRuleKind.ControlName, "Enter a control name of up to 500 characters.")]
    public void A_value_is_needed_and_has_a_length_limit(RedactionRuleKind kind, string reason)
    {
        RedactionChecks.CheckValue(kind, null, L).Error.Should().Be(reason);
        RedactionChecks.CheckValue(kind, "   ", L).Error.Should().Be(reason);
        RedactionChecks.CheckValue(kind, new string('x', RedactionRule.ValueMaxLength + 1), L).Error.Should().Be(reason);
        RedactionChecks.CheckValue(kind, new string('x', RedactionRule.ValueMaxLength), L).Error.Should().BeNull();
        RedactionChecks.CheckValue(kind, "line\nbreak", L).Error.Should().Be("Remove the line breaks and other control characters.");
    }

    [Theory]
    [InlineData("#account-number", "#account-number")]
    [InlineData("  .card [data-iban]  ", ".card [data-iban]")]
    [InlineData("input[name=\"ssn\"], .secret", "input[name=\"ssn\"], .secret")]
    public void A_css_selector_loses_the_spaces_around_it(string selector, string stored) =>
        RedactionChecks.CheckValue(RedactionRuleKind.CssSelector, selector, L).Should().Be((stored, (string?)null));

    [Theory]
    [InlineData(".secret { display: none }")]
    [InlineData("div > .iban")]
    [InlineData("<script>")]
    [InlineData("}")]
    public void A_css_selector_cannot_hold_braces_or_angle_brackets(string selector) =>
        RedactionChecks.CheckValue(RedactionRuleKind.CssSelector, selector, L).Should().Be(((string?)null, "A CSS selector cannot contain { } < >."));

    [Fact]
    public void A_window_name_is_plain_text()
    {
        RedactionChecks.CheckValue(RedactionRuleKind.WindowName, "  Payroll – Employees (*)  ", L).Should().Be(("Payroll – Employees (*)", (string?)null), "brackets mean nothing in a window name");
        RedactionChecks.CheckValue(RedactionRuleKind.WindowName, "Payroll\tEmployees", L).Error.Should().Be("Remove the line breaks and other control characters.");
    }

    [Fact]
    public void A_rule_needs_a_name_of_its_own()
    {
        RedactionChecks.CleanName("  Employee \t numbers ").Should().Be("Employee numbers");
        RedactionChecks.CleanName(new string('n', RedactionRule.NameMaxLength)).Should().HaveLength(RedactionRule.NameMaxLength);
        RedactionChecks.CleanName(new string('n', RedactionRule.NameMaxLength + 1)).Should().BeNull();
        RedactionChecks.CleanName("   ").Should().BeNull();
        RedactionChecks.CleanName("Bell\u0007").Should().BeNull();

        var check = RedactionChecks.CheckRule(RedactionRuleKind.Pattern, " ", "(", L);
        check.Errors.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["name"] = "Enter a name of up to 100 characters.",
            ["value"] = "A ( has no closing ). The problem is near character 1.",
        });
        RedactionChecks.CheckRule(RedactionRuleKind.Pattern, " Order  numbers ", @"ORD-\d{6}", L)
            .Should().BeEquivalentTo(new RuleCheck("Order numbers", @"ORD-\d{6}", new Dictionary<string, string>()));
    }

    [Theory]
    [InlineData("Pattern", true, RedactionRuleKind.Pattern)]
    [InlineData("cssselector", true, RedactionRuleKind.CssSelector)]
    [InlineData(" WindowName ", true, RedactionRuleKind.WindowName)]
    [InlineData("controlname", true, RedactionRuleKind.ControlName)]
    [InlineData("1", false, RedactionRuleKind.Pattern)]
    [InlineData("-1", false, RedactionRuleKind.Pattern)]
    [InlineData("Pattern,CssSelector", false, RedactionRuleKind.Pattern)]
    [InlineData("Regex", false, RedactionRuleKind.Pattern)]
    [InlineData("", false, RedactionRuleKind.Pattern)]
    [InlineData(null, false, RedactionRuleKind.Pattern)]
    public void Rule_kinds_are_named_never_numbered(string? value, bool known, RedactionRuleKind kind)
    {
        RedactionChecks.TryParseKind(value, out var parsed).Should().Be(known);
        if (known)
        {
            parsed.Should().Be(kind);
        }
    }

    [Fact]
    public void Policies_review_days_and_national_id_formats_are_checked()
    {
        RedactionChecks.TryParsePolicy("keepnone", out var policy).Should().BeTrue();
        policy.Should().Be(OriginalsPolicy.KeepNone);
        RedactionChecks.TryParsePolicy("KeepForAdmins", out policy).Should().BeTrue();
        policy.Should().Be(OriginalsPolicy.KeepForAdmins);
        RedactionChecks.TryParsePolicy("0", out _).Should().BeFalse();
        RedactionChecks.TryParsePolicy("DeleteEverything", out _).Should().BeFalse();

        RedactionChecks.IsReviewDays(0).Should().BeFalse();
        RedactionChecks.IsReviewDays(1).Should().BeTrue();
        RedactionChecks.IsReviewDays(Workspace.MaxRedactionReviewDays).Should().BeTrue();
        RedactionChecks.IsReviewDays(Workspace.MaxRedactionReviewDays + 1).Should().BeFalse();

        RedactionChecks.NormalizeFormats(["ES-DNI", "us-ssn", "us-ssn", " nl-bsn "], out var unknown).Should().Equal("us-ssn", "es-dni", "nl-bsn");
        unknown.Should().BeNull();
        RedactionChecks.NormalizeFormats(["us-ssn", "fr-insee"], out unknown).Should().Equal("us-ssn");
        unknown.Should().Be("fr-insee");
        RedactionChecks.NormalizeFormats([], out unknown).Should().BeEmpty();
        unknown.Should().BeNull();
    }

    [Fact]
    public void A_settings_change_is_audited_with_what_changed_and_how_many_originals_went()
    {
        var detectors = new Dictionary<string, string> { ["phones"] = "off", ["nationalIdFormats"] = "us-ssn nl-bsn" };

        var stopped = new RedactionSettingsChanged("KeepForAdmins", "KeepNone", 7, 14, detectors, 12);
        stopped.AuditDetails.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["phones"] = "off",
            ["nationalIdFormats"] = "us-ssn nl-bsn",
            ["previousOriginalsPolicy"] = "KeepForAdmins",
            ["originalsPolicy"] = "KeepNone",
            ["previousReviewDays"] = "7",
            ["reviewDays"] = "14",
            ["originalsDeleted"] = "12",
        });

        new RedactionSettingsChanged("KeepForAdmins", "KeepForAdmins", 7, 7, detectors, 0).AuditDetails.Should().NotContainKey("originalsDeleted");
        new RedactionSettingsChanged("KeepNone", "KeepForAdmins", 7, 7, detectors, 0).AuditDetails.Should().NotContainKey("originalsDeleted");
        new RedactionSettingsChanged("KeepForAdmins", "KeepNone", 7, 7, detectors, 0).AuditDetails["originalsDeleted"].Should().Be("0", "it is clear that none were kept");
    }

    [Fact]
    public void Rule_events_name_the_rule_and_its_kind_but_never_its_pattern()
    {
        var rule = Guid.NewGuid();

        var changed = new RedactionRuleChanged(rule, "Employee numbers", "Pattern", ["name", "value"], "on");

        changed.AuditTarget.Should().Be(new AuditTarget("RedactionRule", rule, "Employee numbers"));
        changed.AuditDetails.Should().BeEquivalentTo(new Dictionary<string, string> { ["kind"] = "Pattern", ["fields"] = "name value", ["enabled"] = "on" });
        new RedactionRuleCreated(rule, "Accounts", "CssSelector", "off").AuditDetails.Should().BeEquivalentTo(new Dictionary<string, string> { ["kind"] = "CssSelector", ["enabled"] = "off" });
        new RedactionRuleDeleted(rule, "Accounts", "WindowName").AuditDetails.Should().BeEquivalentTo(new Dictionary<string, string> { ["kind"] = "WindowName" });
    }
}
