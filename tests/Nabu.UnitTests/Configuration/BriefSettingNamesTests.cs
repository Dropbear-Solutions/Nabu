using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Privacy;
using Nabu.Infrastructure.Storage;
using Nabu.Web.Observability;

namespace Nabu.UnitTests.Configuration;

/// <summary>
/// The v1 brief's names for storage, telemetry and OCR settings (DEP-06, DEP-10, PRV-10). The old names keep working,
/// and win while they are set, because appsettings.json ships the new names with their defaults.
/// </summary>
public sealed class BriefSettingNamesTests
{
    [Fact]
    public void The_local_disk_folder_comes_from_LocalDisk_RootPath_or_the_old_RootPath()
    {
        Storage().RootPath.Should().Be("data/blobs");
        Storage(("Storage:LocalDisk:RootPath", "/data/blobs")).RootPath.Should().Be("/data/blobs");
        Storage(("Storage:LocalDisk:RootPath", "/data/blobs"), ("Storage:RootPath", "D:\\Nabu\\blobs")).RootPath
            .Should().Be("D:\\Nabu\\blobs", "an upgraded server keeps its files where they are");
        Storage(("Storage:RootPath", "")).RootPath.Should().Be("data/blobs", "an empty old name is not set");
    }

    [Fact]
    public void Azure_Blob_takes_AccountUrl_or_the_old_ServiceUri_with_the_servers_identity()
    {
        var account = Storage(("Storage:Provider", "AzureBlob"), ("Storage:AzureBlob:AccountUrl", "https://new.blob.core.windows.net"));
        account.AzureBlob.Address.Should().Be("https://new.blob.core.windows.net");
        account.AzureBlob.UseManagedIdentity.Should().BeTrue("the server's identity is the default, with no secret");
        IsValid(account).Should().BeTrue();

        var old = Storage(("Storage:Provider", "AzureBlob"), ("Storage:AzureBlob:AccountUrl", "https://new.blob.core.windows.net"), ("Storage:AzureBlob:ServiceUri", "https://old.blob.core.windows.net"));
        old.AzureBlob.Address.Should().Be("https://old.blob.core.windows.net");

        var noIdentity = Storage(("Storage:Provider", "AzureBlob"), ("Storage:AzureBlob:AccountUrl", "https://new.blob.core.windows.net"), ("Storage:AzureBlob:UseManagedIdentity", "false"));
        IsValid(noIdentity).Should().BeFalse("without the server's identity a connection string is needed");
        noIdentity.AzureBlob.ConnectionString = "UseDevelopmentStorage=true";
        IsValid(noIdentity).Should().BeTrue();
    }

    [Fact]
    public void Telemetry_reads_the_new_section_and_the_old_OpenTelemetry_one()
    {
        TelemetryOptions.Read(Config()).Should().BeEquivalentTo(new TelemetryOptions { Enabled = false, OtlpEndpoint = "", ServiceName = "nabu" });

        var current = TelemetryOptions.Read(Config(("Telemetry:Enabled", "true"), ("Telemetry:OtlpEndpoint", "http://collector:4317"), ("Telemetry:ServiceName", "nabu-eu")));
        (current.Enabled, current.OtlpEndpoint, current.ServiceName).Should().Be((true, "http://collector:4317", "nabu-eu"));

        var old = TelemetryOptions.Read(Config(("Telemetry:Enabled", "false"), ("Telemetry:ServiceName", "nabu"), ("OpenTelemetry:Enabled", "true"), ("OpenTelemetry:ServiceName", "nabu-us")));
        (old.Enabled, old.ServiceName).Should().Be((true, "nabu-us"), "an upgraded server keeps sending what it sent");

        var act = () => TelemetryOptions.Read(Config(("Telemetry:OtlpEndpoint", "collector:4317")));
        act.Should().Throw<InvalidOperationException>().WithMessage("*Telemetry:OtlpEndpoint*");
    }

    [Fact]
    public void Old_names_in_use_are_listed_for_the_start_up_warning()
    {
        OldSettingNames.InUse(Config(("Storage:LocalDisk:RootPath", "/data/blobs"), ("Telemetry:Enabled", "true"))).Should().BeEmpty();
        OldSettingNames.InUse(Config(("Storage:RootPath", "/srv/nabu"), ("OpenTelemetry:Enabled", "false")))
            .Should().BeEquivalentTo([("Storage:RootPath", "Storage:LocalDisk:RootPath"), ("OpenTelemetry:Enabled", "Telemetry:Enabled")]);
    }

    [Fact]
    public void The_shipped_appsettings_use_only_the_new_names()
    {
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();
        OldSettingNames.InUse(shipped).Should().BeEmpty("a fresh install has nothing to warn about");
        shipped["Webhooks:AllowPrivateNetworkTargets"].Should().Be("False");
        shipped["Redaction:Ocr:Engine"].Should().Be("Tesseract");
        shipped["Authentication:LocalAccounts:Require2fa"].Should().Be("False");
    }

    [Theory]
    [InlineData("None")]
    [InlineData("none")]
    [InlineData("CloudVision")]
    public void OCR_is_off_with_engine_None_or_an_unknown_engine(string engine)
    {
        using var ocr = new TesseractOcrEngine(Options.Create(new OcrOptions { Engine = engine }), NullLogger<TesseractOcrEngine>.Instance);
        ocr.IsAvailable.Should().BeFalse();
    }

    [Fact]
    public void OCR_is_off_when_TessdataPath_names_a_missing_folder()
    {
        var missing = Path.Combine(Path.GetTempPath(), "nabu-no-tessdata-" + Guid.NewGuid().ToString("N"));
        using var ocr = new TesseractOcrEngine(Options.Create(new OcrOptions { TessdataPath = missing }), NullLogger<TesseractOcrEngine>.Instance);
        ocr.IsAvailable.Should().BeFalse();
    }

    private static StorageOptions Storage(params (string Key, string Value)[] settings) =>
        Config(settings).GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();

    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build();

    private static bool IsValid(object options) =>
        Validator.TryValidateObject(options, new ValidationContext(options), [], validateAllProperties: true);
}
