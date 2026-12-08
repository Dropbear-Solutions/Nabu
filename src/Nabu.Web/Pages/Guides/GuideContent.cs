using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

namespace Nabu.Web.Pages.Guides;

/// <summary>
/// SHR-03: what the read-only viewer shows. Built by each page that shows a guide (the signed-in viewer and the
/// share-link viewer), which also decides the image addresses: they always lead to the flattened image, so
/// a reader never receives the original screenshot (PRV-02). The addresses are the page's own image endpoints, which
/// sign a fresh media URL on every request, so lazily loaded images still load on a page left open for hours.
/// GEN-06: the steps come in <see cref="Groups"/>, one per section heading (ADR 0033). EDT-07: within a group, callouts
/// come between the lists of steps (<see cref="GuideContentGroup.Blocks"/>).
/// </summary>
public sealed record GuideContent(
    string Title,
    string DescriptionHtml,
    string OwnerName,
    string? SourceDomain,
    DateTime UpdatedUtc,
    IReadOnlyList<GuideContentGroup> Groups)
{
    /// <summary>Every step, in order; section headings are not steps.</summary>
    public IReadOnlyList<GuideContentStep> Steps => [.. Groups.SelectMany(g => g.Steps)];

    /// <summary>
    /// What the viewer shows of <paramref name="guide"/> as the person reads it (<paramref name="readable"/>: the guide
    /// itself, or COL-04's published version); <paramref name="imageUrl"/> makes the address of a step's image at one
    /// of <see cref="RenditionSizes"/>.
    /// </summary>
    public static async Task<GuideContent> LoadAsync(NabuDbContext db, Guide guide, ReadableGuide readable, Func<Step, int, string> imageUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(readable);
        var ownerName = await db.Users.Where(u => u.Id == guide.OwnerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
        return new GuideContent(
            readable.Title,
            readable.DescriptionHtml,
            ownerName,
            guide.SourceDomain,
            readable.UpdatedUtc,
            Group([.. readable.Rows], imageUrl));
    }

    /// <summary>
    /// GEN-06: the steps under each section heading, numbered straight through (<see cref="StepNumbers"/>). Steps
    /// before the first heading form a group without one. EDT-07: a callout ends the list of steps before it, and the
    /// steps after it start a new list that carries on the numbering.
    /// </summary>
    private static List<GuideContentGroup> Group(List<Step> rows, Func<Step, int, string> imageUrl)
    {
        var numbers = StepNumbers.Of(rows.Select(s => s.Kind));
        var groups = new List<GuideContentGroup>();
        GuideContentSection? section = null;
        var steps = new List<GuideContentStep>();
        var blocks = new List<GuideContentBlock>();
        var run = new List<GuideContentStep>();

        void EndRun()
        {
            if (run.Count > 0)
            {
                blocks.Add(new GuideContentStepList(run));
                run = [];
            }
        }

        void EndGroup()
        {
            EndRun();
            if (section is not null || blocks.Count > 0)
            {
                groups.Add(new GuideContentGroup(section, steps, blocks));
            }
        }

        for (var i = 0; i < rows.Count; i++)
        {
            switch (rows[i].Kind)
            {
                case StepKind.Section:
                    EndGroup();
                    section = new GuideContentSection(rows[i].Id, groups.Count(g => g.Section is not null) + 1, rows[i].InstructionText);
                    steps = [];
                    blocks = [];
                    break;
                case StepKind.Callout:
                    EndRun();
                    blocks.Add(new GuideContentCallout(rows[i].Id, rows[i].CalloutStyle ?? CalloutStyle.Note, rows[i].InstructionHtml));
                    break;
                default:
                    if (numbers[i] is { } number)
                    {
                        var step = GuideContentStep.From(rows[i], number, imageUrl);
                        steps.Add(step);
                        run.Add(step);
                    }

                    break;
            }
        }

        EndGroup();
        return groups;
    }
}

/// <summary>
/// GEN-06: a section heading (null for the rows before the first one), the steps under it, and what the group shows
/// in order (EDT-07): lists of steps and the callouts between them.
/// </summary>
public sealed record GuideContentGroup(GuideContentSection? Section, IReadOnlyList<GuideContentStep> Steps, IReadOnlyList<GuideContentBlock> Blocks);

/// <summary>EDT-07: a part of a group: a list of consecutive steps, or a callout.</summary>
public abstract record GuideContentBlock;

/// <summary>Consecutive steps, shown as one numbered list.</summary>
public sealed record GuideContentStepList(IReadOnlyList<GuideContentStep> Steps) : GuideContentBlock;

/// <summary>EDT-07: a callout; its text is stored sanitised (SEC-14).</summary>
public sealed record GuideContentCallout(Guid Id, CalloutStyle Style, string InstructionHtml) : GuideContentBlock;

/// <summary>GEN-06: a section heading; <see cref="Number"/> counts headings (1, 2, …) for the page's anchors.</summary>
public sealed record GuideContentSection(Guid Id, int Number, string Title);

/// <summary>
/// A step in the viewer. <see cref="ImageUrl"/> (the full-size image) is null for a step without a screenshot.
/// <see cref="SrcSet"/> and <see cref="Sizes"/> let the browser pick the smallest rendition that is sharp on its
/// screen (GEN-07, NFR-04). <see cref="Zoomed"/> is true when the image is cropped: IMG-02 shows a crop enlarged to
/// the width of the guide.
/// </summary>
public sealed record GuideContentStep(
    Guid Id,
    int Number,
    string InstructionHtml,
    string? ImageUrl,
    int ImageWidth,
    int ImageHeight,
    bool Zoomed = false,
    string? SrcSet = null,
    string? Sizes = null)
{
    /// <summary>A11Y-03: the step's plain text, which the screenshot's alternative text is written from.</summary>
    public string InstructionText { get; init; } = string.Empty;

    /// <summary>The widest the viewer shows an image: <c>.guide-viewer</c> is at most 60rem.</summary>
    private const int ColumnWidth = 960;

    /// <summary>
    /// A viewer step for <paramref name="step"/>; <paramref name="imageUrl"/> makes the address of its flattened
    /// image at a size. The size is that of the flattened image (the crop, if any), so the page reserves the right space.
    /// </summary>
    public static GuideContentStep From(Step step, int number, Func<Step, int, string> imageUrl)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(imageUrl);
        if (step is not { ImageBlobKey: not null, ImageWidth: { } width, ImageHeight: { } height })
        {
            return new GuideContentStep(step.Id, number, step.InstructionHtml, null, 0, 0) { InstructionText = step.InstructionText };
        }

        var view = StepView.Parse(step.ViewJson).Normalize(width, height);
        var (renderedWidth, renderedHeight) = view.RenderedSize(width, height);
        var zoomed = view.Crop is not null;
        var srcSet = string.Join(", ", RenditionSizes.For(renderedWidth).Select(size =>
            string.Create(CultureInfo.InvariantCulture, $"{imageUrl(step, size)} {(size == RenditionSizes.Full ? renderedWidth : size)}w")));

        // The width the image takes on the page: the guide's column, or its own width if narrower (a crop always fills
        // the column). Plain media conditions only, so every browser understands them.
        var sizes = zoomed || renderedWidth >= ColumnWidth
            ? "(min-width: 62rem) 60rem, 100vw"
            : string.Create(CultureInfo.InvariantCulture, $"(min-width: {renderedWidth + 32}px) {renderedWidth}px, 100vw");
        return new GuideContentStep(step.Id, number, step.InstructionHtml, imageUrl(step, RenditionSizes.Full), renderedWidth, renderedHeight, zoomed, srcSet, sizes)
        {
            InstructionText = step.InstructionText,
        };
    }
}
