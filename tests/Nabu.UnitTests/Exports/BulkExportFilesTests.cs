using System.IO.Compression;
using System.Text;
using Nabu.Core.Guides;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Localization;

namespace Nabu.UnitTests.Exports;

/// <summary>LIB-09 (ADR 0032): the files of a bulk export, and the names of the guides inside its zip.</summary>
public sealed class BulkExportFilesTests
{
    private static readonly Guid BulkActionId = Guid.Parse("0193d5b0-0000-7000-8000-0000000000b1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Names_in_the_zip_are_unique_whatever_their_case()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        BulkExportFiles.UniqueName(used, "Expenses", ".pdf").Should().Be("Expenses.pdf");
        BulkExportFiles.UniqueName(used, "EXPENSES", ".pdf").Should().Be("EXPENSES (2).pdf");
        BulkExportFiles.UniqueName(used, "expenses", ".pdf").Should().Be("expenses (3).pdf");
        BulkExportFiles.UniqueName(used, "Expenses (2)", ".pdf").Should().Be("Expenses (2) (2).pdf", "the name a guide was given before is taken");
        BulkExportFiles.UniqueName(used, "Expenses", ".nabu.zip").Should().Be("Expenses.nabu.zip");
    }

    [Fact]
    public void Files_live_under_exports_bulk_with_valid_keys()
    {
        BulkExportFiles.PartKey(BulkActionId, 7, ExportFormat.Markdown).Should().Be($"exports/bulk/{BulkActionId:N}/007.zip");
        BulkExportFiles.PartKey(BulkActionId, 499, ExportFormat.Pdf).Should().Be($"exports/bulk/{BulkActionId:N}/499.pdf");
        BulkExportFiles.PartKey(BulkActionId, 8, ExportFormat.Word).Should().Be($"exports/bulk/{BulkActionId:N}/008.docx");
        BulkExportFiles.PartKey(BulkActionId, 9, ExportFormat.Html).Should().Be($"exports/bulk/{BulkActionId:N}/009.html");
        BulkExportFiles.ZipKey(BulkActionId).Should().Be($"exports/bulk/{BulkActionId:N}.zip");
        BlobKeys.IsValid(BulkExportFiles.ZipKey(BulkActionId)).Should().BeTrue();
    }

    [Theory]
    [InlineData(ExportFormat.Markdown, "Guides 2026-12-07 (Markdown).zip")]
    [InlineData(ExportFormat.Pdf, "Guides 2026-12-07 (PDF).zip")]
    [InlineData(ExportFormat.Native, "Guides 2026-12-07 (Nabu guide files).zip")]
    [InlineData(ExportFormat.Html, "Guides 2026-12-07 (HTML).zip")]
    [InlineData(ExportFormat.Word, "Guides 2026-12-07 (Word).zip")]
    public void The_zip_is_named_after_the_day_and_the_format(ExportFormat format, string expected) =>
        BulkExportFiles.FileName(format, new DateTime(2026, 12, 7, 23, 59, 0, DateTimeKind.Utc), new NeutralStringLocalizer()).Should().Be(expected);

    [Fact]
    public async Task A_markdown_export_is_unpacked_into_a_folder_of_its_own()
    {
        var part = Zip(("guide.md", "# Expenses\n"), ("images/step-001.png", "png"), ("../outside.txt", "no"), ("/rooted.txt", "no"));

        var entries = await PackAsync(ExportFormat.Markdown, ("Expenses", part), ("expenses", part));

        entries.Keys.Should().Equal(
            "Expenses/guide.md",
            "Expenses/images/step-001.png",
            "expenses (2)/guide.md",
            "expenses (2)/images/step-001.png");
        entries["Expenses/guide.md"].Should().Be("# Expenses\n");
    }

    [Theory]
    [InlineData(ExportFormat.Pdf, ".pdf")]
    [InlineData(ExportFormat.Native, ".nabu.zip")]
    [InlineData(ExportFormat.Word, ".docx")]
    [InlineData(ExportFormat.Html, ".html")]
    public async Task Pdfs_documents_pages_and_guide_files_go_in_as_they_are(ExportFormat format, string extension)
    {
        var part = Encoding.UTF8.GetBytes("the guide's own file");

        var entries = await PackAsync(format, ("Expenses", part), ("Expenses", part));

        entries.Keys.Should().Equal("Expenses" + extension, "Expenses (2)" + extension);
        entries.Values.Should().AllBe("the guide's own file");
    }

    private static async Task<Dictionary<string, string>> PackAsync(ExportFormat format, params (string Name, byte[] Content)[] parts)
    {
        var work = Directory.CreateTempSubdirectory("nabu-bulk-test-");
        try
        {
            using var output = new MemoryStream();
            await using (var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, Ct))
            {
                var writer = new BulkExportZip(zip, format, work.FullName, DateTime.UtcNow);
                foreach (var (name, content) in parts)
                {
                    await writer.AddAsync(name, new MemoryStream(content), Ct);
                }
            }

            using var archive = new ZipArchive(new MemoryStream(output.ToArray()), ZipArchiveMode.Read);
            return archive.Entries.ToDictionary(e => e.FullName, e =>
            {
                using var reader = new StreamReader(e.Open());
                return reader.ReadToEnd();
            });
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return output.ToArray();
    }
}
