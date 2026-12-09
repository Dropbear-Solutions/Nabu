using System.IO.Compression;
using System.Text;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;

namespace Nabu.UnitTests.Guides;

/// <summary>EDT-12 (ADR 0057): versions are compared row by row (matched by id) and word by word.</summary>
public sealed class VersionComparerTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid D = Guid.Parse("00000000-0000-0000-0000-00000000000d");

    [Theory]
    [InlineData("Click Save", "Click Save", "Click Save")]
    [InlineData("Click Save", "Click Save now", "Click Save[+ now]")]
    [InlineData("Click the blue button", "Click the button", "Click the [-blue ]button")]
    [InlineData("Open Settings.", "Open Preferences.", "Open [-Settings][+Preferences].")]
    [InlineData("", "Type your name", "[+Type your name]")]
    [InlineData("Type your name", "", "[-Type your name]")]
    [InlineData("", "", "")]
    public void Texts_are_compared_word_by_word(string before, string after, string expected) =>
        Write(VersionComparer.Words(before, after)).Should().Be(expected);

    [Fact]
    public void Rows_are_matched_by_id_so_a_moved_and_edited_step_is_one_row()
    {
        var before = Snapshot(Row(A, "Open the app"), Row(B, "Click Save"), Row(C, "Close it"));
        var after = Snapshot(Row(B, "Click Save now"), Row(A, "Open the app"), Row(C, "Close it"));

        var diff = VersionComparer.Compare(before, after);

        diff.Rows.Select(r => (r.Id, r.Change)).Should().Equal((B, RowChange.Moved), (A, RowChange.Same), (C, RowChange.Same));
        Write(diff.Rows[0].Text).Should().Be("Click Save[+ now]");
        (diff.Rows[0].BeforeNumber, diff.Rows[0].AfterNumber).Should().Be((2, 1));
        diff.Changed.Should().BeTrue();
    }

    [Fact]
    public void Removed_rows_are_shown_where_they_were_and_added_ones_where_they_are()
    {
        var before = Snapshot(Row(A, "One"), Row(B, "Two"), Row(C, "Three"));
        var after = Snapshot(Row(A, "One"), Row(D, "Two and a half"), Row(C, "Three"));

        var diff = VersionComparer.Compare(before, after);

        diff.Rows.Select(r => (r.Id, r.Change)).Should().Equal((A, RowChange.Same), (B, RowChange.Removed), (D, RowChange.Added), (C, RowChange.Same));
        (diff.Rows[1].BeforeNumber, diff.Rows[1].AfterNumber).Should().Be((2, (int?)null));
        (diff.Rows[2].BeforeNumber, diff.Rows[2].AfterNumber).Should().Be(((int?)null, 2));
    }

    [Fact]
    public void Rows_removed_at_the_end_come_before_rows_added_there()
    {
        var diff = VersionComparer.Compare(Snapshot(Row(A, "One"), Row(B, "Two")), Snapshot(Row(A, "One"), Row(C, "Three")));

        diff.Rows.Select(r => (r.Id, r.Change)).Should().Equal((A, RowChange.Same), (B, RowChange.Removed), (C, RowChange.Added));
    }

    [Fact]
    public void Formatting_screenshots_layers_kinds_and_styles_are_changes_too()
    {
        var image = new SnapshotImage("content/aa/one.webp", 400, 300, null, null, null);
        var before = Snapshot(
            Row(A, "Click Save") with { InstructionHtml = "<p>Click Save</p>" },
            Row(B, "Shot") with { Image = image },
            Row(C, "Careful") with { Kind = StepKind.Callout, CalloutStyle = CalloutStyle.Note },
            Row(D, "Framed") with { Image = image });
        var after = Snapshot(
            Row(A, "Click Save") with { InstructionHtml = "<p>Click <strong>Save</strong></p>" },
            Row(B, "Shot") with { Image = image with { Key = "content/bb/two.webp" } },
            Row(C, "Careful") with { Kind = StepKind.Callout, CalloutStyle = CalloutStyle.Danger },
            Row(D, "Framed") with { Image = image with { ViewJson = """{"highlight":{"x":1,"y":2,"width":3,"height":4}}""" } });

        var rows = VersionComparer.Compare(before, after).Rows;

        rows.Should().OnlyContain(r => r.Change == RowChange.Changed);
        (rows[0].FormattingChanged, rows[0].Text.Changed).Should().Be((true, false), "the words are the same, the formatting is not");
        (rows[1].ImageChanged, rows[1].LayersChanged).Should().Be((true, false));
        (rows[2].BeforeStyle, rows[2].AfterStyle, rows[2].BeforeNumber).Should().Be((CalloutStyle.Note, CalloutStyle.Danger, (int?)null), "callouts are not numbered");
        (rows[3].ImageChanged, rows[3].LayersChanged, rows[3].HasBeforeImage, rows[3].HasAfterImage).Should().Be((false, true, true, true));
    }

    [Fact]
    public void Equal_snapshots_have_no_changes_and_the_title_and_description_are_compared()
    {
        var snapshot = Snapshot(Row(A, "One"));
        VersionComparer.Compare(snapshot, snapshot).Changed.Should().BeFalse();

        var renamed = snapshot with { Title = "How to file a claim", DescriptionText = "For staff" };
        var diff = VersionComparer.Compare(snapshot, renamed);
        Write(diff.Title).Should().Be("How to file [-an][+a] [-expense][+claim]");
        Write(diff.Description).Should().Be("[+For staff]");
        diff.Changed.Should().BeTrue();
    }

    [Fact]
    public void A_snapshot_is_written_compressed_with_a_hash_of_its_content_and_read_back()
    {
        var snapshot = Snapshot(
            Row(A, "Click Save") with { Image = new SnapshotImage("content/aa/one.webp", 400, 300, """{"blurs":[{"x":1,"y":2,"width":3,"height":4}]}""", null, new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc)) },
            Row(B, "Careful") with { Kind = StepKind.Callout, CalloutStyle = CalloutStyle.Warning, NeedsReview = true });

        var (data, hash) = GuideSnapshots.Write(snapshot);
        var read = GuideSnapshots.Read(data);

        read.Title.Should().Be(snapshot.Title);
        read.DescriptionText.Should().Be(snapshot.DescriptionText);
        read.Rows.Should().Equal(snapshot.Rows);
        read.StepCount.Should().Be(1, "callouts are not steps");
        hash.Should().HaveCount(32);
        GuideSnapshots.Write(read).Hash.Should().Equal(hash, "the same content has the same hash");
        GuideSnapshots.Write(snapshot with { Title = "Other" }).Hash.Should().NotEqual(hash);
        Encoding.UTF8.GetString(Decompress(data)).Should().Contain("\"format\":\"nabu.version\"").And.Contain("\"kind\":\"Callout\"");
    }

    [Fact]
    public void EDT11_a_snapshot_keeps_where_a_copied_row_came_from_and_says_nothing_for_other_rows()
    {
        var copied = Row(A, "Click Save") with { CopiedFrom = new StepSource(C, D) };
        var (data, hash) = GuideSnapshots.Write(Snapshot(copied, Row(B, "Close it")));

        GuideSnapshots.Read(data).Rows.Select(r => r.CopiedFrom).Should().Equal(new StepSource(C, D), null);
        Encoding.UTF8.GetString(Decompress(data)).Should().Contain("\"copiedFrom\":{\"guideId\":\"" + C + "\",\"stepId\":\"" + D + "\"}")
            .And.Contain("copiedFrom", Exactly.Once(), "a row that was not copied writes nothing, so versions kept before read and hash the same");
        GuideSnapshots.Write(Snapshot(Row(A, "Click Save"), Row(B, "Close it"))).Hash.Should().NotEqual(hash);
    }

    [Fact]
    public void A_snapshot_in_a_format_this_server_does_not_know_is_refused()
    {
        var (data, _) = GuideSnapshots.Write(Snapshot() with { Schema = GuideSnapshot.CurrentSchema + 1 });
        var read = () => GuideSnapshots.Read(data);
        read.Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("  Before the\n audit ", "Before the audit")]
    [InlineData("Release\t2", "Release 2")]
    public void A_version_name_is_one_trimmed_line(string name, string expected) =>
        VersionService.NameOf(name).Should().Be(expected);

    [Fact]
    public void A_long_version_name_is_cut() =>
        VersionService.NameOf(new string('a', 300)).Should().HaveLength(GuideVersion.NameMaxLength);

    private static GuideSnapshot Snapshot(params SnapshotRow[] rows) =>
        new("How to file an expense", "<p>Description</p>", rows) { DescriptionText = string.Empty };

    private static SnapshotRow Row(Guid id, string text) =>
        new(id, StepKind.Step, StepActionType.Click, $"<p>{text}</p>", text);

    private static string Write(TextDiff diff) => string.Concat(diff.Spans.Select(s => s.Kind switch
    {
        DiffSpanKind.Added => $"[+{s.Text}]",
        DiffSpanKind.Removed => $"[-{s.Text}]",
        _ => s.Text,
    }));

    private static byte[] Decompress(byte[] data)
    {
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var copy = new MemoryStream();
        gzip.CopyTo(copy);
        return copy.ToArray();
    }
}
