using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Pages;

namespace Nabu.UnitTests.Pages;

/// <summary>EDT-12 for pages (ADR 0074, amended): page versions are compared block by block (matched by id) and word by word.</summary>
public sealed class PageComparerTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid D = Guid.Parse("00000000-0000-0000-0000-00000000000d");

    [Fact]
    public void Blocks_are_matched_by_id_and_their_words_compared()
    {
        var e = Guid.Parse("00000000-0000-0000-0000-00000000000e");
        var before = new PageSnapshot("Visitors", [Heading(A, "Purpose"), Text(B, "Sign in at the desk."), Text(C, "Wear the badge."), Text(e, "Ask for a parking space.")]);
        var after = new PageSnapshot("Our Visitors", [Text(B, "Sign in at the front desk."), Heading(A, "Purpose"), Text(C, "Wear the badge."), Text(D, "Leave by the main door.")]);

        var diff = PageComparer.Compare(before, after);

        diff.Changed.Should().BeTrue();
        diff.Title.Spans.Should().Equal(new DiffSpan(DiffSpanKind.Added, "Our "), new DiffSpan(DiffSpanKind.Same, "Visitors"));
        diff.Blocks.Select(b => (b.Id, b.Kind, b.Change)).Should().Equal(
            (B, PageBlockKind.Text, RowChange.Moved),
            (A, PageBlockKind.Heading, RowChange.Same),
            (C, PageBlockKind.Text, RowChange.Same),
            (e, PageBlockKind.Text, RowChange.Removed),
            (D, PageBlockKind.Text, RowChange.Added));
        diff.Blocks[0].Text.Spans.Should().Contain(s => s.Kind == DiffSpanKind.Added && s.Text.Contains("front", StringComparison.Ordinal));
        diff.Blocks[3].Text.Spans.Should().Equal(new DiffSpan(DiffSpanKind.Removed, "Ask for a parking space."));
        diff.Blocks[4].Text.Spans.Should().Equal(new DiffSpan(DiffSpanKind.Added, "Leave by the main door."));
    }

    [Fact]
    public void A_page_as_it_was_is_unchanged()
    {
        var page = new PageSnapshot("Visitors", [Heading(A, "Purpose"), Image(B, "sha256/1.webp", "The floor plan")]);

        var diff = PageComparer.Compare(page, page);

        diff.Changed.Should().BeFalse();
        diff.Blocks.Should().OnlyContain(b => b.Change == RowChange.Same && !b.FileChanged && !b.ContentChanged && !b.FormattingChanged);
    }

    [Fact]
    public void Formatting_files_and_what_a_block_shows_are_told_apart()
    {
        var guide = Guid.NewGuid();
        var before = new PageSnapshot("Visitors", [
            Text(A, "Sign in at the desk.", "<p>Sign in at the desk.</p>"),
            Image(B, "sha256/1.webp", "The floor plan"),
            new PageSnapshotBlock(PageBlockKind.Guide, string.Empty, string.Empty, GuideId: guide, Id: C),
            Heading(D, "Purpose")]);
        var after = new PageSnapshot("Visitors", [
            Text(A, "Sign in at the desk.", "<p>Sign in at the <strong>desk</strong>.</p>"),
            Image(B, "sha256/2.webp", "The floor plan"),
            new PageSnapshotBlock(PageBlockKind.Guide, string.Empty, string.Empty, GuideId: guide, GuideVersionNumber: 3, Id: C),
            Heading(D, "Purpose") with { Level = 3 }]);

        var diff = PageComparer.Compare(before, after);

        diff.Blocks.Should().OnlyContain(b => b.Change == RowChange.Changed);
        (diff.Blocks[0].FormattingChanged, diff.Blocks[0].FileChanged, diff.Blocks[0].ContentChanged).Should().Be((true, false, false));
        (diff.Blocks[1].FormattingChanged, diff.Blocks[1].FileChanged, diff.Blocks[1].HasBeforeImage, diff.Blocks[1].HasAfterImage).Should().Be((false, true, true, true));
        (diff.Blocks[2].FileChanged, diff.Blocks[2].ContentChanged, diff.Blocks[2].HasBeforeImage).Should().Be((false, true, false));
        diff.Blocks[3].ContentChanged.Should().BeTrue("the heading changed level");
    }

    [Fact]
    public void A_callout_style_change_is_a_change_and_a_block_without_an_id_cannot_be_matched()
    {
        var callout = new PageSnapshotBlock(PageBlockKind.Callout, "<p>Mind the step.</p>", "Mind the step.", CalloutStyle: CalloutStyle.Tip, Id: A);
        var loose = new PageSnapshotBlock(PageBlockKind.Divider, string.Empty, string.Empty);
        var diff = PageComparer.Compare(new PageSnapshot("P", [callout, loose]), new PageSnapshot("P", [callout with { CalloutStyle = CalloutStyle.Warning }, loose]));

        (diff.Blocks[0].Change, diff.Blocks[0].BeforeStyle, diff.Blocks[0].AfterStyle).Should().Be((RowChange.Changed, CalloutStyle.Tip, CalloutStyle.Warning));
        diff.Blocks.Skip(1).Select(b => b.Change).Should().Equal(RowChange.Removed, RowChange.Added);
    }

    private static PageSnapshotBlock Heading(Guid id, string text) => new(PageBlockKind.Heading, text, text, Level: 2, Id: id);

    private static PageSnapshotBlock Text(Guid id, string text, string? html = null) => new(PageBlockKind.Text, html ?? $"<p>{text}</p>", text, Id: id);

    private static PageSnapshotBlock Image(Guid id, string key, string caption) =>
        new(PageBlockKind.Image, string.Empty, caption, FileKey: key, FileName: "plan.png", ContentType: "image/webp", Width: 640, Height: 360, Id: id);
}
