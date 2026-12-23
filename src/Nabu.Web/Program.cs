using Nabu.Infrastructure.Data;
using Nabu.Web;

if (args.Contains("--healthcheck"))
{
    return await HealthProbe.RunAsync();
}

// NFR-09 (ADR 0087): "--post-quantum-check" says whether ML-KEM is available here, with no settings or database.
if (args.Contains("--post-quantum-check"))
{
    Console.WriteLine(Nabu.Web.Security.PostQuantumSupport.Describe());
    return Nabu.Web.Security.PostQuantumSupport.IsAvailable ? 0 : 1;
}

// NFR-09 (ADR 0087): "keys new-ml-kem <private-key-file> <public-key-file>" writes a new ML-KEM-768 key pair for
// post-quantum encryption at rest. It needs no settings or database.
if (args.Length >= 2 && args[0] == "keys" && args[1] == "new-ml-kem")
{
    return await Nabu.Web.Configuration.KeyCommands.NewMlKemAsync(args[2..], Console.Out);
}

var builder = WebApplication.CreateBuilder(args);

// ADR 0081: secrets can also come from files, such as Docker secrets in /run/secrets (Email__Smtp__Password and so on).
Nabu.Web.Configuration.SecretFiles.Add(builder.Configuration);

// ADR 0023: "db provision" creates the databases, Nabu's own login and the audit database's permissions, with an
// administrator's connection (ConnectionStrings:Admin) that the running server is never given. Docker Compose runs it
// before every start; it is safe to run again.
if (args.Length >= 2 && args[0] == "db" && args[1] == "provision")
{
    using var loggers = LoggerFactory.Create(logging => logging.AddConfiguration(builder.Configuration.GetSection("Logging")).AddSimpleConsole(o => o.SingleLine = true));
    var log = loggers.CreateLogger("Nabu.Provisioning");
    try
    {
        await new DatabaseProvisioner(loggers.CreateLogger<DatabaseProvisioner>()).ProvisionAsync(builder.Configuration, CancellationToken.None);
        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.SqlClient.SqlException)
    {
        log.LogCritical("Provisioning failed: {Message}", ex.Message);
        return 1;
    }
}

builder.AddNabuWeb();
var app = builder.Build();

// SEC-03 (ADR 0036): "user reset-2fa <email>" turns off two-factor sign-in for someone who has lost both their phone and
// their recovery codes. Only someone who can run commands on the server can do this; the web has no such button.
if (args.Length >= 2 && args[0] == "user" && args[1] == "reset-2fa")
{
    return await Nabu.Web.Accounts.TwoFactorReset.RunAsync(app.Services, args.Length >= 3 ? args[2] : null, Console.Out);
}

// NFR-09 (ADR 0073): "user sign-out <email>" and "user sign-out --all --yes" end sign-ins, for the server's operator.
if (args.Length >= 2 && args[0] == "user" && args[1] == "sign-out")
{
    return await Nabu.Web.Accounts.SignOutCommand.RunAsync(app.Services, args[2..], Console.Out);
}

// ADM-09 (ADRs 0044, 0075): "user export <email> [<file>]" and "user erase <email> --yes", for the server's operator.
if (args.Length >= 2 && args[0] == "user" && args[1] == "export")
{
    await using var output = Console.OpenStandardOutput();
    return await Nabu.Web.Accounts.PersonalDataCommands.ExportAsync(app.Services, args.Length >= 3 ? args[2] : null, args.Length >= 4 ? args[3] : null, output, Console.Error);
}

if (args.Length >= 2 && args[0] == "user" && args[1] == "erase")
{
    return await Nabu.Web.Accounts.PersonalDataCommands.EraseAsync(app.Services, args.Length >= 3 ? args[2] : null, args.Contains("--yes"), Console.Out);
}

// DEP-09 (ADR 0051): "backup" and "restore <name> --yes", with the administrator's connection, as "db provision".
if (args.Length >= 1 && args[0] == "backup")
{
    return await Nabu.Web.Configuration.BackupCommands.BackupAsync(app.Services, Console.Out);
}

if (args.Length >= 1 && args[0] == "restore")
{
    return await Nabu.Web.Configuration.BackupCommands.RestoreAsync(app.Services, args, Console.Out);
}

// NFR-08: "jobs list [--all]" shows background work that failed for good; "jobs retry <id>" and "jobs retry --failed
// --yes" put it back in the queue, for the running server's workers to take.
if (args.Length >= 2 && args[0] == "jobs" && args[1] == "list")
{
    return await Nabu.Web.Configuration.JobCommands.ListAsync(app.Services, args[2..], Console.Out);
}

if (args.Length >= 2 && args[0] == "jobs" && args[1] == "retry")
{
    return await Nabu.Web.Configuration.JobCommands.RetryAsync(app.Services, args[2..], Console.Out);
}

// DEP-06 (ADR 0050): "storage migrate --to AzureBlob" (or LocalDisk) copies every stored file to the other store.
if (args.Length >= 2 && args[0] == "storage" && args[1] == "migrate")
{
    return await Nabu.Web.Configuration.StorageCommands.MigrateAsync(app.Services, args, Console.Out);
}

// EXP-08 (ADR 0051): "workspace export <slug> <file>" and "workspace import <file> --owner <email> [--name <name> |
// --into <slug>]", with the server's own connection, while it runs.
if (args.Length >= 2 && args[0] == "workspace" && args[1] == "export")
{
    return await Nabu.Web.Configuration.WorkspaceCommands.ExportAsync(app.Services, args, Console.Out);
}

if (args.Length >= 2 && args[0] == "workspace" && args[1] == "import")
{
    return await Nabu.Web.Configuration.WorkspaceCommands.ImportAsync(app.Services, args, Console.Out);
}

// SEC-20 (ADR 0091): "honey-traps list", "unblock <email or IP address>", "new-token" and "test".
if (args.Length >= 1 && args[0] == "honey-traps")
{
    return await Nabu.Web.HoneyTraps.HoneyTrapCommands.RunAsync(app.Services, args[1..], Console.Out);
}

// DEP-05: "--migrate-only" applies pending migrations and exits, for installs that set Database__AutoMigrate=false.
if (args.Contains("--migrate-only"))
{
    await app.Services.GetRequiredService<DatabaseMigrator>().MigrateAsync(CancellationToken.None);
    return 0;
}

await app.InitialiseAsync();
app.UseNabuPipeline();
await app.RunAsync();
return 0;

/// <summary>Entry point, exposed for WebApplicationFactory in the integration tests.</summary>
public partial class Program;
