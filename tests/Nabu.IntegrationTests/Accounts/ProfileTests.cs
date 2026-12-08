using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>USR-01: name, picture, time zone and language.</summary>
public sealed class ProfileTests(OwnerFixture app) : IClassFixture<OwnerFixture>
{
    [Fact]
    public async Task People_update_their_name_time_zone_and_language()
    {
        using var member = await app.Owner.AddMemberAsync(app.Factory, "profile@example.com", WorkspaceRole.Editor, "Pat");
        await member.OpenAsync("/Account/Profile");

        var response = await member.SubmitAsync("#profile-form", new Dictionary<string, string?>
        {
            ["Input.DisplayName"] = "Patricia",
            ["Input.TimeZone"] = "Europe/Paris",
            ["Input.Culture"] = "fr-FR",
        });
        TestBrowser.Location(response).Should().Be("/Account/Profile");

        var page = await member.OpenAsync("/Account/Profile");
        page.QuerySelector("nav")!.TextContent.Should().Contain("Patricia", "the sign-in cookie is refreshed");
        page.QuerySelector("select[name='Input.TimeZone'] option[selected]")!.GetAttribute("value").Should().Be("Europe/Paris");
        page.QuerySelector("select[name='Input.Culture'] option[selected]")!.GetAttribute("value").Should().Be("fr-FR");
    }

    [Fact]
    public async Task Unknown_time_zones_and_languages_are_refused()
    {
        using var member = await app.Owner.AddMemberAsync(app.Factory, "bad-profile@example.com", WorkspaceRole.Viewer);
        await member.OpenAsync("/Account/Profile");

        await member.SubmitAndFollowAsync("#profile-form", new Dictionary<string, string?>
        {
            ["Input.DisplayName"] = "Bad",
            ["Input.TimeZone"] = "Mars/Olympus_Mons",
            ["Input.Culture"] = "xx-XX",
        });

        member.Messages().Should().Contain("Choose a time zone from the list").And.Contain("Choose a language from the list");
    }

    [Fact]
    public async Task Pictures_are_cropped_square_and_replaced_cleanly()
    {
        using var member = await app.Owner.AddMemberAsync(app.Factory, "avatar@example.com", WorkspaceRole.Viewer);
        await member.OpenAsync("/Account/Profile");

        await member.SubmitAsync("form[action*='handler=Avatar']", file: ("avatar", "me.png", TestImages.Png(600, 300), "image/png"));
        var page = await member.OpenAsync("/Account/Profile");
        var src = page.QuerySelector("img.avatar")!.GetAttribute("src")!;
        var image = await member.GetAsync(src);
        image.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var decoded = SkiaSharp.SKBitmap.Decode(await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)))
        {
            (decoded.Width, decoded.Height).Should().Be((256, 256));
        }

        var firstKey = await AvatarKeyAsync("avatar@example.com");
        await member.SubmitAsync("form[action*='handler=RemoveAvatar']");
        (await AvatarKeyAsync("avatar@example.com")).Should().BeNull();
        (await app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(firstKey!, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    private async Task<string?> AvatarKeyAsync(string email)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Users.Where(u => u.Email == email).Select(u => u.AvatarBlobKey).SingleAsync(TestContext.Current.CancellationToken);
    }
}

/// <summary>SEC-11: pages that take uploads are rate-limited per user.</summary>
public sealed class UploadRateLimitTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Too_many_upload_posts_get_429()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["RateLimiting:UploadPermitLimit"] = "2";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            await owner.OpenAsync("/Account/Profile");
            var response = await owner.SubmitAsync("form[action*='handler=Avatar']", file: ("avatar", "me.png", TestImages.Png(64, 64), "image/png"));
            statuses.Add(response.StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.Redirect, HttpStatusCode.Redirect, HttpStatusCode.TooManyRequests);
    }
}
