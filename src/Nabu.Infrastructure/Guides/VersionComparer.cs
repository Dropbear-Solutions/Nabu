using DiffPlex;
using DiffPlex.Chunkers;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Guides;

/// <summary>What happened to a part of a text between two versions.</summary>
public enum DiffSpanKind
{
    Same,
    Added,
    Removed,
}

/// <summary>A run of words that stayed, came or went.</summary>
public sealed record DiffSpan(DiffSpanKind Kind, string Text);

/// <summary>A text compared word by word; <see cref="Changed"/> when anything came or went.</summary>
public sealed record TextDiff(IReadOnlyList<DiffSpan> Spans)
{
    public bool Changed => Spans.Any(s => s.Kind != DiffSpanKind.Same);
}

/// <summary>What happened to a row between two versions.</summary>
public enum RowChange
{
    Same,
    Added,
    Removed,
    Changed,
    Moved,
}

/// <summary>
/// One row in a comparison. <see cref="Text"/> compares the plain text word by word; <see cref="FormattingChanged"/>
/// says the rich text changed where the words did not (bold, a link…). A screenshot is
/// <see cref="ImageChanged"/> when it is another picture, and <see cref="LayersChanged"/> when only its highlight,
/// crop, blurs or annotations moved.
/// </summary>
public sealed record RowDiff(
    Guid Id,
    RowChange Change,
    StepKind Kind,
    int? BeforeNumber,
    int? AfterNumber,
    TextDiff Text,
    bool FormattingChanged,
    bool ImageChanged,
    bool LayersChanged,
    bool HasBeforeImage,
    bool HasAfterImage,
    CalloutStyle? BeforeStyle,
    CalloutStyle? AfterStyle);

/// <summary>
/// A row of one list matched with a row of another: its place in the older list (null when it was added) and in the
/// newer one (null when it went), and whether it moved.
/// </summary>
public readonly record struct RowMatch(int? Before, int? After, bool Moved);

/// <summary>EDT-12 (ADR 0057): two states of a guide compared: the title, the description and every row, in the newer order.</summary>
public sealed record VersionDiff(TextDiff Title, TextDiff Description, IReadOnlyList<RowDiff> Rows)
{
    public bool Changed => Title.Changed || Description.Changed || Rows.Any(r => r.Change != RowChange.Same);
}

/// <summary>
/// EDT-12 (ADR 0057): compares two snapshots of a guide. Rows are matched by id, so a step that was moved and edited
/// is one row that moved and changed, not one removed and one added; rows that are in both but whose order changed
/// are found with the longest run of rows in the same order (DiffPlex's diff of the id sequences).
/// </summary>
public static class VersionComparer
{
    public static VersionDiff Compare(GuideSnapshot before, GuideSnapshot after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var beforeNumbers = StepNumbers.Of(before.Rows.Select(r => r.Kind));
        var afterNumbers = StepNumbers.Of(after.Rows.Select(r => r.Kind));
        var rows = Match([.. before.Rows.Select(r => r.Id)], [.. after.Rows.Select(r => r.Id)])
            .Select(m => m switch
            {
                { Before: { } b, After: { } a } => Both(before.Rows[b], beforeNumbers[b], after.Rows[a], afterNumbers[a], m.Moved),
                { After: { } a } => Added(after.Rows[a], afterNumbers[a]),
                _ => Removed(before.Rows[m.Before!.Value], beforeNumbers[m.Before.Value]),
            })
            .ToList();
        return new VersionDiff(Words(before.Title, after.Title), Words(before.DescriptionText, after.DescriptionText), rows);
    }

