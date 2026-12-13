using Nabu.Core.Imports;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace Nabu.Infrastructure.Imports;

/// <summary>
/// EXP-10 (ADR 0090): reads a guide from a PDF as Scribe exports it ("Export to PDF"), with PdfPig: the words of each
/// page with their positions, sizes and links, and its pictures, for <see cref="PdfLayout"/> to put together. A
/// picture is kept as the file holds it when that is a JPEG, and as a PNG when PdfPig can decode it; other encodings
/// (JPEG 2000, JBIG2) cannot be read, and their steps are imported without a screenshot.
/// </summary>
internal static class ScribePdfReader
{
    /// <summary>
    /// Reads <paramref name="file"/>, a seekable stream of a PDF of at most <paramref name="maxPages"/> pages. A picture
    /// larger than <paramref name="maxImageBytes"/>, and any picture once <paramref name="maxTotalImageBytes"/> have been
    /// read, is kept without its data, as one that cannot be read.
    /// </summary>
    /// <exception cref="ImportFileException">The file is not a PDF that can be read, or it has too many pages.</exception>
    public static ImportedDocument Read(Stream file, int maxPages, long maxImageBytes, long maxTotalImageBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        PdfDocument document;
        try
        {
            document = PdfDocument.Open(file, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            throw new ImportFileException(ImportFileProblem.Unreadable, ex);
        }

        using (document)
        {
            if (document.IsEncrypted)
            {
                throw new ImportFileException(ImportFileProblem.Encrypted);
            }

            if (document.NumberOfPages > maxPages)
            {
                throw new ImportFileException(ImportFileProblem.TooManyPages);
            }

            try
            {
                var pages = new List<LayoutPage>();
                long read = 0;
                for (var number = 1; number <= document.NumberOfPages; number++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var page = document.GetPage(number);
                    var box = page.CropBox.Bounds;
                    var links = page.GetHyperlinks()
                        .Select(h => (h.Bounds, Href: ImportedText.WebAddress(h.Uri)))
                        .Where(h => h.Href is not null)
                        .ToList();

                    var words = page.GetWords(NearestNeighbourWordExtractor.Instance)
                        .Where(w => !string.IsNullOrWhiteSpace(w.Text))
                        .Select(w => new LayoutWord(
                            w.Text,
                            w.BoundingBox.Left - box.Left,
                            box.Top - w.BoundingBox.Top,
                            w.BoundingBox.Right - box.Left,
                            box.Top - w.BoundingBox.Bottom,
                            w.Letters.Count == 0 ? 0 : w.Letters.Max(l => l.PointSize),
                            links.FirstOrDefault(l => Contains(l.Bounds, w.BoundingBox.Centroid)).Href))
                        .ToList();

                    var images = new List<LayoutImage>();
                    foreach (var image in page.GetImages())
                    {
                        var data = BytesOf(image, maxImageBytes);
                        if (data is not null && read + data.Length > maxTotalImageBytes)
                        {
                            data = null;
                        }

                        read += data?.Length ?? 0;
                        images.Add(new LayoutImage(image.BoundingBox.Left - box.Left, box.Top - image.BoundingBox.Top, image.BoundingBox.Right - box.Left, box.Top - image.BoundingBox.Bottom, data));
                    }

                    pages.Add(new LayoutPage(box.Width, box.Height, words, images));
                }

                var title = document.Information.Title;
                return new ImportedDocument(ImportedGuide.Assemble(PdfLayout.Blocks(pages)), string.IsNullOrWhiteSpace(title) ? null : title.Trim());
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
                throw new ImportFileException(ImportFileProblem.Unreadable, ex);
            }
        }
    }

    /// <summary>The picture as a JPEG (as stored) or a PNG (decoded by PdfPig); null when neither can be had.</summary>
    private static byte[]? BytesOf(IPdfImage image, long maxImageBytes)
    {
        // A picture's declared size is checked before anything is decoded (decompression bombs): what it decodes to is
        // checked again, and re-encoded, by the image processor.
        if ((long)image.WidthInSamples * image.HeightInSamples > 60_000_000 || image.RawMemory.Length > maxImageBytes)
        {
            return null;
        }

        var raw = image.RawMemory.Span;
        if (raw.Length > 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
        {
            return raw.ToArray();
        }

        try
        {
            return image.TryGetPng(out var png) && png.LongLength <= maxImageBytes ? png : null;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    private static bool Contains(PdfRectangle rectangle, PdfPoint point) =>
        point.X >= rectangle.Left && point.X <= rectangle.Right && point.Y >= rectangle.Bottom && point.Y <= rectangle.Top;

    /// <summary>
    /// What PdfPig throws for a file it cannot read: its own exceptions, and what malformed input makes the parser
    /// run into (a bad index, a missing key, a cast that fails). Cancellation and running out of memory are not.
    /// </summary>
    private static bool IsUnreadable(Exception ex) =>
        ex is not (OperationCanceledException or OutOfMemoryException or ImportFileException)
        && (ex.GetType().Namespace?.StartsWith("UglyToad.PdfPig", StringComparison.Ordinal) == true
            || ex is InvalidOperationException or ArgumentException or IndexOutOfRangeException or KeyNotFoundException or InvalidCastException
                or FormatException or NullReferenceException or IOException or OverflowException or NotSupportedException
                or InvalidDataException or System.Xml.XmlException);
}
