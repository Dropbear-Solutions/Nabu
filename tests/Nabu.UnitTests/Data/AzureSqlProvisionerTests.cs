using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Nabu.Infrastructure.Data;

namespace Nabu.UnitTests.Data;

/// <summary>
/// DEP-04 (ADR 0086): Nabu may sign in to Azure SQL as a Microsoft Entra identity (a managed identity, for example). The
/// provisioner needs the identity's name for that, and both of Nabu's connections must use the same identity: it says so
/// before it connects anywhere.
/// </summary>
public sealed class AzureSqlProvisionerTests
{
    private const string Server = "Server=tcp:nabu.database.windows.net,1433;Encrypt=True;Connect Timeout=1";
    private const string Admin = Server + ";Database=master;Authentication=Active Directory Default";
    private const string App = Server + ";Database=Nabu;Authentication=Active Directory Managed Identity";
    private const string Audit = Server + ";Database=NabuAudit;Authentication=Active Directory Managed Identity";

    private static Task ProvisionAsync(string app, string audit, string? appLogin) =>
        new DatabaseProvisioner(NullLogger<DatabaseProvisioner>.Instance).ProvisionAsync(Admin, app, audit, appLogin, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("Authentication=Active Directory Managed Identity", true)]
    [InlineData("Authentication=Active Directory Default", true)]
    [InlineData("Authentication=Active Directory Service Principal;User Id=x;Password=y", true)]
    [InlineData("User Id=nabu_app;Password=x", false)]
    [InlineData("Authentication=SqlPassword;User Id=nabu_app;Password=x", false)]
    [InlineData("Integrated Security=true", false)]
    public void A_connection_is_Entras_when_it_says_Active_Directory(string settings, bool entra) =>
        DatabaseProvisioner.IsEntra(new SqlConnectionStringBuilder(Server + ";Database=Nabu;" + settings)).Should().Be(entra);

    [Fact]
    public async Task An_Entra_identity_needs_its_name()
    {
        var act = () => ProvisionAsync(App, Audit, appLogin: null);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("set Database:AppLogin to the name of the identity");
    }

    [Fact]
    public async Task Both_connections_sign_in_as_the_same_identity()
    {
        var sqlAudit = Server + ";Database=NabuAudit;User Id=nabu_app;Password=N@bu-Passw0rd";

        var act = () => ProvisionAsync(App, sqlAudit, appLogin: "nabu-identity");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("must sign in as the same login");
    }
}
