using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>An audit entry with its details, as the audit database holds it (ADR 0023).</summary>
public sealed record AuditRecord(string Action, Guid? WorkspaceId, Guid? ActorUserId, string TargetType, IReadOnlyDictionary<string, string> Details);

/// <summary>USR-08: people, tokens and folders for the deactivation tests, and what a deactivation left behind.</summary>
public static class DeactivationData
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A new person with a confirmed account and a membership of <paramref name="workspaceId"/>, signed in to a browser of their own.</summary>
    public static async Task<(Guid Id, TestBrowser Browser)> SignedInMemberAsync(this NabuAppFactory factory, Guid workspaceId, string email, WorkspaceRole role)
    {
        var id = await factory.AddMemberAsync(workspaceId, email, role);
        var browser = new TestBrowser(factory);
        (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect, $"{email} should be able to sign in");
        return (id, browser);
    }

    /// <summary>Makes an existing person a member of another workspace too.</summary>
    public static Task JoinAsync(this NabuAppFactory factory, Guid workspaceId, Guid userId, WorkspaceRole role) =>
        GuideData.ExecuteAsync(factory, db =>
        {
            db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = workspaceId, UserId = userId, Role = role, JoinedUtc = DateTime.UtcNow });
            return Task.CompletedTask;
        });

    /// <summary>Deactivates someone from the members page of <paramref name="admin"/>'s workspace, giving their content to <paramref name="receiverId"/>.</summary>
    public static async Task<HttpResponseMessage> DeactivateAsync(this TestBrowser admin, Guid userId, Guid receiverId)
    {
        ArgumentNullException.ThrowIfNull(admin);
        await admin.OpenAsync("/Workspace/Members");
        return await admin.SubmitAsync("form[action*='handler=Deactivate']", new Dictionary<string, string?>
        {
            ["userId"] = userId.ToString(),
            ["receiverId"] = receiverId.ToString(),
        });
    }

    /// <summary>Presses Reactivate next to <paramref name="email"/> in the list of deactivated members.</summary>
    public static async Task<HttpResponseMessage> ReactivateAsync(this TestBrowser admin, string email)
    {
        ArgumentNullException.ThrowIfNull(admin);
        await admin.OpenAsync("/Workspace/Members");
        return await admin.SubmitAsync(admin.FormNear("form[action*='handler=Reactivate']", email));
    }

    /// <summary>The alerts the members page shows now (after a change, the message about it).</summary>
    public static async Task<string> MembersPageMessagesAsync(this TestBrowser admin)
    {
        ArgumentNullException.ThrowIfNull(admin);
        await admin.OpenAsync("/Workspace/Members");
        return admin.Messages();
    }

    /// <summary>A membership as stored, deactivated or not; null when there is none.</summary>
    public static Task<WorkspaceMember?> MembershipAsync(this NabuAppFactory factory, Guid workspaceId, Guid userId) =>
        GuideData.QueryAsync(factory, db => db.WorkspaceMembers.IncludingDeactivated().AsNoTracking().SingleOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId, Ct));

    public static Task<NabuUser> AccountAsync(this NabuAppFactory factory, Guid userId) =>
        GuideData.QueryAsync(factory, db => db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, Ct));

    /// <summary>A person's level on an item, as every page and endpoint asks (ADR 0025), in a fresh scope.</summary>
    public static async Task<AccessLevel> LevelAsync(this NabuAppFactory factory, Guid userId, ItemRef item)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPermissionService>().GetLevelAsync(userId, item, Ct);
    }

    /// <summary>A person's level on an item in the trash, as the trash page asks (LIB-08).</summary>
    public static async Task<AccessLevel> LevelIgnoringTrashAsync(this NabuAppFactory factory, Guid userId, ItemRef item)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IPermissionService>().GetLevelsIgnoringTrashAsync(userId, [item], Ct))[item];
    }

    /// <summary>Makes a folder as <paramref name="userId"/> would in the library, so they get Manage on it (ADR 0026).</summary>
    public static async Task<Guid> MakeFolderAsync(this NabuAppFactory factory, Guid workspaceId, Guid userId, WorkspaceRole role, string name, Guid? parentId = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<FolderCommands>().CreateAsync(workspaceId, userId, role, parentId, name, Ct);
        result.Outcome.Should().Be(LibraryOutcome.Done, result.Error);
        return result.FolderId!.Value;
    }

    /// <summary>The grants a person holds in a workspace, by item.</summary>
    public static Task<List<Grant>> GrantsOfAsync(this NabuAppFactory factory, Guid workspaceId, Guid userId) =>
        GuideData.QueryAsync(factory, db => db.Grants.AsNoTracking()
            .Where(g => g.WorkspaceId == workspaceId && g.PrincipalType == PrincipalType.User && g.PrincipalId == userId)
            .ToListAsync(Ct));

    /// <summary>The statuses of the person's extension authorizations and tokens (SEC-09).</summary>
    public static Task<List<string>> ExtensionStatusesAsync(this NabuAppFactory factory, Guid userId)
    {
        var subject = userId.ToString();
        return GuideData.QueryAsync(factory, db => db.Database.SqlQuery<string>(
            $"SELECT [Status] AS [Value] FROM [OpenIddictAuthorizations] WHERE [Subject] = {subject} UNION ALL SELECT [Status] AS [Value] FROM [OpenIddictTokens] WHERE [Subject] = {subject}")
            .ToListAsync(Ct));
    }

    /// <summary>Signs the extension in for the person signed in to <paramref name="browser"/> (SEC-09: code and PKCE); returns both tokens.</summary>
    public static async Task<(string Access, string Refresh)> ExtensionSignInAsync(this NabuAppFactory factory, TestBrowser browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var authorize = await browser.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = "nabu-extension",
            ["redirect_uri"] = ExtensionTokens.RedirectUri,
            ["response_type"] = "code",
            ["scope"] = "openid offline_access profile email nabu.api",
            ["state"] = "state",
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        }));
        authorize.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var code = QueryHelpers.ParseQuery(authorize.Headers.Location!.Query)["code"].ToString();
        code.Should().NotBeEmpty();
        var tokens = await TokenAsync(factory, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "nabu-extension",
            ["code"] = code,
            ["redirect_uri"] = ExtensionTokens.RedirectUri,
            ["code_verifier"] = verifier,
        });
        tokens.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await tokens.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!);
    }

    /// <summary>Asks for new tokens with a refresh token, as the extension does when its access token expires.</summary>
    public static Task<HttpResponseMessage> RefreshAsync(this NabuAppFactory factory, string refreshToken) =>
        TokenAsync(factory, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "nabu-extension",
            ["refresh_token"] = refreshToken,
        });

    /// <summary>A GET as the extension makes it: a bearer token, and the workspace in the header when given.</summary>
    public static async Task<HttpResponseMessage> BearerGetAsync(this NabuAppFactory factory, string accessToken, string url, Guid? workspaceId = null)
    {
        using var client = factory.BearerClient(accessToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        if (workspaceId is { } id)
        {
            request.Headers.Add("X-Nabu-Workspace", id.ToString());
        }

        return await client.SendAsync(request, Ct);
    }

    /// <summary>
    /// A request with exactly these cookies (a copy of a browser's), without keeping what the response sets, so a test
    /// can present the same session again after the server has told the browser to drop it.
    /// </summary>
    public static async Task<HttpResponseMessage> WithCookiesAsync(this NabuAppFactory factory, string cookies, HttpMethod method, string url, Guid? workspaceId = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = TestBrowser.BaseAddress, AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Relative));
        request.Headers.Add("Cookie", cookies);
        if (workspaceId is { } id)
        {
            request.Headers.Add("X-Nabu-Workspace", id.ToString());
        }

        return await client.SendAsync(request, Ct);
    }

    /// <summary>A GET with the browser's cookies, naming the workspace in the header when given.</summary>
    public static Task<HttpResponseMessage> ApiGetAsync(this TestBrowser browser, string url, Guid? workspaceId = null)
    {
        ArgumentNullException.ThrowIfNull(browser);
        return browser.SendJsonAsync(HttpMethod.Get, url, antiforgery: false, headers: workspaceId is { } id ? new Dictionary<string, string> { ["X-Nabu-Workspace"] = id.ToString() } : null);
    }

    /// <summary>The SignalR negotiation the export and bulk action pages start with, with the browser's cookies.</summary>
    public static Task<HttpResponseMessage> NegotiateAsync(this TestBrowser browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        return browser.Client.PostAsync(new Uri("/hubs/exports/negotiate?negotiateVersion=1", UriKind.Relative), content: null, Ct);
    }

    /// <summary>The audit entries about <paramref name="targetId"/> once the outbox is delivered, read as the server's administrator.</summary>
    public static async Task<List<AuditRecord>> AuditAsync(this NabuAppFactory factory, Guid targetId)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await factory.RunJobsAsync();
        var audit = new SqlConnectionStringBuilder(factory.ConnectionString) { InitialCatalog = new SqlConnectionStringBuilder(factory.AppConnectionStrings.Audit).InitialCatalog };
        await using var connection = new SqlConnection(audit.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            "SELECT [Action], [WorkspaceId], [ActorUserId], [TargetType], [DetailsJson] FROM [AuditEntries] WHERE [TargetId] = @id ORDER BY [OccurredUtc]",
            connection);
        command.Parameters.AddWithValue("@id", targetId);
        var rows = new List<AuditRecord>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            var details = reader.IsDBNull(4) ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4))!;
            rows.Add(new AuditRecord(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3),
                details));
        }

        return rows;
    }

    private static async Task<HttpResponseMessage> TokenAsync(NabuAppFactory factory, Dictionary<string, string> form)
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = TestBrowser.BaseAddress, AllowAutoRedirect = false, HandleCookies = false });
        return await client.PostAsync(new Uri("/connect/token", UriKind.Relative), new FormUrlEncodedContent(form), Ct);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
