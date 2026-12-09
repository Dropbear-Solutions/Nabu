using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.KeyPerFile;
using Microsoft.Extensions.FileProviders;

namespace Nabu.Web.Configuration;

/// <summary>
/// Secrets from files, such as Docker secrets (ADR 0081; the v1 brief: secrets come only from environment variables,
/// Docker secrets or user-secrets). Each file in the secrets folder is one setting, named after the file with
/// <c>__</c> between sections, as for environment variables: <c>/run/secrets/Email__Smtp__Password</c> holds
/// <c>Email:Smtp:Password</c>. A trailing line break is ignored. Files whose names contain a dot (a certificate such
/// as <c>entra_certificate.pfx</c>, which a setting points to by its path) are not settings and are left alone.
/// </summary>
/// <remarks>
/// The folder is <c>/run/secrets</c>, where Docker and Docker Compose put secrets, unless <c>SecretFiles:Path</c> names
/// another (for example a folder only the IIS site's identity can read). A missing folder is no error. A file overrides
/// <c>appsettings*.json</c>, user secrets and environment variables (Compose gives every secret setting an empty
/// environment variable when .env leaves it out); command-line arguments still override a file.
/// </remarks>
public static class SecretFiles
{
    public const string DefaultPath = "/run/secrets";

    public const string PathSetting = "SecretFiles:Path";

    /// <summary>Adds the secrets folder to <paramref name="configuration"/>; returns the folder it read, if it exists.</summary>
    public static string? Add(IConfigurationBuilder configuration, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        path ??= (configuration as IConfiguration)?[PathSetting] is { Length: > 0 } setting ? setting : DefaultPath;
        var exists = Directory.Exists(path);
        var source = new KeyPerFileConfigurationSource
        {
            FileProvider = exists ? new PhysicalFileProvider(Path.GetFullPath(path)) : null,
            Optional = true,
            IgnoreCondition = name => name.Contains('.', StringComparison.Ordinal),
        };

        var sources = configuration.Sources;
        var commandLine = sources.Select((s, i) => (s, i)).FirstOrDefault(x => x.s is CommandLineConfigurationSource);
        if (commandLine.s is not null)
        {
            sources.Insert(commandLine.i, source);
        }
        else
        {
            configuration.Add(source);
        }

        return exists ? path : null;
    }
}
