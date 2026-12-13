using System.Text.Json;
using System.Text.Json.Serialization;
using Nabu.Core.Privacy;

namespace Nabu.Core.Guides;

/// <summary>A rectangle in the pixels of a step's original screenshot.</summary>
public sealed record ImageRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    /// <summary>The part of this rectangle inside a <paramref name="width"/> × <paramref name="height"/> image, or null if none.</summary>
    public ImageRect? ClampTo(int width, int height)
    {
        var left = Math.Clamp(X, 0, width);
        var top = Math.Clamp(Y, 0, height);
        var right = Math.Clamp((long)X + Width, 0, width);
        var bottom = Math.Clamp((long)Y + Height, 0, height);
        return right > left && bottom > top ? new ImageRect(left, top, (int)right - left, (int)bottom - top) : null;
    }
}

/// <summary>
/// PRV-03 (ADR 0043): a region the detectors found in a screenshot (an email address, a card number, a custom rule's
/// match…). Every image served has it blurred, the editor's included; a person reviews it with Keep or Remove.
/// </summary>
/// <param name="Id">Stable, so the editor can keep or remove it.</param>
/// <param name="Kind">The detector that found it.</param>
/// <param name="Detail">For national IDs, the format; for custom rules, the rule's ID.</param>
/// <param name="Kept">Someone reviewed it and kept it; until then it waits for review (still blurred).</param>
public sealed record Redaction(Guid Id, ImageRect Box, RedactionKind Kind, string? Detail = null, bool Kept = false);

/// <summary>
/// IMG-08: how a step's screenshot is presented, stored as JSON next to the screenshot. Readers get an image with
/// these layers baked in (PRV-02). PRV-07 (ADR 0043): editors get the screenshot with every blur and redaction baked
/// in too, and draw the highlight and crop on top; only a workspace's Owners and Admins can see the screenshot itself.
/// </summary>
public sealed record StepView
{
    /// <summary>
    /// Version 2 (ADR 0055) adds <see cref="Annotations"/>, version 3 (GEN-05, ADR 0033 amended) adds
    /// <see cref="SuggestedCrop"/>; older views read as before, without them.
    /// </summary>
    public const int CurrentVersion = 3;
    public const int MaxBlurs = 50;

    /// <summary>IMG-04 to IMG-06: the most annotations one screenshot keeps.</summary>
    public const int MaxAnnotations = 100;

    /// <summary>PRV-03: the most detected regions one screenshot keeps (a page full of addresses has many).</summary>
    public const int MaxRedactions = 200;
    public const int MinCropSize = 16;

