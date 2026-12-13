using Nabu.Core.Generation;
using Nabu.Core.Guides;

namespace Nabu.UnitTests.Generation;

/// <summary>GEN-01, GEN-03, GEN-04 and GEN-06: from raw events to steps, a title and section headings.</summary>
public sealed class GuidePlannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime RecordedUtc = new(2026, 12, 6, 9, 5, 0, DateTimeKind.Utc);
    private readonly GuidePlanner _planner = new(new TemplateStepTextGenerator());
    private int _sequence;

    [Fact]
    public void Each_event_becomes_a_step_in_order_with_template_text()
    {
        var plan = Plan(
            Navigate(0, "https://expenses.example.com/", "Expenses"),
            Click(2, Button("New claim", "#new")),
            Select(5, Field("select", "Category", "#cat"), "Travel"),
            Click(8, Button("Submit claim", "#submit")));

        plan.Steps.Select(s => s.Text.Text).Should().Equal(
            "Go to Expenses",
            "Click the New claim button",
            "Select Travel from Category",
            "Click the Submit claim button");
        plan.Steps.Select(s => s.ActionType).Should().Equal(StepActionType.Navigate, StepActionType.Click, StepActionType.Select, StepActionType.Click);
        plan.SourceDomain.Should().Be("expenses.example.com");
    }

    [Fact]
    public void A_double_click_is_one_step()
    {
        var cell = Button("Q1 report", "#q1") with { Tag = "td", Role = null };
        var plan = Plan(Click(0, cell), Click(0.2, cell), DoubleClick(0.25, cell));

        plan.Steps.Should().ContainSingle().Which.Text.Text.Should().Be("Double-click Q1 report");
    }

    [Fact]
    public void Two_clicks_on_the_same_element_far_apart_are_two_steps()
    {
        var plan = Plan(Click(0, Button("Refresh", "#r")), Click(3, Button("Refresh", "#r")));

        plan.Steps.Should().HaveCount(2);
    }

    [Fact]
    public void Clicking_into_a_field_then_typing_is_one_type_step_with_the_typing_screenshot()
    {
        var email = Field("input", "Email", "#email");
        var plan = Plan(Click(0, email, Image("click")), Input(2, email, "a@ex.com", image: Image("first")), Input(4, email, "ada@example.com", image: Image("typed")));

        var step = plan.Steps.Should().ContainSingle().Subject;
        step.ActionType.Should().Be(StepActionType.Type);
        step.Text.Text.Should().Be("Type \"ada@example.com\" into Email");
        step.TypedValue.Should().Be("ada@example.com");
        step.Image!.BlobKey.Should().Be("typed");
    }

    [Fact]
    public void A_click_on_a_button_followed_by_input_elsewhere_stays_two_steps()
    {
        var plan = Plan(Click(0, Button("Edit", "#edit")), Input(1, Field("input", "Name", "#name"), "Ada"));

        plan.Steps.Select(s => s.ActionType).Should().Equal(StepActionType.Click, StepActionType.Type);
    }

    [Fact]
    public void A_masked_field_becomes_a_password_step_without_its_value()
    {
        var password = Field("input", "Password", "#pw") with { InputType = "password" };
        var plan = Plan(Click(0, password), Input(1, password, value: null, masked: true));

        var step = plan.Steps.Should().ContainSingle().Subject;
        step.Text.Text.Should().Be("Enter your password in Password");
        step.TypedValue.Should().BeNull();
    }

    [Fact]
    public void A_click_that_opens_a_list_and_the_choice_made_are_one_step()
    {
        var list = Field("select", "Country", "#country");
        var plan = Plan(Click(0, list, Image("open")), Select(1, list, "Wales"));

        var step = plan.Steps.Should().ContainSingle().Subject;
        step.Text.Text.Should().Be("Select Wales from Country");
        step.Image!.BlobKey.Should().Be("open", "the click's screenshot is kept when the change had none");
    }

    [Fact]
    public void Clicking_a_checkbox_is_one_step_saying_what_changed()
    {
        var box = Field("input", "Remember me", "#remember") with { InputType = "checkbox" };
        var plan = Plan(Click(0, box), Check(0.1, box, isChecked: true));

        plan.Steps.Should().ContainSingle().Which.Text.Text.Should().Be("Check Remember me");
    }

    [Fact]
    public void Clicks_on_the_page_background_or_on_invisible_elements_are_dropped()
    {
        var plan = Plan(
            Click(0, new EventTarget { Tag = "body", BoundingBox = new CssRect(0, 0, 1280, 720) }),
            Click(1, new EventTarget { Tag = "html" }),
            Click(2, Button("Hidden", "#hidden") with { BoundingBox = new CssRect(5, 5, 0, 0) }),
            Click(3, Button("Save", "#save")));

        plan.Steps.Should().ContainSingle().Which.Text.Text.Should().Be("Click the Save button");
    }

    [Fact]
    public void A_navigation_caused_by_a_click_is_part_of_the_click()
    {
        var plan = Plan(
            Navigate(0, "https://app.example.com/", "Home"),
            Click(1, Button("Reports", "#reports") with { Tag = "a", Role = null }),
            Navigate(2, "https://app.example.com/reports", "Reports"),
            Navigate(3, "https://app.example.com/reports/", "Reports"),
            Navigate(60, "https://other.example.com/", "Other"));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Go to Home", "Click the Reports link", "Go to Other");
    }

    [Fact]
    public void The_highlight_is_the_target_box_in_screenshot_pixels()
    {
        var target = Button("Save", "#save") with { BoundingBox = new CssRect(100, 50, 80, 30) };
        var events = new[]
        {
            new PlannerEvent(Event(RecordedEventType.Click, 0, target) with { Viewport = new CssSize(1280, 720), DevicePixelRatio = 2 }, new EventImage("k", 2560, 1440)),
        };

        var step = _planner.Plan(events, RecordedUtc).Steps.Single();

        step.Highlight.Should().Be(new ImageRect(200, 100, 160, 60));
    }

    [Fact]
    public void The_highlight_uses_the_pixel_ratio_without_a_viewport_and_stays_inside_the_image()
    {
        var source = Event(RecordedEventType.Click, 0, Button("Edge", "#e")) with { DevicePixelRatio = 1.5, Viewport = null };

        GuidePlanner.Highlight(new CssRect(10, 10, 20, 20), source, new EventImage("k", 100, 100)).Should().Be(new ImageRect(15, 15, 30, 30));
        GuidePlanner.Highlight(new CssRect(60, 60, 40, 40), source, new EventImage("k", 100, 100)).Should().Be(new ImageRect(90, 90, 10, 10));
        GuidePlanner.Highlight(new CssRect(0, 0, 0, 10), source, new EventImage("k", 100, 100)).Should().BeNull();
    }

    [Fact]
    public void Navigation_steps_have_no_highlight()
    {
        var plan = Plan(Navigate(0, "https://app.example.com/", "Home", Image("page")));

        plan.Steps.Single().Highlight.Should().BeNull();
        plan.Steps.Single().Image!.BlobKey.Should().Be("page");
    }

    [Theory]
    [InlineData("Submit expense", "How to submit expense in Example")]
    [InlineData("Export PDF", "How to export PDF in Example")]
    [InlineData("New invoice", "How to create a new invoice in Example")]
    public void The_title_comes_from_the_last_meaningful_action(string label, string title)
    {
        var plan = Plan(
            Navigate(0, "https://expenses.example.com/", "Expenses"),
            Click(1, Button(label, "#action")),
            Click(2, Button("OK", "#ok")),
            Click(3, Button("Close", "#close")));

        plan.Title.Should().Be(title);
    }

    [Fact]
    public void A_link_or_tab_title_says_open()
    {
        var plan = Plan(Navigate(0, "https://www.contoso.co.uk/", "Home"), Click(1, Button("Holiday calendar", "#cal") with { Tag = "a", Role = null }));

        plan.Title.Should().Be("How to open Holiday calendar in Contoso");
    }

    [Fact]
    public void L10N_03_the_title_is_one_template_in_the_recorders_language()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        var templates = new TemplateStepTextGeneratorTests.Marked();
        var planner = new GuidePlanner(new TemplateStepTextGenerator(templates), templates);
        var events = new[] { Navigate(0, "https://expenses.example.com/", "Expenses"), Click(1, Button("Submit expense", "#action")) };

        planner.Plan(events, RecordedUtc).Title.Should().Be("⟦How to submit expense in Example⟧");
        planner.Plan([events[0], Click(1, Button("New invoice", "#new"))], RecordedUtc)
            .Title.Should().Be("⟦How to create a new invoice in Example⟧");
        planner.Plan([events[0]], RecordedUtc).Title.Should().Be("⟦Guide for expenses.example.com — 6 Dec 2026⟧");
        planner.Plan([events[0]], RecordedUtc).Steps.Single().Text.Text.Should().Be("⟦Go to Expenses⟧");
    }

    [Fact]
    public void Without_a_meaningful_action_the_title_is_the_domain_and_date()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        var plan = Plan(Navigate(0, "https://intranet.example.org/home", "Home"), Click(1, Button("OK", "#ok")), Input(2, Field("input", "Search", "#q"), "leave"));

        plan.Title.Should().Be("Guide for intranet.example.org — 6 Dec 2026");
    }

    [Theory]
    [InlineData("en-GB", null, "6 Dec 2026")]
    [InlineData("en-US", "America/Los_Angeles", "Dec 6, 2026")]
    [InlineData("en-US", "Pacific/Honolulu", "Dec 5, 2026")]
    [InlineData("de-DE", "Pacific/Honolulu", "5. Dez. 2026")]
    public void L10N06_the_date_in_a_title_is_the_recorders_day_in_their_culture_ADR_0080(string culture, string? timeZone, string date)
    {
        using var scope = Nabu.Infrastructure.Localization.CultureScope.For(culture);
        var events = new[] { Navigate(0, "https://intranet.example.org/home", "Home"), Click(1, Button("OK", "#ok")) };

        _planner.Plan(events, RecordedUtc, timeZone).Title.Should().Be("Guide for intranet.example.org — " + date);
    }

    [Theory]
    [InlineData("expenses.example.com", "Example")]
    [InlineData("www.contoso.co.uk", "Contoso")]
    [InlineData("portal.service.gov.uk", "Service")]
    [InlineData("example.com", "Example")]
    [InlineData("localhost", "localhost")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    [InlineData(null, null)]
    public void Site_names_come_from_the_registrable_domain(string? host, string? name) =>
        GuidePlanner.SiteName(host).Should().Be(name);

    [Fact]
    public void A_recording_with_only_noise_has_no_steps()
    {
        using var culture = Nabu.Infrastructure.Localization.CultureScope.For("en-GB");
        var plan = Plan(Click(0, new EventTarget { Tag = "body" }));

        plan.Steps.Should().BeEmpty();
        plan.Title.Should().Be("Guide for expenses.example.com — 6 Dec 2026");
    }

    [Fact]
    public void At_most_the_guide_step_limit_is_planned()
    {
        var events = Enumerable.Range(0, Guide.MaxSteps + 20).Select(i => Click(i * 2, Button($"Item {i}", $"#i{i}"))).ToArray();

        Plan(events).Steps.Should().HaveCount(Guide.MaxSteps);
    }

    [Fact]
    public void A_recording_that_moves_between_pages_gets_a_section_per_page_titled_after_the_page()
    {
        const string Claims = "https://expenses.example.com/claims";
        const string NewClaim = "https://expenses.example.com/claims/new";
        var plan = Plan(
            Navigate(0, Claims, "Claims"),
            Click(1, Button("New claim", "#new")),
            On(Click(20, Field("input", "Amount", "#amount")), NewClaim, "New claim · Expenses"),
            On(Input(21, Field("input", "Amount", "#amount"), "42.50"), NewClaim, "New claim · Expenses"),
            On(Click(22, Button("Submit claim", "#submit")), NewClaim, "New claim · Expenses"));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Go to Claims", "Click the New claim button", "Type \"42.50\" into Amount", "Click the Submit claim button");
        plan.Sections.Should().Equal(new PlannedSection(0, "Claims"), new PlannedSection(2, "New claim · Expenses"));
    }

    [Fact]
    public void A_recording_of_one_page_has_no_sections()
    {
        var plan = Plan(Navigate(0, "https://expenses.example.com/claims", "Claims"), Click(1, Button("New claim", "#new")), Click(5, Button("Save", "#save")));

        plan.Sections.Should().BeEmpty();
    }

    [Fact]
    public void Groups_of_consecutive_steps_on_one_page_become_sections()
    {
        GuidePlanner.Sections([.. Page("https://a.example.com/x", "Alpha", 3), .. Page("https://a.example.com/y", "Beta", 2), .. Page("https://a.example.com/x", "Alpha", 2)])
            .Should().Equal(new PlannedSection(0, "Alpha"), new PlannedSection(3, "Beta"), new PlannedSection(5, "Alpha"));
    }

    [Fact]
    public void The_query_the_fragment_and_a_final_slash_do_not_make_another_page()
    {
        GuidePlanner.Sections([StepOn("https://a.example.com/x?tab=1", "Alpha"), StepOn("https://a.example.com/x/#top", "Alpha"), StepOn("https://A.example.com/x?tab=2", "Alpha (2)")])
            .Should().BeEmpty();
    }

    [Fact]
    public void A_lone_step_joins_the_page_after_it_and_a_lone_last_step_the_page_before_it()
    {
        // The click on B is how the recording got to C; the last click on D is the end of C's work.
        GuidePlanner.Sections([.. Page("https://a.example.com/a", "A", 2), StepOn("https://a.example.com/b", "B"), .. Page("https://a.example.com/c", "C", 2), StepOn("https://a.example.com/d", "D")])
            .Should().Equal(new PlannedSection(0, "A"), new PlannedSection(2, "C"));

        // A lone first step joins the page after it too.
        GuidePlanner.Sections([StepOn("https://a.example.com/a", "A"), .. Page("https://a.example.com/b", "B", 2), .. Page("https://a.example.com/c", "C", 2)])
            .Should().Equal(new PlannedSection(0, "B"), new PlannedSection(3, "C"));
    }

    [Fact]
    public void Neighbouring_pages_with_the_same_title_are_one_section()
    {
        // A single-page app: the address changes, the title does not (case is ignored).
        GuidePlanner.Sections([.. Page("https://app.example.com/list", "Expenses", 2), StepOn("https://app.example.com/list/new", "expenses"), .. Page("https://app.example.com/list/new/2", "Expenses", 2)])
            .Should().BeEmpty();

        // The lone step on a page with the title of the page before it stays with that page.
        GuidePlanner.Sections([.. Page("https://a.example.com/a", "A", 2), StepOn("https://a.example.com/a2", "A"), .. Page("https://a.example.com/b", "B", 2)])
            .Should().Equal(new PlannedSection(0, "A"), new PlannedSection(3, "B"));
    }

    [Fact]
    public void Pages_without_a_title_are_named_after_their_site_and_pages_without_either_join_a_neighbour()
    {
        GuidePlanner.Sections([.. Page("https://mail.example.com/inbox", null, 2), .. Page("https://www.contoso.co.uk/", "  ", 2)])
            .Should().Equal(new PlannedSection(0, "Example"), new PlannedSection(2, "Contoso"));
        GuidePlanner.Sections([.. Page("file:///C:/forms/a.html", null, 2), .. Page("https://a.example.com/b", "B", 2)])
            .Should().BeEmpty("the local file has no name to show");
    }

    [Fact]
    public void Steps_without_an_address_stay_with_the_page_before_them()
    {
        GuidePlanner.Sections([StepOn("https://a.example.com/a", "A"), StepOn(null, null), .. Page("https://a.example.com/b", "B", 2)])
            .Should().Equal(new PlannedSection(0, "A"), new PlannedSection(2, "B"));
    }

    [Fact]
    public void Section_titles_are_page_titles_with_their_whitespace_tidied_and_cut_to_length()
    {
        var longTitle = new string('x', Step.SectionTitleMaxLength + 50);
        GuidePlanner.Sections([.. Page("https://a.example.com/a", "  Claims \n\t— Expenses ", 2), .. Page("https://a.example.com/b", longTitle, 2)])
            .Select(s => s.Title).Should().Equal("Claims — Expenses", longTitle[..Step.SectionTitleMaxLength]);
    }

    [Fact]
    public void Sections_are_left_out_when_they_would_not_fit_in_a_full_guide()
    {
        var half = (Guide.MaxSteps / 2) - 1;
        GuidePlanner.Sections([.. Page("https://a.example.com/a", "A", half), .. Page("https://a.example.com/b", "B", half)]).Should().HaveCount(2);
        GuidePlanner.Sections([.. Page("https://a.example.com/a", "A", half + 1), .. Page("https://a.example.com/b", "B", half)]).Should().BeEmpty();
    }

    [Fact]
    public void Steps_are_numbered_straight_through_sections()
    {
        StepNumbers.Of([StepKind.Section, StepKind.Step, StepKind.Step, StepKind.Section, StepKind.Step]).Should().Equal(null, 1, 2, null, 3);
        StepNumbers.Of([StepKind.Step, (StepKind)2, StepKind.Step]).Should().Equal([1, null, 2], "a kind added later (EDT-07 callouts) is not numbered");
    }

    [Fact]
    public void The_target_is_kept_as_json_for_later_regeneration()
    {
        var plan = Plan(Click(0, Button("Save", "#save")));

        plan.Steps.Single().TargetJson.Should().Contain("\"selector\":\"#save\"").And.Contain("\"label\":\"Save\"").And.NotContain("autocomplete");
    }

    [Fact]
    public void A_keyboard_shortcut_is_a_step_with_a_screenshot_highlighting_the_focused_element()
    {
        var notes = Field("textarea", "Notes", "#notes");
        var plan = Plan(
            Input(0, notes, "Breakfast"),
            Press(1, Keys("S", ctrl: true), notes, Image("save")),
            Press(4, Keys("K", ctrl: true, shift: true), Page(), Image("palette")));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Type \"Breakfast\" into Notes", "Press Ctrl+S", "Press Ctrl+Shift+K");
        plan.Steps.Select(s => s.ActionType).Should().Equal(StepActionType.Type, StepActionType.KeyPress, StepActionType.KeyPress);
        plan.Steps[1].Text.Html.Should().Be("<p>Press <strong>Ctrl+S</strong></p>");
        plan.Steps[1].Highlight.Should().Be(new ImageRect(10, 60, 200, 30), "the shortcut was pressed in the notes");
        plan.Steps[2].Highlight.Should().BeNull("a key pressed on the page itself points at nothing");
        plan.Steps[2].Image!.BlobKey.Should().Be("palette");
    }

    [Theory]
    [InlineData("mac", "Press Cmd+S")]
    [InlineData("windows", "Press Win+S")]
    [InlineData(null, "Press Meta+S")]
    public void The_command_key_is_named_as_on_the_recording_computer(string? platform, string text)
    {
        var plan = Plan(Press(0, Keys("S", meta: true), Page()) with { Event = Press(0, Keys("S", meta: true), Page()).Event with { Platform = platform } });

        plan.Steps.Should().ContainSingle().Which.Text.Text.Should().Be(text);
    }

    [Fact]
    public void Named_keys_read_as_people_write_them()
    {
        TemplateStepTextGenerator.KeyName(Keys("ArrowLeft", alt: true), "windows").Should().Be("Alt+Left");
        TemplateStepTextGenerator.KeyName(Keys("ArrowLeft", alt: true), "mac").Should().Be("Option+Left");
        TemplateStepTextGenerator.KeyName(Keys("Escape"), null).Should().Be("Esc");
        TemplateStepTextGenerator.KeyName(Keys("PageDown", ctrl: true), null).Should().Be("Ctrl+Page Down");
        TemplateStepTextGenerator.KeyName(Keys("S", ctrl: true, alt: true, shift: true, meta: true), "mac").Should().Be("Ctrl+Option+Shift+Cmd+S");
        TemplateStepTextGenerator.KeyName(Keys("Delete", ctrl: true, alt: true), "windows").Should().Be("Ctrl+Alt+Del", "not \"Delete\", which a translator would take for the button");
        TemplateStepTextGenerator.KeyName(Keys("Insert", shift: true), null).Should().Be("Shift+Ins");
        TemplateStepTextGenerator.KeyName(Keys("F5"), null).Should().Be("F5");
    }

    [Fact]
    public void Enter_escape_and_tab_in_a_text_field_are_part_of_the_typing_but_count_elsewhere()
    {
        var search = Field("input", "Search", "#q");
        var plan = Plan(
            Input(0, search, "invoices"),
            Press(0.1, Keys("Enter"), search),
            Press(0.2, Keys("Escape"), search),
            Press(0.3, Keys("Tab"), search),
            Press(5, Keys("Enter", ctrl: true), search),
            Press(9, Keys("Escape"), Button("Close dialog", "#dialog") with { Tag = "div", Role = "dialog" }));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Type \"invoices\" into Search", "Press Ctrl+Enter", "Press Esc");
    }

    [Fact]
    public void Enter_that_submits_a_form_from_a_text_field_is_a_step_after_the_typing()
    {
        // CAP-26: the page it loads is part of the key press, like a click's.
        var search = Field("input", "Search", "#q");
        var plan = Plan(
            Input(0, search, "invoices"),
            new PlannerEvent(Event(RecordedEventType.KeyPress, 0.1, search) with { Keys = Keys("Enter"), Submits = true }, Image("enter")),
            Navigate(0.8, "https://expenses.example.com/search?q=invoices", "Search results"),
            new PlannerEvent(Event(RecordedEventType.KeyPress, 2, search) with { Keys = Keys("Enter"), Submits = true }, null));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Type \"invoices\" into Search", "Press Enter to submit", "Press Enter to submit");
        plan.Steps[1].ActionType.Should().Be(StepActionType.KeyPress);
        plan.Steps[1].Image!.BlobKey.Should().Be("enter");
    }

    [Fact]
    public void A_click_into_a_frame_that_was_not_reached_is_noted_in_its_target_and_needs_a_look()
    {
        // CAP-14 (ADR 0076).
        var frame = new EventTarget { Tag = "iframe", Label = "Card details", Selector = "#card", BoundingBox = new CssRect(100, 200, 400, 300) };
        var plan = Plan(new PlannerEvent(Event(RecordedEventType.Click, 0, frame) with { FrameNotReached = true }, Image("frame")), Click(5, Button("Save", "#save")));

        var step = plan.Steps[0];
        (step.Text.Text, step.Text.NeedsReview).Should().Be(("Click Card details", true));
        StepTarget.FrameNotReached(step.TargetJson).Should().BeTrue();
        StepTarget.FrameNotReached(plan.Steps[1].TargetJson).Should().BeFalse();
        plan.Steps[1].Text.NeedsReview.Should().BeFalse();
    }

    [Fact]
    public void The_same_key_pressed_again_soon_is_one_step_with_a_count()
    {
        var plan = Plan(Press(0, Keys("Tab"), Page()), Press(0.5, Keys("Tab"), Page()), Press(1, Keys("Tab"), Page()), Press(10, Keys("Tab"), Page()));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Press Tab 3 times", "Press Tab");
    }

    [Fact]
    public void Enter_on_a_button_and_the_click_it_causes_are_one_click()
    {
        var save = Button("Save", "#save");
        var plan = Plan(Press(0, Keys("Enter"), save), Click(0.05, save));

        plan.Steps.Should().ContainSingle().Which.Text.Text.Should().Be("Click the Save button");
    }

    [Fact]
    public void A_key_press_without_a_combination_is_no_step()
    {
        // PRV-01: the server keeps no combination pressed in a password field, so there is nothing to say.
        var password = Field("input", "Password", "#pw") with { InputType = "password" };
        var plan = Plan(Press(0, null, password), Click(1, Button("Sign in", "#signin")));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Click the Sign in button");
    }

    [Fact]
    public void A_navigation_caused_by_a_key_press_is_part_of_it()
    {
        var plan = Plan(Navigate(0, "https://app.example.com/a", "A"), Press(1, Keys("ArrowLeft", alt: true), Page()), Navigate(1.5, "https://app.example.com/b", "B"));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Go to A", "Press Alt+Left");
    }

    [Fact]
    public void Switching_tabs_is_a_step_named_after_the_page_with_its_screenshot_and_no_highlight()
    {
        var plan = Plan(
            Navigate(0, "https://expenses.example.com/claims", "Claims"),
            SwitchTab(5, "https://reports.example.com/q4", "Q4 report", Image("q4")),
            On(Click(7, Button("Export", "#export")), "https://reports.example.com/q4", "Q4 report"),
            SwitchTab(12, "https://expenses.example.com/claims", "Claims", Image("claims")));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Go to Claims", "Switch to tab: Q4 report", "Click the Export button", "Switch to tab: Claims");
        plan.Steps[1].Text.Html.Should().Be("<p>Switch to tab: <strong>Q4 report</strong></p>");
        plan.Steps[1].ActionType.Should().Be(StepActionType.SwitchTab);
        (plan.Steps[1].Image!.BlobKey, plan.Steps[1].Highlight, plan.Steps[1].PageUrl).Should().Be(("q4", null, "https://reports.example.com/q4"));
    }

    [Fact]
    public void Going_through_tabs_without_doing_anything_in_them_leaves_only_where_the_person_stopped()
    {
        var plan = Plan(
            Navigate(0, "https://expenses.example.com/claims", "Claims"),
            SwitchTab(5, "https://mail.example.com/", "Inbox"),
            SwitchTab(6, "https://reports.example.com/q4", "Q4 report"),
            On(Click(8, Button("Export", "#export")), "https://reports.example.com/q4", "Q4 report"),
            SwitchTab(10, "https://mail.example.com/", "Inbox"),
            SwitchTab(11, "https://reports.example.com/q4", "Q4 report"));

        plan.Steps.Select(s => s.Text.Text).Should().Equal("Go to Claims", "Switch to tab: Q4 report", "Click the Export button");
    }

    [Fact]
    public void A_tab_a_click_opened_is_a_navigation_of_the_click_not_a_switch()
    {
        var plan = Plan(
            Click(0, Button("Open help", "#help") with { Tag = "a", Role = null }),
            Navigate(2, "https://help.example.com/", "Help"),
            SwitchTab(3, "https://help.example.com/", "Help"));

        plan.Steps.Should().ContainSingle().Which.Text.Text.Should().Be("Click the Open help link");
    }

    [Fact]
    public void A_switch_to_a_tab_without_a_title_is_named_after_its_address_and_without_either_flagged()
    {
        Plan(SwitchTab(0, "https://reports.example.com/q4/", string.Empty)).Steps.Single().Text.Text.Should().Be("Switch to tab: reports.example.com/q4");
        var unnamed = Plan(SwitchTab(0, string.Empty, string.Empty) with { Event = SwitchTab(0, "x", "x").Event with { Url = null, Title = null } }).Steps.Single();
        (unnamed.Text.Text, unnamed.Text.NeedsReview).Should().Be(("Switch to another tab", true));
    }

    [Fact]
    public void A_screenshot_taken_on_request_is_a_step_for_the_person_to_describe()
    {
        var plan = Plan(Navigate(0, "https://expenses.example.com/claims", "Claims"), Screenshot(3, Image("manual")));

        var step = plan.Steps[1];
        (step.ActionType, step.Text.Text, step.Text.NeedsReview, step.Image!.BlobKey, step.Highlight).Should().Be(
            (StepActionType.Screenshot, "Look at Claims", true, "manual", null));
    }

    private GuidePlan Plan(params PlannerEvent[] events) => _planner.Plan(events, RecordedUtc);

    private static KeyCombination Keys(string key, bool ctrl = false, bool alt = false, bool shift = false, bool meta = false) =>
        new() { Key = key, Ctrl = ctrl, Alt = alt, Shift = shift, Meta = meta };

    /// <summary>The page itself, when a key is pressed with nothing focused.</summary>
    private static EventTarget Page() => new() { Tag = "body", BoundingBox = new CssRect(0, 0, 1280, 720) };

    private PlannerEvent Press(double seconds, KeyCombination? keys, EventTarget target, EventImage? image = null) =>
        new(Event(RecordedEventType.KeyPress, seconds, target) with { Keys = keys, Masked = keys is null }, image);

    private PlannerEvent SwitchTab(double seconds, string url, string title, EventImage? image = null) =>
        new(Event(RecordedEventType.SwitchTab, seconds, null) with { Url = url, Title = title }, image);

    private PlannerEvent Screenshot(double seconds, EventImage? image = null) =>
        new(Event(RecordedEventType.Screenshot, seconds, null), image);

    private static PlannerEvent On(PlannerEvent planned, string url, string title) => planned with { Event = planned.Event with { Url = url, Title = title } };

    private static PlannedStep StepOn(string? url, string? title) =>
        new(StepActionType.Click, new StepText("<p>Click</p>", "Click", false), null, null, null, url, title, null);

    private static IEnumerable<PlannedStep> Page(string url, string? title, int steps) => Enumerable.Range(0, steps).Select(_ => StepOn(url, title));

    private static EventTarget Button(string label, string selector) => new()
    {
        Tag = "button",
        Label = label,
        Selector = selector,
        BoundingBox = new CssRect(10, 10, 80, 30),
    };

    private static EventTarget Field(string tag, string label, string selector) => new()
    {
        Tag = tag,
        Label = label,
        Selector = selector,
        BoundingBox = new CssRect(10, 60, 200, 30),
    };

    private static EventImage Image(string key) => new(key, 1280, 720);

    private RecordedEvent Event(RecordedEventType type, double seconds, EventTarget? target) => new()
    {
        Sequence = ++_sequence,
        Type = type,
        Timestamp = Start.AddSeconds(seconds),
        Url = "https://expenses.example.com/claims",
        Title = "Claims",
        Viewport = new CssSize(1280, 720),
        Target = target,
    };

    private PlannerEvent Click(double seconds, EventTarget target, EventImage? image = null) =>
        new(Event(RecordedEventType.Click, seconds, target), image);

    private PlannerEvent DoubleClick(double seconds, EventTarget target) =>
        new(Event(RecordedEventType.DoubleClick, seconds, target), null);

    private PlannerEvent Input(double seconds, EventTarget target, string? value, bool masked = false, EventImage? image = null) =>
        new(Event(RecordedEventType.Input, seconds, target) with { Value = value, Masked = masked }, image);

    private PlannerEvent Select(double seconds, EventTarget target, string option) =>
        new(Event(RecordedEventType.Select, seconds, target) with { Option = option }, null);

    private PlannerEvent Check(double seconds, EventTarget target, bool isChecked) =>
        new(Event(RecordedEventType.Check, seconds, target) with { Checked = isChecked }, null);

    private PlannerEvent Navigate(double seconds, string url, string title, EventImage? image = null) =>
        new(Event(RecordedEventType.Navigate, seconds, null) with { Url = url, Title = title }, image);
}
