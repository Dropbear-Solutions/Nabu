using Nabu.Core.Guides;
using Nabu.Infrastructure.Exports;

namespace Nabu.UnitTests.Exports;

/// <summary>Exported files are named after the guide, and the name is safe on every operating system.</summary>
public sealed class ExportFileNamesTests
{
    [Theory]
    [InlineData("Ordering a laptop", ExportFormat.Pdf, "Ordering a laptop.pdf")]
    [InlineData("Ordering a laptop", ExportFormat.Markdown, "Ordering a laptop (Markdown).zip")]
    [InlineData("Ordering a laptop", ExportFormat.Native, "Ordering a laptop.nabu.zip")]
    [InlineData("Ordering a laptop", ExportFormat.Html, "Ordering a laptop.html")]
    [InlineData("Ordering a laptop", ExportFormat.Word, "Ordering a laptop.docx")]
    [InlineData("Expenses: Q4/2026 <draft>?", ExportFormat.Pdf, "Expenses Q4 2026 draft.pdf")]
    [InlineData("..\\..\\etc\\passwd", ExportFormat.Pdf, "etc passwd.pdf")]
    [InlineData("  Tabs\tand\r\nnew lines  ", ExportFormat.Pdf, "Tabs and new lines.pdf")]
    [InlineData("Ends with dots...", ExportFormat.Pdf, "Ends with dots.pdf")]
    [InlineData("???", ExportFormat.Pdf, "Guide.pdf")]
    [InlineData("", ExportFormat.Native, "Guide.nabu.zip")]
    [InlineData("CON", ExportFormat.Pdf, "CON guide.pdf")]
    [InlineData("nul.txt", ExportFormat.Pdf, "nul.txt guide.pdf")]
    [InlineData("Café crème ☕", ExportFormat.Pdf, "Café crème ☕.pdf")]
    public void Names_follow_the_title(string title, ExportFormat format, string expected) =>
        ExportFileNames.For(title, format).Should().Be(expected);

    [Fact]
    public void Long_titles_are_cut_without_splitting_a_character()
    {
        var title = new string('a', 99) + "😀" + new string('b', 50);

        var name = ExportFileNames.BaseName(title);

        name.Should().Be(new string('a', 99));
        ExportFileNames.BaseName(new string('x', 300)).Should().HaveLength(100);
    }

    [Fact]
    public void Blob_keys_are_valid_and_kept_apart_from_guide_media()
    {
        var guideId = Guid.Parse("0193d5b0-0000-7000-8000-000000000001");
        var exportId = Guid.Parse("0193d5b0-0000-7000-8000-000000000002");

        ExportFileNames.BlobKey(guideId, exportId, ExportFormat.Pdf).Should().Be("exports/0193d5b0000070008000000000000001/0193d5b0000070008000000000000002.pdf");
        ExportFileNames.BlobKey(guideId, exportId, ExportFormat.Native).Should().EndWith(".zip");
        ExportFileNames.ContentType(ExportFormat.Pdf).Should().Be("application/pdf");
        ExportFileNames.ContentType(ExportFormat.Markdown).Should().Be("application/zip");
        ExportFileNames.BlobKey(guideId, exportId, ExportFormat.Html).Should().EndWith(".html");
        ExportFileNames.BlobKey(guideId, exportId, ExportFormat.Word).Should().EndWith(".docx");
        ExportFileNames.ContentType(ExportFormat.Html).Should().Be("text/html");
        ExportFileNames.ContentType(ExportFormat.Word).Should().Be("application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        Enum.GetValues<ExportFormat>().Should().AllSatisfy(f => ExportFileNames.For("A", f).Should().StartWith("A"), "every format has a file name");
    }
}