    /// <summary>
    /// GEN-05 (ADR 0033): an automatic crop that would keep more than this share of the screenshot's width or height is
    /// not made. It would magnify by less than 1.25 times, hiding part of the page for almost no gain.
    /// </summary>
    public const double AutoZoomMaxShare = 0.8;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 8,
    };

    /// <summary>Format version, so later releases can migrate stored views.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>The element the person interacted with.</summary>
    public ImageRect? Highlight { get; init; }

    public bool HighlightVisible { get; init; } = true;

    /// <summary>IMG-01: the part of the screenshot to show; null shows all of it.</summary>
    public ImageRect? Crop { get; init; }

    /// <summary>
    /// GEN-05 (ADR 0033, amended): the crop generation suggests, zoomed to what was clicked
    /// (<see cref="WithSuggestedCrop"/>). Kept apart from <see cref="Crop"/>, so the editor can apply it or show the
    /// whole screenshot again with one button; nothing renders it. Only generation sets it: the server keeps the stored
    /// one whatever a client sends. Null for a view without one, and for every view stored before version 3.
    /// </summary>
    public ImageRect? SuggestedCrop { get; init; }

    /// <summary>PRV-02: regions a person blurred.</summary>
    public IReadOnlyList<ImageRect> Blurs { get; init; } = [];

    /// <summary>PRV-03 (ADR 0043): regions the detectors found, blurred like <see cref="Blurs"/> until someone removes them.</summary>
    public IReadOnlyList<Redaction> Redactions { get; init; } = [];

    /// <summary>
    /// IMG-04 to IMG-06 (ADR 0055): arrows, shapes, text labels, numbered badges and spotlights, in drawing order (the
    /// last on top). Drawn over the blurs and under the highlight.
    /// </summary>
    public IReadOnlyList<Annotation> Annotations { get; init; } = [];

    /// <summary>Every region blurred in every image served: what people blurred and what the detectors found.</summary>
    [JsonIgnore]
    public IEnumerable<ImageRect> BlurredRegions => Blurs.Concat(Redactions.Select(r => r.Box));

    /// <summary>PRV-03: detected regions nobody has reviewed yet.</summary>
    [JsonIgnore]
    public int PendingRedactions => Redactions.Count(r => !r.Kept);

    public static StepView Default { get; } = new();

    /// <summary>Reads a stored view; a missing or unreadable value is the default view.</summary>
    public static StepView Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Default;
        }

        try
        {
            return JsonSerializer.Deserialize<StepView>(json, Json) ?? Default;
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>
    /// Reads a view sent by a client. Returns false when it is not valid JSON or has too many blur regions; rectangles
    /// are then clamped to the image by <see cref="Normalize"/>.
    /// </summary>
    public static bool TryParse(string? json, out StepView view)
    {
        view = Default;
        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        if (json.Length > Step.ViewJsonMaxLength)
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<StepView>(json, Json);
            if (parsed is null || parsed.Blurs is null || parsed.Blurs.Count > MaxBlurs || parsed.Blurs.Any(b => b is null)
                || parsed.Redactions is null || parsed.Redactions.Count > MaxRedactions || parsed.Redactions.Any(r => r is null || r.Box is null)
                || parsed.Annotations is null || parsed.Annotations.Count > MaxAnnotations || parsed.Annotations.Any(a => a is null)
                || parsed.Annotations.Any(a => a.Points?.Count > Annotation.MaxPoints || a.Text?.Length > Annotation.MaxTextLength * 2))
            {
                return false;
            }

            view = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Clamps every rectangle to the image, drops empty ones and a crop (or suggested crop) smaller than
    /// <see cref="MinCropSize"/>.
    /// </summary>
    public StepView Normalize(int imageWidth, int imageHeight)
    {
        ImageRect? CropOf(ImageRect? rect) =>
            rect?.ClampTo(imageWidth, imageHeight) is { Width: >= MinCropSize, Height: >= MinCropSize } clamped ? clamped : null;

        return this with
        {
            Version = CurrentVersion,
            Highlight = Highlight?.ClampTo(imageWidth, imageHeight),
            Crop = CropOf(Crop),
            SuggestedCrop = CropOf(SuggestedCrop),
            Blurs = [.. Blurs.Take(MaxBlurs).Select(b => b.ClampTo(imageWidth, imageHeight)).OfType<ImageRect>()],
            Redactions = [.. Redactions.Take(MaxRedactions).Select(r => r.Box.ClampTo(imageWidth, imageHeight) is { } box ? r with { Box = box } : null).OfType<Redaction>()],
            Annotations = [.. Annotations.Take(MaxAnnotations).Select(a => a.Normalize(imageWidth, imageHeight)).OfType<Annotation>().DistinctBy(a => a.Id)],
        };
    }

    /// <summary>
    /// The size of the flattened image of a <paramref name="imageWidth"/> × <paramref name="imageHeight"/> screenshot:
    /// the crop, or the whole image. Lets a page reserve the space before the image loads (SHR-03).
    /// </summary>
    public (int Width, int Height) RenderedSize(int imageWidth, int imageHeight) =>
        Normalize(imageWidth, imageHeight).Crop is { } crop ? (crop.Width, crop.Height) : (imageWidth, imageHeight);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>True when the view changes nothing about the image (no visible highlight, no crop, no blur, no annotation).</summary>
    [JsonIgnore]
    public bool IsEmpty => (Highlight is null || !HighlightVisible) && Crop is null && Blurs.Count == 0 && Redactions.Count == 0 && Annotations.Count == 0;

    /// <summary>
    /// PRV-07 (ADR 0043): the view of the image editors draw on: every blur and redaction, but no crop, highlight or
    /// annotation (ADR 0055), which the editor draws itself so they stay editable.
    /// </summary>
    public StepView ToEditorBase() => this with { Highlight = null, HighlightVisible = false, Crop = null, Annotations = [] };

    /// <summary>
    /// PRV-03 (ADR 0043): this view with the regions a client sent for review applied: detected regions it left out are
    /// removed, and those it marks kept are kept. A client cannot add, move or relabel a detected region; what people
    /// blur themselves goes in <see cref="Blurs"/>.
    /// </summary>
    public StepView WithReviewFrom(StepView client)
    {
        ArgumentNullException.ThrowIfNull(client);
        var sent = client.Redactions.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
        return this with
        {
            Redactions = [.. Redactions.Where(r => sent.ContainsKey(r.Id)).Select(r => sent[r.Id].Kept && !r.Kept ? r with { Kept = true } : r)],
        };
    }

    /// <summary>
    /// IMG-02 and GEN-05 (ADR 0033): the crop that zooms to <paramref name="highlight"/>. Around the highlight it leaves
    /// a margin of three quarters of the highlight's longer side (at least 40 pixels), widens the result to the
    /// screenshot's shape, centres it on the highlight and keeps it inside the image, at least
    /// <see cref="MinCropSize"/> a side. Null for an empty highlight or an image smaller than that.
    /// </summary>
    /// <remarks>
    /// The image editor's "Zoom to highlight" button applies the same rule in the browser: <c>zoomToHighlight()</c> in
    /// <c>wwwroot/js/pages/image-editor.js</c>. They must stay alike, so a crop suggested at generation is the one an
    /// editor would get by pressing the button: change both together. Rounding is JavaScript's (halves round up).
    /// </remarks>
    public static ImageRect? ZoomToHighlight(ImageRect highlight, int imageWidth, int imageHeight)
    {
        ArgumentNullException.ThrowIfNull(highlight);
        if (imageWidth < MinCropSize || imageHeight < MinCropSize || highlight.ClampTo(imageWidth, imageHeight) is not { } h)
        {
            return null;
        }

        // Line for line as in zoomToHighlight() and its clampRect(r, MIN_CROP).
        double padding = Math.Max(40, RoundHalfUp(Math.Max(h.Width, h.Height) * 0.75));
        var width = h.Width + (padding * 2);
        var height = h.Height + (padding * 2);
        var aspect = (double)imageWidth / imageHeight;
        if (width / height < aspect)
        {
            width = height * aspect;
        }
        else
        {
            height = width / aspect;
        }

        width = Math.Min(width, imageWidth);
        height = Math.Min(height, imageHeight);
        var left = h.X + (h.Width / 2d) - (width / 2);
        var top = h.Y + (h.Height / 2d) - (height / 2);
        width = Math.Max(MinCropSize, Math.Min(width, imageWidth));
        height = Math.Max(MinCropSize, Math.Min(height, imageHeight));
        left = Math.Min(Math.Max(0, left), imageWidth - width);
        top = Math.Min(Math.Max(0, top), imageHeight - height);
        return new ImageRect(RoundHalfUp(left), RoundHalfUp(top), RoundHalfUp(width), RoundHalfUp(height)).ClampTo(imageWidth, imageHeight);
    }

    /// <summary>
    /// GEN-05 (ADR 0033): this view with its crop zoomed to the highlight (<see cref="ZoomToHighlight"/>), as a new
    /// guide's screenshot starts when its workspace has auto zoom on. Unchanged when there is no visible highlight, the
    /// view is already cropped, or the crop would keep more than <see cref="AutoZoomMaxShare"/> of the screenshot's
    /// width or height. Only the layers change: the original screenshot is kept, and editors can change or remove the
    /// crop like any other.
    /// </summary>
    public StepView WithAutoZoom(int imageWidth, int imageHeight)
    {
        if (Crop is not null || !HighlightVisible || Highlight is not { } highlight || Zoomed(highlight, imageWidth, imageHeight) is not { } crop)
        {
            return this;
        }

        return this with { Crop = crop };
    }

    /// <summary>
    /// GEN-05 (ADR 0033, amended): this view with <see cref="SuggestedCrop"/> set to the crop
    /// <see cref="WithAutoZoom"/> would make, whatever the view's own crop: generation stores it for every step with a
    /// visible highlight, and applies it only in a workspace with auto zoom on. Unchanged when there is no visible
    /// highlight or the crop would keep more than <see cref="AutoZoomMaxShare"/> of the screenshot's width or height.
    /// </summary>
    public StepView WithSuggestedCrop(int imageWidth, int imageHeight) =>
        HighlightVisible && Highlight is { } highlight && Zoomed(highlight, imageWidth, imageHeight) is { } crop
            ? this with { SuggestedCrop = crop }
            : this;

    /// <summary>The crop that zooms to <paramref name="highlight"/>, unless it would keep nearly the whole screenshot.</summary>
    private static ImageRect? Zoomed(ImageRect highlight, int imageWidth, int imageHeight) =>
        ZoomToHighlight(highlight, imageWidth, imageHeight) is { } crop
        && crop.Width <= imageWidth * AutoZoomMaxShare && crop.Height <= imageHeight * AutoZoomMaxShare
            ? crop
            : null;

    /// <summary>JavaScript's <c>Math.round</c>: halves round up, so both sides of <see cref="ZoomToHighlight"/> agree.</summary>
    private static int RoundHalfUp(double value) => (int)Math.Floor(value + 0.5);
}
