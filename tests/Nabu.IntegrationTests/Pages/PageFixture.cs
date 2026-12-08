using System.Text.Json;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Pages;

/// <summary>
/// Class fixture for page tests (PAG-01 to PAG-05). Workspace "Acme": Olive (Owner), Ada (Admin), Ed, Eve and Nia
/// (Editors), Vic (Viewer); workspace "Globex": Mallory (Owner). Ed owns <see cref="Guide"/> in the shared folder
/// <see cref="Handbook"/>, which everyone in Acme can read, and <see cref="PayrollGuide"/> in the restricted folder
/// <see cref="Payroll"/>, which only he and the admins can see. <see cref="Page"/> is Ed's page in his personal space,
/// with a block of every kind and their files. Files and videos are limited to 1 MB, so the limits can be tested.
/// </summary>
public sealed class PageFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string PageTitle = "Expenses handbook";

    private readonly Dictionary<string, TestBrowser> _browsers = [];
    private readonly Dictionary<string, string> _tokens = [];

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString())
    {
        CaptureEmail = true,
        Settings = { ["Pages:MaxFileMegabytes"] = "1", ["Pages:MaxVideoMegabytes"] = "1" },
    };

    public Folder Handbook { get; private set; } = null!;

    public Folder Payroll { get; private set; } = null!;

    public SeededGuide Guide { get; private set; } = null!;

    public SeededGuide PayrollGuide { get; private set; } = null!;

    public SeededPage Page { get; private set; } = null!;

    public TestBrowser Browser(string email) => _browsers[email];

    /// <summary>A bearer client for a person, as an API client would call (fresh client each time).</summary>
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
        Factory.AllowExtension();
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, GuideFixture.Olive, GuideFixture.Acme);
        _browsers[GuideFixture.Olive] = owner;
        _browsers[GuideFixture.Ada] = await owner.AddMemberAsync(Factory, GuideFixture.Ada, WorkspaceRole.Admin);
        _browsers[GuideFixture.Ed] = await owner.AddMemberAsync(Factory, GuideFixture.Ed, WorkspaceRole.Editor);
        _browsers[GuideFixture.Eve] = await owner.AddMemberAsync(Factory, GuideFixture.Eve, WorkspaceRole.Editor);
        _browsers[GuideFixture.Nia] = await owner.AddMemberAsync(Factory, GuideFixture.Nia, WorkspaceRole.Editor);
        _browsers[GuideFixture.Vic] = await owner.AddMemberAsync(Factory, GuideFixture.Vic, WorkspaceRole.Viewer);

        await Factory.CreateOwnerOfNewWorkspaceAsync(GuideFixture.Mallory, GuideFixture.Globex);
        var mallory = new TestBrowser(Factory);
        (await mallory.SignInAsync(GuideFixture.Mallory)).StatusCode.Should().Be(System.Net.HttpStatusCode.Redirect);
        _browsers[GuideFixture.Mallory] = mallory;

        var acme = await Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var olive = await Factory.UserIdAsync(GuideFixture.Olive);
        Handbook = await Factory.CreateFolderAsync(acme, olive, "Handbook");
        Payroll = await Factory.CreateFolderAsync(acme, olive, "Payroll", restricted: true);
        Guide = await Factory.CreateGuideAsync(GuideFixture.Ed, "How to file an expense", Handbook.Id);
        PayrollGuide = await Factory.CreateGuideAsync(GuideFixture.Ed, "Run the payroll", Payroll.Id);

        var ed = Browser(GuideFixture.Ed);
        var page = await ed.CreatePageAsync(PageTitle);
        var pageId = page.Id();
        var heading = await ed.AddBlockAsync(pageId, "Heading", new { text = "Before you start" });
        var text = await ed.AddBlockAsync(pageId, "Text", new { html = "<p>Read this <strong>first</strong>.</p>" });
        var guide = await ed.AddBlockAsync(pageId, "Guide", new { guideId = Guide.Id });
        var image = await ed.UploadedAsync(pageId, await ed.AddBlockAsync(pageId, "Image", new { text = "The expenses form" }), GuideData.Screenshot(unique: true), "form.png", "image/png");
        var file = await ed.UploadedAsync(pageId, await ed.AddBlockAsync(pageId, "File"), "Policy"u8.ToArray(), "policy.txt", "text/plain");
        var video = await ed.UploadedAsync(pageId, await ed.AddBlockAsync(pageId, "Video"), PageApi.Mp4, "intro.mp4", "video/mp4");
        Page = new SeededPage(pageId, heading.Id(), text.Id(), guide.Id(), image.Id(), file.Id(), video.Id(), image);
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

/// <summary>Ed's page in his personal space, with a block of every kind.</summary>
public sealed record SeededPage(Guid Id, Guid HeadingId, Guid TextId, Guid GuideBlockId, Guid ImageId, Guid FileId, Guid VideoId, JsonElement Image);
