using Nabu.Core.Generation;
using Nabu.Core.Guides;

namespace Nabu.UnitTests.Generation;

/// <summary>GEN-02: readable step text from templates, with no AI.</summary>
public sealed class TemplateStepTextGeneratorTests
{
    private readonly TemplateStepTextGenerator _generator = new();

    [Theory]
    [InlineData("button", null, null, "<p>Click the <strong>Save</strong> button</p>", "Click the Save button")]
    [InlineData("a", null, null, "<p>Click the <strong>Reports</strong> link</p>", "Click the Reports link")]
    [InlineData("div", "tab", null, "<p>Click the <strong>Details</strong> tab</p>", "Click the Details tab")]
    [InlineData("input", null, "submit", "<p>Click the <strong>Send</strong> button</p>", "Click the Send button")]
    [InlineData("div", null, null, "<p>Click <strong>Menu</strong></p>", "Click Menu")]
    public void Clicks_name_the_element_and_its_kind(string tag, string? role, string? inputType, string html, string text)
    {
        var label = html.Split("<strong>")[1].Split("</strong>")[0];
        var result = _generator.Generate(new StepDescription
        {
            ActionType = StepActionType.Click,
            Target = new EventTarget { Tag = tag, Role = role, InputType = inputType, Label = label },
        });

        result.Should().Be(new StepText(html, text, NeedsReview: false));
    }

    [Fact]
    public void A_click_on_an_unnamed_element_says_click_here_and_is_flagged_for_review()
    {
        var result = _generator.Generate(new StepDescription
        {
            ActionType = StepActionType.Click,
            Target = new EventTarget { Tag = "div", Label = "  ", Text = "→ ✓" },
        });

        result.Should().Be(new StepText("<p>Click here</p>", "Click here", NeedsReview: true));
    }

    [Fact]
    public void Labels_fall_back_to_text_and_are_collapsed_shortened_and_encoded()
    {
        var result = _generator.Generate(new StepDescription
        {
            ActionType = StepActionType.Click,
            IsDoubleClick = true,
            Target = new EventTarget { Tag = "td", Text = "<b>Q1\n   report</b> " + new string('x', 100) },
        });

        result.Html.Should().StartWith("<p>Double-click <strong>&lt;b&gt;Q1 report&lt;/b&gt; x").And.EndWith("…</strong></p>");
        result.Text.Should().HaveLength("Double-click ".Length + TemplateStepTextGenerator.MaxLabelLength);
        result.NeedsReview.Should().BeFalse();
    }

    [Fact]
    public void Typing_quotes_the_value_and_names_the_field()
    {
        var result = _generator.Generate(new StepDescription
        {
            ActionType = StepActionType.Type,
            Target = new EventTarget { Tag = "input", Label = "Email" },
            Value = "ada@example.com",
        });

        result.Should().Be(new StepText("<p>Type &quot;ada@example.com&quot; into <strong>Email</strong></p>", "Type \"ada@example.com\" into Email", false));
    }

    [Theory]
    [InlineData(false, "<p>Enter your password in <strong>Password</strong></p>")]
    [InlineData(true, "<p>Enter the one-time code in <strong>Password</strong></p>")]
    public void Masked_fields_never_show_a_value(bool oneTimeCode, string html)
    {
        var result = _generator.Generate(new StepDescription
        {
            ActionType = StepActionType.Type,
            Target = new EventTarget { Tag = "input", InputType = "password", Label = "Password" },
            Masked = true,
            IsOneTimeCode = oneTimeCode,
            Value = "should never be used",
        });

        result.Html.Should().Be(html);
        result.Text.Should().NotContain("should never be used");
    }

    [Fact]
    public void Typing_into_an_unnamed_field_or_clearing_one_is_handled()
    {
        _generator.Generate(new StepDescription { ActionType = StepActionType.Type, Target = new EventTarget { Tag = "input" }, Value = "x" })
            .Should().Be(new StepText("<p>Type &quot;x&quot; into the field</p>", "Type \"x\" into the field", true));
        _generator.Generate(new StepDescription { ActionType = StepActionType.Type, Target = new EventTarget { Tag = "input", Label = "Notes" }, Value = string.Empty })
            .Should().Be(new StepText("<p>Clear <strong>Notes</strong></p>", "Clear Notes", false));
    }

    [Fact]
    public void Long_or_multi_line_values_are_shortened_to_one_line()
    {
        var result = _generator.Generate(new StepDescription
        {
            ActionType = StepActionType.Type,
            Target = new EventTarget { Tag = "textarea", Label = "Notes" },
            Value = "line one\nline two " + new string('z', 200),
        });

        result.Text.Should().StartWith("Type \"line one line two zz").And.Contain("…\" into Notes");
    }

    [Fact]
    public void Selecting_an_option_names_the_option_and_the_list()
    {
        _generator.Generate(new StepDescription { ActionType = StepActionType.Select, Target = new EventTarget { Tag = "select", Label = "Category" }, Option = "Travel" })
            .Should().Be(new StepText("<p>Select <strong>Travel</strong> from <strong>Category</strong></p>", "Select Travel from Category", false));
        _generator.Generate(new StepDescription { ActionType = StepActionType.Select, Target = new EventTarget { Tag = "select" }, Option = "Travel" })
            .NeedsReview.Should().BeTrue();
    }

