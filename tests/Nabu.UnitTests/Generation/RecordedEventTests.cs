using Nabu.Core.Generation;

namespace Nabu.UnitTests.Generation;

/// <summary>CAP-08 and PRV-01: validation of events uploaded by the extension.</summary>
public sealed class RecordedEventTests
{
    private const string Secret = "Hunter2-Sentinel-9f1c";

    [Fact]
    public void A_click_event_is_read_and_its_strings_are_cleaned()
    {
        var json = """
            {"version":1,"sequence":3,"type":"click","timestamp":"2026-12-06T10:00:00Z","url":"https://app.example.com/a",
             "title":"  Expenses  ","viewport":{"width":1280,"height":720},"devicePixelRatio":2,
             "target":{"tag":"BUTTON","role":"Button","label":" Save\u0007 ","selector":"#save","boundingBox":{"x":10,"y":20,"width":80,"height":30}},
             "value":"ignored for clicks","option":"ignored","checked":true,"unknownProperty":"dropped"}
            """;

        RecordedEvent.TryParse(json, out var parsed, out var error).Should().BeTrue(error);

        parsed!.Type.Should().Be(RecordedEventType.Click);
        parsed.Sequence.Should().Be(3);
        parsed.Title.Should().Be("Expenses");
        parsed.Target!.Tag.Should().Be("button");
        parsed.Target.Role.Should().Be("button");
        parsed.Target.Label.Should().Be("Save");
        parsed.Value.Should().BeNull("only text input keeps a value");
        parsed.Option.Should().BeNull();
        parsed.Checked.Should().BeNull();
        parsed.ToJson().Should().NotContain("unknownProperty").And.NotContain("ignored");
    }

    [Theory]
    [InlineData("""{"tag":"input","inputType":"password","label":"Password"}""", false)]
    [InlineData("""{"tag":"input","inputType":"PASSWORD","label":"Password"}""", false)]
    [InlineData("""{"tag":"input","inputType":"text","autocomplete":"section-a current-password","label":"PIN"}""", false)]
    [InlineData("""{"tag":"input","inputType":"text","autocomplete":"new-password","label":"New PIN"}""", false)]
    [InlineData("""{"tag":"input","inputType":"text","autocomplete":"one-time-code","label":"Code"}""", true)]
    public void Values_of_password_and_one_time_code_fields_are_never_kept(string target, bool oneTimeCode)
    {
        var json = $$"""{"version":1,"sequence":1,"type":"input","target":{{target.Replace("}", ",\"text\":\"" + Secret + "\"}", StringComparison.Ordinal)}},"value":"{{Secret}}"}""";

        RecordedEvent.TryParse(json, out var parsed, out var error).Should().BeTrue(error);

        parsed!.Value.Should().BeNull();
        parsed.Masked.Should().BeTrue();
        parsed.IsOneTimeCode.Should().Be(oneTimeCode);
        parsed.Target!.Text.Should().BeNull();
        parsed.ToJson().Should().NotContain(Secret);
    }

    [Fact]
    public void A_field_the_extension_marked_as_masked_keeps_no_value()
    {
        var json = $$"""{"version":1,"sequence":1,"type":"input","masked":true,"target":{"tag":"input","label":"Card"},"value":"{{Secret}}"}""";

        RecordedEvent.TryParse(json, out var parsed, out _).Should().BeTrue();

        parsed!.Value.Should().BeNull();
        parsed.ToJson().Should().NotContain(Secret);
    }

