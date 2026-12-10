using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// Class fixture for guide access tests. Workspace "Acme": Olive (Owner), Ada (Admin), Ed, Eve and Nia (Editors),
/// Vic (Viewer). Workspace "Globex": Mallory (Owner), who must never reach anything in Acme. Ed owns
/// <see cref="Guide"/>, shared with Eve (Edit) and Vic (View); Nia has no share.
/// </summary>
public sealed class GuideFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Acme = "Acme";
    public const string Globex = "Globex";
    public const string Olive = "owner@example.com";
    public const string Ada = "ada@example.com";
    public const string Ed = "ed@example.com";
    public const string Eve = "eve@example.com";
    public const string Nia = "nia@example.com";
    public const string Vic = "vic@example.com";
    public const string Mallory = "mallory@globex.example";

    private readonly Dictionary<string, TestBrowser> _browsers = [];
    private readonly Dictionary<string, string> _tokens = [];

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public SeededGuide Guide { get; private set; } = null!;

    private Guid? _exportOfEd;
    private Guid? _commentOfEd;

    /// <summary>The text of <see cref="CommentOfEdAsync"/>, which nobody else may change.</summary>
    public const string CommentOfEdBody = "Should the receipt be attached first?";

    /// <summary>A finished Markdown export of <see cref="Guide"/> that Ed asked for, made on first use.</summary>
    public async Task<Guid> ExportOfEdAsync()
    {
        if (_exportOfEd is null)
        {
            var ed = Browser(Ed);
            var (export, _, _) = await Exports.ExportAsync(Factory, ed.Client, () => ed.RequestExportAsync(Guide.Id, "Markdown"));
            _exportOfEd = export.Id;
        }

        return _exportOfEd.Value;
    }

    /// <summary>COL-01: an open thread Ed started on <see cref="Guide"/>'s first step, made on first use.</summary>
    public async Task<Guid> CommentOfEdAsync()
    {
        if (_commentOfEd is null)
        {
            var response = await Browser(Ed).SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{Guide.Id}/comments", new { body = CommentOfEdBody, stepId = Guide.ImageStepId });
            response.EnsureSuccessStatusCode();
            var created = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
            _commentOfEd = created.GetProperty("comment").GetProperty("id").GetGuid();
        }

        return _commentOfEd.Value;
    }

    /// <summary>The signed-in browser of a person in this fixture.</summary>
    public TestBrowser Browser(string email) => _browsers[email];

    /// <summary>A bearer client for a person, as the extension would call (fresh client each time).</summary>
    public async Task<HttpClient> BearerAsync(string email)
    {
        if (!_tokens.TryGetValue(email, out var token))
        {
            token = await Factory.AccessTokenAsync(Browser(email));
            _tokens[email] = token;
        }

        return Factory.BearerClient(token);
    }

    public async ValueTask InitializeAsync()
    {
        Factory.ServiceOverrides.Add(services => services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, TestClientAddress>());
        Factory.AllowExtension();
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, Olive, Acme);
        _browsers[Olive] = owner;
        _browsers[Ada] = await owner.AddMemberAsync(Factory, Ada, WorkspaceRole.Admin);
        _browsers[Ed] = await owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor);
        _browsers[Eve] = await owner.AddMemberAsync(Factory, Eve, WorkspaceRole.Editor);
        _browsers[Nia] = await owner.AddMemberAsync(Factory, Nia, WorkspaceRole.Editor);
        _browsers[Vic] = await owner.AddMemberAsync(Factory, Vic, WorkspaceRole.Viewer);

        await Factory.CreateOwnerOfNewWorkspaceAsync(Mallory, Globex);
        var mallory = new TestBrowser(Factory);
        (await mallory.SignInAsync(Mallory)).StatusCode.Should().Be(System.Net.HttpStatusCode.Redirect);
        _browsers[Mallory] = mallory;

        Guide = await Factory.CreateGuideAsync(Ed);
        await Factory.ShareAsync(Guide.Id, Eve, SharePermission.Edit);
        await Factory.ShareAsync(Guide.Id, Vic, SharePermission.View);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await Factory.DisposeAsync();
    }
}