    /// <summary>
    /// Matches the rows of two lists by id (each id once in a list), in the newer order. Rows that went come where they
    /// were, ahead of rows added there; rows in both whose order relative to the others changed moved.
    /// </summary>
    public static IReadOnlyList<RowMatch> Match(IReadOnlyList<Guid> before, IReadOnlyList<Guid> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var beforeIndex = before.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i);
        var afterIndex = after.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i);

        // Rows in both whose relative order is kept: the rest of those in both moved.
        var kept = KeptInOrder([.. before], [.. after]);

        // For each place in the newer order, where the next kept row was in the older one.
        var nextKept = new int[after.Count + 1];
        nextKept[after.Count] = before.Count;
        for (var a = after.Count - 1; a >= 0; a--)
        {
            nextKept[a] = kept.Contains(after[a]) ? beforeIndex[after[a]] : nextKept[a + 1];
        }

        var rows = new List<RowMatch>(after.Count + before.Count);
        var nextBefore = 0;

        // Rows removed before an older place go first, so they show where they were, ahead of rows added there.
        void RemovedBefore(int limit)
        {
            for (; nextBefore < limit; nextBefore++)
            {
                if (!afterIndex.ContainsKey(before[nextBefore]))
                {
                    rows.Add(new RowMatch(nextBefore, null, false));
                }
            }
        }

        for (var a = 0; a < after.Count; a++)
        {
            if (!beforeIndex.TryGetValue(after[a], out var b))
            {
                RemovedBefore(nextKept[a + 1]);
                rows.Add(new RowMatch(null, a, false));
                continue;
            }

            if (kept.Contains(after[a]))
            {
                RemovedBefore(b);
                nextBefore = Math.Max(nextBefore, b + 1);
            }

            rows.Add(new RowMatch(b, a, !kept.Contains(after[a])));
        }

        RemovedBefore(before.Count);
        return rows;
    }

    /// <summary>The words of two texts, as they stayed, went and came.</summary>
    public static TextDiff Words(string before, string after)
    {
        before ??= string.Empty;
        after ??= string.Empty;
        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return new TextDiff(before.Length == 0 ? [] : [new DiffSpan(DiffSpanKind.Same, before)]);
        }

        var result = Differ.Instance.CreateDiffs(before, after, ignoreWhiteSpace: false, ignoreCase: false, WordChunker.Instance);
        var spans = new List<DiffSpan>();
        void Add(DiffSpanKind kind, string text)
        {
            if (text.Length == 0)
            {
                return;
            }

            if (spans.Count > 0 && spans[^1].Kind == kind)
            {
                spans[^1] = spans[^1] with { Text = spans[^1].Text + text };
            }
            else
            {
                spans.Add(new DiffSpan(kind, text));
            }
        }

        var oldAt = 0;
        foreach (var block in result.DiffBlocks)
        {
            for (; oldAt < block.DeleteStartA; oldAt++)
            {
                Add(DiffSpanKind.Same, result.PiecesOld[oldAt]);
            }

            for (var i = 0; i < block.DeleteCountA; i++)
            {
                Add(DiffSpanKind.Removed, result.PiecesOld[block.DeleteStartA + i]);
            }

            for (var i = 0; i < block.InsertCountB; i++)
            {
                Add(DiffSpanKind.Added, result.PiecesNew[block.InsertStartB + i]);
            }

            oldAt = block.DeleteStartA + block.DeleteCountA;
        }

        for (; oldAt < result.PiecesOld.Count; oldAt++)
        {
            Add(DiffSpanKind.Same, result.PiecesOld[oldAt]);
        }

        return new TextDiff(spans);
    }

    /// <summary>The ids in both lists that keep their order relative to each other (a longest common subsequence).</summary>
    private static HashSet<Guid> KeptInOrder(List<Guid> before, List<Guid> after)
    {
        var common = after.Where(new HashSet<Guid>(before).Contains).ToList();
        var shared = new HashSet<Guid>(common);
        var oldOrder = before.Where(shared.Contains).ToList();
        var result = Differ.Instance.CreateDiffs(
            string.Join('\n', oldOrder),
            string.Join('\n', common),
            ignoreWhiteSpace: false,
            ignoreCase: false,
            LineChunker.Instance);
        var moved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in result.DiffBlocks)
        {
            for (var i = 0; i < block.InsertCountB; i++)
            {
                moved.Add(result.PiecesNew[block.InsertStartB + i]);
            }
        }

        return [.. common.Where(id => !moved.Contains(id.ToString()))];
    }

    private static RowDiff Added(SnapshotRow row, int? number) => new(
        row.Id, RowChange.Added, row.Kind, null, number, Words(string.Empty, row.InstructionText), false,
        false, false, false, row.Image is not null, null, row.CalloutStyle);

    private static RowDiff Removed(SnapshotRow row, int? number) => new(
        row.Id, RowChange.Removed, row.Kind, number, null, Words(row.InstructionText, string.Empty), false,
        false, false, row.Image is not null, false, row.CalloutStyle, null);

    private static RowDiff Both(SnapshotRow before, int? beforeNumber, SnapshotRow after, int? afterNumber, bool moved)
    {
        var text = Words(before.InstructionText, after.InstructionText);
        var formatting = !text.Changed && !string.Equals(before.InstructionHtml, after.InstructionHtml, StringComparison.Ordinal);
        var image = before.Image?.Key != after.Image?.Key;
        var layers = !image && before.Image is not null && !string.Equals(before.Image.ViewJson, after.Image?.ViewJson, StringComparison.Ordinal);
        var changed = text.Changed || formatting || image || layers || before.Kind != after.Kind || before.CalloutStyle != after.CalloutStyle;
        var change = moved ? RowChange.Moved : changed ? RowChange.Changed : RowChange.Same;
        return new RowDiff(
            after.Id, change, after.Kind, beforeNumber, afterNumber, text, formatting, image, layers,
            before.Image is not null, after.Image is not null, before.CalloutStyle, after.CalloutStyle);
    }
}