    [Fact]
    public void Ordinary_text_input_keeps_its_value_including_spaces()
    {
        var json = """{"version":1,"sequence":1,"type":"input","target":{"tag":"input","inputType":"email","label":"Email"},"value":"  ada@example.com "}""";

        RecordedEvent.TryParse(json, out var parsed, out _).Should().BeTrue();

        parsed!.Value.Should().Be("  ada@example.com ");
        parsed.Masked.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"version":2,"sequence":1,"type":"click"}""")]
    [InlineData("""{"version":1,"sequence":1,"type":"hover"}""")]
    [InlineData("""{"version":1,"sequence":1,"type":0}""")]
    [InlineData("""{"version":1,"sequence":-1,"type":"click"}""")]
    [InlineData("""{"version":1,"sequence":10000,"type":"click"}""")]
    [InlineData("""{"version":1,"sequence":1,"type":"click","devicePixelRatio":0}""")]
    [InlineData("""{"version":1,"sequence":1,"type":"click","viewport":{"width":-5,"height":10}}""")]
    [InlineData("""{"version":1,"sequence":1,"type":"click","target":{"boundingBox":{"x":0,"y":0,"width":-1,"height":4}}}""")]
    public void Malformed_events_are_refused_with_a_reason(string? json)
    {
        RecordedEvent.TryParse(json, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Oversized_events_are_refused_and_long_strings_are_capped()
    {
        RecordedEvent.TryParse("{\"x\":\"" + new string('a', 16_001) + "\"}", out _, out _).Should().BeFalse();

        var json = $$$"""{"version":1,"sequence":1,"type":"click","title":"{{{new string('t', 600)}}}","target":{"label":"{{{new string('l', 300)}}}"}}""";
        RecordedEvent.TryParse(json, out var parsed, out _).Should().BeTrue();
        parsed!.Title.Should().HaveLength(512);
        parsed.Target!.Label.Should().HaveLength(RecordedEvent.MaxLabelLength);
    }

    [Fact]
    public void Version_2_events_carry_their_order_which_becomes_their_sequence()
    {
        var json = """{"version":2,"order":1234,"sequence":7,"type":"click","target":{"tag":"button","label":"Save"}}""";

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        (parsed!.Order, parsed.Sequence).Should().Be((1234, 1234));
        RecordedEvent.FromStoredJson(parsed.ToJson()).Should().BeEquivalentTo(parsed);
    }

    [Theory]
    [InlineData("""{"version":2,"type":"click"}""")]
    [InlineData("""{"version":2,"order":0,"type":"click"}""")]
    [InlineData("""{"version":2,"order":1000000,"type":"click"}""")]
    [InlineData("""{"version":1,"sequence":1,"type":"click"}""")]
    [InlineData("""{"version":2,"order":1,"type":"hover"}""")]
    public void Version_2_events_without_a_valid_order_or_type_are_refused(string json)
    {
        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("keyPress")]
    [InlineData("switchTab")]
    [InlineData("screenshot")]
    public void The_newer_kinds_of_event_are_refused_in_version_1(string type)
    {
        RecordedEvent.TryParse($$"""{"version":1,"sequence":1,"type":"{{type}}"}""", out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("""{"key":"s","ctrl":true}""", "S")]
    [InlineData("""{"key":"7","alt":true,"shift":true}""", "7")]
    [InlineData("""{"key":"/","meta":true}""", "/")]
    [InlineData("""{"key":"pagedown","ctrl":true}""", "PageDown")]
    [InlineData("""{"key":"Enter"}""", "Enter")]
    [InlineData("""{"key":"Escape","shift":true}""", "Escape")]
    [InlineData("""{"key":"Tab"}""", "Tab")]
    [InlineData("""{"key":"F5","ctrl":true}""", "F5")]
    [InlineData("""{"key":"a","shift":true}""", null)]
    [InlineData("""{"key":"a"}""", null)]
    [InlineData("""{"key":"Space"}""", null)]
    [InlineData("""{"key":"é","alt":true}""", null)]
    [InlineData("""{"key":"Unidentified","ctrl":true}""", null)]
    [InlineData("""{"key":"Sentinel","ctrl":true}""", null)]
    [InlineData("""{"ctrl":true}""", null)]
    public void Key_presses_keep_only_shortcuts_made_of_known_keys(string keys, string? expected)
    {
        var json = $$$"""{"version":2,"order":1,"type":"keyPress","platform":" MAC ","keys":{{{keys}}},"target":{"tag":"body"}}""";

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        parsed!.Keys?.Key.Should().Be(expected);
        if (expected is null)
        {
            parsed.Keys.Should().BeNull();
        }

        parsed.Platform.Should().Be("mac");
    }

    [Theory]
    [InlineData("""{"version":2,"order":1,"type":"click","frameNotReached":true,"target":{"tag":"iframe"}}""", 2, true)]
    [InlineData("""{"version":2,"order":1,"type":"input","frameNotReached":true,"target":{"tag":"input"}}""", 2, false)]
    [InlineData("""{"version":1,"sequence":1,"type":"click","frameNotReached":true,"target":{"tag":"iframe"}}""", 1, false)]
    public void Only_a_click_can_be_into_a_frame_that_was_not_reached(string json, int version, bool expected)
    {
        // CAP-14 (ADR 0076).
        RecordedEvent.TryParse(json, version, out var parsed, out var error).Should().BeTrue(error);

        parsed!.FrameNotReached.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"version":2,"order":1,"type":"keyPress","submits":true,"keys":{"key":"Enter"},"target":{"tag":"input"}}""", true)]
    [InlineData("""{"version":2,"order":1,"type":"keyPress","submits":true,"keys":{"key":"Enter","ctrl":true},"target":{"tag":"input"}}""", false)]
    [InlineData("""{"version":2,"order":1,"type":"keyPress","submits":true,"keys":{"key":"Escape"},"target":{"tag":"input"}}""", false)]
    [InlineData("""{"version":2,"order":1,"type":"click","submits":true,"target":{"tag":"button"}}""", false)]
    [InlineData("""{"version":2,"order":1,"type":"keyPress","submits":true,"keys":{"key":"Enter"},"target":{"tag":"input","inputType":"password"}}""", false)]
    public void Only_Enter_on_its_own_can_have_submitted_a_form(string json, bool submits)
    {
        // CAP-26: Enter that submitted a form from a text field; never a key in a password field (PRV-01).
        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        parsed!.Submits.Should().Be(submits);
    }

    [Theory]
    [InlineData("""{"tag":"input","inputType":"password","label":"Password","text":"%S"}""", false)]
    [InlineData("""{"tag":"input","inputType":"text","autocomplete":"current-password","label":"PIN"}""", false)]
    [InlineData("""{"tag":"input","inputType":"text","label":"Card"}""", true)]
    public void A_key_pressed_in_a_password_field_is_never_kept(string target, bool markedByClient)
    {
        // PRV-01: on a Mac, Option and a letter types a character; nothing pressed in such a field is kept.
        var json = $$"""{"version":2,"order":1,"type":"keyPress","masked":{{(markedByClient ? "true" : "false")}},"keys":{"key":"p","alt":true},"target":{{target.Replace("%S", Secret, StringComparison.Ordinal)}}}""";

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        parsed!.Keys.Should().BeNull();
        parsed.Masked.Should().BeTrue();
        parsed.ToJson().Should().NotContain(Secret);
    }

    [Theory]
    [InlineData("switchTab")]
    [InlineData("screenshot")]
    public void Tab_switches_and_screenshots_are_about_a_page_and_keep_no_element(string type)
    {
        var json = $$$"""{"version":2,"order":3,"type":"{{{type}}}","url":"https://reports.example.com/q4","title":"Q4","target":{"tag":"input","text":"{{{Secret}}}"},"value":"{{{Secret}}}","keys":{"key":"s","ctrl":true}}""";

        RecordedEvent.TryParse(json, RecordedEvent.Version2, out var parsed, out var error).Should().BeTrue(error);

        (parsed!.Target, parsed.Value, parsed.Keys).Should().Be((null, null, null));
        (parsed.Url, parsed.Title).Should().Be(("https://reports.example.com/q4", "Q4"));
        parsed.ToJson().Should().NotContain(Secret);
    }

    [Fact]
    public void Stored_json_reads_back_the_same_event()
    {
        var json = """{"version":1,"sequence":7,"type":"select","timestamp":"2026-12-06T10:00:00+00:00","option":"Travel","target":{"tag":"select","label":"Category"}}""";
        RecordedEvent.TryParse(json, out var parsed, out _).Should().BeTrue();

        RecordedEvent.FromStoredJson(parsed!.ToJson()).Should().BeEquivalentTo(parsed);
    }
}
