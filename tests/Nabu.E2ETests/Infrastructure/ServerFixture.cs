namespace Nabu.E2ETests.Infrastructure;

/// <summary>Class fixture: one server with a fresh database per test class.</summary>
public class ServerFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public NabuServer Server { get; private set; } = null!;

    /// <summary>The redirect URI the extension under test signs in with, or null for web-only tests.</summary>
    protected virtual string? ExtensionRedirectUri => null;

    public ValueTask InitializeAsync()
    {
        Server = new NabuServer(sql.NewDatabaseConnectionString(), ExtensionRedirectUri);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A server that accepts sign-ins from the test build of the extension.</summary>
public sealed class ExtensionServerFixture(SqlServerFixture sql) : ServerFixture(sql)
{
    protected override string? ExtensionRedirectUri =>
        $"https://{File.ReadAllText(Path.Combine(Paths.ExtensionBuild(), "extension-id.txt")).Trim()}.chromiumapp.org/";
}

/// <summary>CAP-19: a server that accepts sign-ins from the extension in Firefox.</summary>
public sealed class FirefoxServerFixture(SqlServerFixture sql) : ServerFixture(sql)
{
    protected override string? ExtensionRedirectUri => Firefox.RedirectUri;
}
