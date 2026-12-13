using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Storage;
using Nabu.UnitTests.Storage;

namespace Nabu.UnitTests.Configuration;

/// <summary>
/// DEP-09, NFR-09 (ADR 0087): with Backup:MlKemPublicKeyPath set, a key that cannot be used (or a system without
/// ML-KEM) stops the backup before anything is written. Runs with and without ML-KEM.
/// </summary>
public sealed class BackupSealingSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task A_key_that_cannot_be_used_stops_the_backup_before_anything_is_written()
    {
        var backups = Path.Combine(_dir.Path, "backups");
        var options = new BackupOptions { Path = backups, MlKemPublicKeyPath = Path.Combine(_dir.Path, "lost.pem") };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Admin"] = "Server=nowhere.invalid;Database=master",
            ["ConnectionStrings:Default"] = "Server=nowhere.invalid;Database=Nabu",
            ["ConnectionStrings:Audit"] = "Server=nowhere.invalid;Database=NabuAudit",
        }).Build();

        // Nothing past the key is reached: no database, store or SQL Server is needed.
        var service = new BackupService(
            configuration, Options.Create(options), Options.Create(new StorageOptions()), null!, null!, null!, null!, NullLoggerFactory.Instance, NullLogger<BackupService>.Instance);

        var backup = () => service.BackupAsync(TestContext.Current.CancellationToken);

        (await backup.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(MLKem.IsSupported
            ? $"Backup:MlKemPublicKeyPath is '{options.MlKemPublicKeyPath}', but there is no such file."
            : $"Backup:MlKemPublicKeyPath is set, but {MlKemKeys.NotSupportedMessage}");
        Directory.Exists(backups).Should().BeFalse();
    }

    [Fact]
    public void Without_ML_KEM_a_sealed_backup_cannot_be_restored_and_says_why()
    {
        Assert.SkipWhen(MLKem.IsSupported, "This system has ML-KEM.");

        var load = () => new BackupOptions { MlKemPrivateKeyPath = "key.pem" }.LoadPrivateKey(null);

        load.Should().Throw<InvalidOperationException>().WithMessage($"Backup:MlKemPrivateKeyPath is set, but {MlKemKeys.NotSupportedMessage}");
    }

    [Fact]
    public void No_private_key_set_is_none_and_both_forms_are_refused()
    {
        new BackupOptions().LoadPrivateKey(null).Should().BeNull();
        new BackupOptions().SealsBackups.Should().BeFalse();

        var both = () => new BackupOptions { MlKemPrivateKeyPath = "key.pem", MlKemPrivateKey = "c2VjcmV0" }.LoadPrivateKey(null);

        both.Should().Throw<InvalidOperationException>().WithMessage("Set Backup:MlKemPrivateKeyPath or Backup:MlKemPrivateKey, not both.");
    }
}
