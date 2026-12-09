using Microsoft.Extensions.Configuration;
using Nabu.Web.Configuration;

namespace Nabu.UnitTests.Configuration;

/// <summary>
/// ADR 0081: secrets from files such as Docker secrets (/run/secrets/Email__Smtp__Password). The brief allows secrets
/// only from environment variables, Docker secrets or user secrets, and docs/install.md shows Compose's secrets.
/// </summary>
public sealed class SecretFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nabu-secrets-" + Guid.NewGuid().ToString("N"));

    public SecretFilesTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Each_file_is_a_setting_named_after_it_with_double_underscores_between_sections()
    {
        File.WriteAllText(Path.Combine(_folder, "Email__Smtp__Password"), "smtp-secret\n");
        File.WriteAllText(Path.Combine(_folder, "AI__Default__ApiKey"), "sk-test");
        File.WriteAllText(Path.Combine(_folder, "entra_certificate.pfx"), "not a setting");

        var configuration = new ConfigurationManager();
        SecretFiles.Add(configuration, _folder).Should().Be(_folder);

        configuration["Email:Smtp:Password"].Should().Be("smtp-secret", "the line break an editor or echo adds is not part of it");
        configuration["AI:Default:ApiKey"].Should().Be("sk-test");
        configuration.AsEnumerable().Should().NotContain(s => s.Key.Contains("pfx", StringComparison.OrdinalIgnoreCase),
            "a file with a dot in its name, such as a certificate, is not a setting");
    }

    [Fact]
    public void A_file_overrides_settings_files_and_environment_variables_even_empty_ones_but_not_the_command_line()
    {
        File.WriteAllText(Path.Combine(_folder, "Email__Smtp__Password"), "from-file");
        File.WriteAllText(Path.Combine(_folder, "Storage__Encryption__Key"), "key-from-file");
        File.WriteAllText(Path.Combine(_folder, "Authentication__Microsoft__ClientSecret"), "secret-from-file");

        // As WebApplication.CreateBuilder orders them: appsettings*.json, environment variables, the command line.
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Email:Smtp:Password"] = "",
            ["Storage:Encryption:Key"] = "",
            ["Authentication:Microsoft:ClientSecret"] = "",
        });
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            // docker-compose.yml passes ${Email__Smtp__Password:-}: empty when .env leaves it out.
            ["Email:Smtp:Password"] = "",
            ["Storage:Encryption:Key"] = "key-from-environment",
        });
        configuration.AddCommandLine(["--Authentication:Microsoft:ClientSecret=secret-from-command-line"]);

        SecretFiles.Add(configuration, _folder);

        configuration["Email:Smtp:Password"].Should().Be("from-file");
        configuration["Storage:Encryption:Key"].Should().Be("key-from-file");
        configuration["Authentication:Microsoft:ClientSecret"].Should().Be("secret-from-command-line");
    }

    [Fact]
    public void The_folder_is_run_secrets_unless_a_setting_names_another_and_a_missing_one_is_no_error()
    {
        File.WriteAllText(Path.Combine(_folder, "Email__Smtp__Password"), "from-file");

        var named = new ConfigurationManager();
        named.AddInMemoryCollection(new Dictionary<string, string?> { [SecretFiles.PathSetting] = _folder });
        SecretFiles.Add(named).Should().Be(_folder);
        named["Email:Smtp:Password"].Should().Be("from-file");

        var missing = new ConfigurationManager();
        missing.AddInMemoryCollection(new Dictionary<string, string?> { [SecretFiles.PathSetting] = Path.Combine(_folder, "missing") });
        SecretFiles.Add(missing).Should().BeNull();
        missing["Email:Smtp:Password"].Should().BeNull();

        SecretFiles.DefaultPath.Should().Be("/run/secrets", "where Docker and Compose mount secrets");
    }
}
