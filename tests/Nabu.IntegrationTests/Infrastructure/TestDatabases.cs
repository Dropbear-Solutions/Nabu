using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Nabu.Infrastructure.Data;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>
/// ADR 0023: the app runs as its own login, owner of its database and only able to add and read audit entries, as
/// in production. Provisions that for a test database (as an administrator) and returns the app's connection strings.
/// </summary>
public static class TestDatabases
{
    public static (string App, string Audit) Provision(string adminConnectionString)
    {
        var admin = new SqlConnectionStringBuilder(adminConnectionString);
        var database = admin.InitialCatalog;
        var login = "app_" + database;

        // Derived from the database name, so provisioning the same database again keeps the same password.
        var password = "N@bu-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(database)))[..24] + "-X1";
        var app = new SqlConnectionStringBuilder(adminConnectionString) { UserID = login, Password = password, InitialCatalog = database }.ConnectionString;
        var audit = new SqlConnectionStringBuilder(app) { InitialCatalog = database + "_audit" }.ConnectionString;
        new DatabaseProvisioner(NullLogger<DatabaseProvisioner>.Instance)
            .ProvisionAsync(adminConnectionString, app, audit, windowsLogin: null, CancellationToken.None)
            .GetAwaiter().GetResult();
        return (app, audit);
    }
}