    [Theory]
    [InlineData("checkbox", true, "Check Remember me")]
    [InlineData("checkbox", false, "Uncheck Remember me")]
    [InlineData("radio", true, "Select Remember me")]
    public void Checkbox_and_radio_changes_say_what_happened(string inputType, bool isChecked, string text)
    {
        var result = _generator.Generate(new StepDescription
        {
            ActionType = StepActionType.Click,
            Target = new EventTarget { Tag = "input", InputType = inputType, Label = "Remember me" },
            Checked = isChecked,
        });

        result.Text.Should().Be(text);
    }

    [Fact]
    public void Navigation_links_to_the_page_by_its_title_or_address()
    {
        _generator.Generate(new StepDescription { ActionType = StepActionType.Navigate, Url = "https://app.example.com/expenses?x=1&y=2", PageTitle = "Expenses" })
            .Should().Be(new StepText("<p>Go to <a href=\"https://app.example.com/expenses?x=1&amp;y=2\">Expenses</a></p>", "Go to Expenses", false));
        _generator.Generate(new StepDescription { ActionType = StepActionType.Navigate, Url = "https://app.example.com/expenses/" })
            .Text.Should().Be("Go to app.example.com/expenses");
        _generator.Generate(new StepDescription { ActionType = StepActionType.Navigate, Url = "javascript:alert(1)", PageTitle = "Home" })
            .Html.Should().Be("<p>Go to <strong>Home</strong></p>");
        _generator.Generate(new StepDescription { ActionType = StepActionType.Navigate })
            .NeedsReview.Should().BeTrue();
    }

    [Fact]
    public void L10N_03_every_sentence_is_one_template_and_names_from_the_page_stay_as_recorded()
    {
        var generator = new TemplateStepTextGenerator(new Marked());
        StepDescription[] steps =
        [
            new() { ActionType = StepActionType.Click, Target = new EventTarget { Tag = "button", Label = "Save" } },
            new() { ActionType = StepActionType.Click, Target = new EventTarget { Tag = "div" } },
            new() { ActionType = StepActionType.Click, IsDoubleClick = true, Target = new EventTarget { Tag = "td", Text = "Q1" } },
            new() { ActionType = StepActionType.Click, Target = new EventTarget { Tag = "input", InputType = "checkbox", Label = "Remember me" }, Checked = false },
            new() { ActionType = StepActionType.Type, Target = new EventTarget { Tag = "input", Label = "Email" }, Value = "a@example.com" },
            new() { ActionType = StepActionType.Type, Target = new EventTarget { Tag = "input", Label = "Code" }, Masked = true, IsOneTimeCode = true },
            new() { ActionType = StepActionType.Type, Target = new EventTarget { Tag = "input" } },
            new() { ActionType = StepActionType.Select, Target = new EventTarget { Tag = "select", Label = "Country" }, Option = "Norway" },
            new() { ActionType = StepActionType.Navigate, Url = "https://app.example.com/", PageTitle = "Expenses" },
            new() { ActionType = StepActionType.KeyPress, Keys = new KeyCombination { Key = "Delete", Ctrl = true, Alt = true }, Platform = "windows", Presses = 2 },
            new() { ActionType = StepActionType.KeyPress, Keys = new KeyCombination { Key = "Enter" }, Submits = true },
            new() { ActionType = StepActionType.SwitchTab, PageTitle = "Reports" },
            new() { ActionType = StepActionType.Screenshot },
        ];

        steps.Select(step => generator.Generate(step).Text).Should().Equal(
            "⟦Click the Save button⟧",
            "⟦Click here⟧",
            "⟦Double-click Q1⟧",
            "⟦Uncheck Remember me⟧",
            "⟦Type \"a@example.com\" into Email⟧",
            "⟦Enter the one-time code in Code⟧",
            "⟦Clear the field⟧",
            "⟦Select Norway from Country⟧",
            "⟦Go to Expenses⟧",
            "⟦Press ⟦Ctrl⟧+⟦Alt⟧+⟦Del⟧ 2 times⟧",
            "⟦Press ⟦Enter⟧ to submit⟧",
            "⟦Switch to tab: Reports⟧",
            "⟦Look at the page⟧");
        generator.Generate(steps[0]).Html.Should().Be("<p>⟦Click the <strong>Save</strong> button⟧</p>");
        generator.Generate(steps[8]).Html.Should().Be("<p>⟦Go to <a href=\"https://app.example.com/\">Expenses</a>⟧</p>");
    }

    [Fact]
    public void L10N_03_a_translation_is_encoded_as_text_and_one_with_broken_placeholders_gives_the_English_text()
    {
        var click = new StepDescription { ActionType = StepActionType.Click, Target = new EventTarget { Tag = "div", Label = "<Menu>" } };

        new TemplateStepTextGenerator(new Translated("Click {0}", "Klicken Sie auf {0} & <weiter>")).Generate(click)
            .Should().Be(new StepText("<p>Klicken Sie auf <strong>&lt;Menu&gt;</strong> &amp; &lt;weiter&gt;</p>", "Klicken Sie auf <Menu> & <weiter>", false));
        new TemplateStepTextGenerator(new Translated("Click {0}", "Klicken Sie auf {3}")).Generate(click)
            .Should().Be(new StepText("<p>Click <strong>&lt;Menu&gt;</strong></p>", "Click <Menu>", false));
    }

    /// <summary>A stand-in language: every template comes back marked, so text that did not come from one shows.</summary>
    internal sealed class Marked : ITextTemplates
    {
        public TextTemplate this[string english] => new(english, $"⟦{english}⟧");
    }

    private sealed class Translated(string english, string translation) : ITextTemplates
    {
        public TextTemplate this[string template] => new(template, template == english ? translation : template);
    }
}
