using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Exports;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Guides;

/// <summary>EXP-01 on servers that cannot print: PDF export turned off, or Chromium missing.</summary>
public sealed class ExportSettingsTests(SqlServerFixture sql)
{
    private const string Owner = "owner@example.com";

    [Fact]
    public async Task With_pdf_export_turned_off_the_menu_offers_only_the_zip_formats()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Export:PdfEnabled"] = "false";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var guide = await factory.CreateGuideAsync(Owner);

        var page = await owner.OpenAsync($"/guides/{guide.Id}");
        page.QuerySelectorAll("[data-export-format]").Select(b => b.GetAttribute("data-export-format")).Should().Equal("Word", "Html", "Markdown", "Native");

        var refused = await owner.RequestExportAsync(guide.Id, "Pdf");
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("title").GetString()
            .Should().Be("PDF export is turned off on this server. Export to Word, HTML or Markdown instead.");
        (await owner.RequestExportAsync(guide.Id, "Markdown")).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Without_chromium_a_pdf_export_fails_at_once_with_a_reason_and_is_not_retried()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Export:ChromiumExecutablePath"] = "/nonexistent/chromium";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var guide = await factory.CreateGuideAsync(Owner);

        var accepted = await owner.RequestExportAsync(guide.Id, "Pdf");
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await factory.RunJobsAsync();
        (await factory.JobsAsync(ExportGuideJob.JobType)).Should().ContainSingle("the job gives up for good: trying again cannot help");

        var export = (await owner.Client.GetFromJsonAsync<ExportDto>(accepted.Headers.Location, TestContext.Current.CancellationToken))!;
        export.Status.Should().Be("Failed");
        export.FailureReason.Should().Be(PdfGuideExporter.Unavailable);
        export.DownloadUrl.Should().BeNull();
        var job = await GuideData.QueryAsync(factory, db => db.Jobs.SingleAsync(j => j.Type == ExportGuideJob.JobType, TestContext.Current.CancellationToken));
        job.Status.Should().Be(JobStatus.Succeeded, "the failure is the export's, recorded once; the job is not retried");
        job.Attempts.Should().Be(1);
        factory.Logs.AllText.Should().Contain("Chromium could not be started for PDF export");
        (await GuideData.QueryAsync(factory, db => db.ExportFiles.SingleAsync(e => e.Id == export.Id, TestContext.Current.CancellationToken))).BlobKey.Should().BeNull();

        // Markdown needs no browser and still works.
        var (markdown, _, _) = await Exports.ExportAsync(factory, owner.Client, () => owner.RequestExportAsync(guide.Id, "Markdown"));
        markdown.Status.Should().Be(nameof(ExportStatus.Succeeded));
    }
}
