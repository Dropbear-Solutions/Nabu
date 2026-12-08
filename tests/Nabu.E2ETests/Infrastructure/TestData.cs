using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using SkiaSharp;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>Data the end-to-end tests put straight into the server, for what is not under test.</summary>
internal static class TestData
{
    /// <summary>A screenshot-like PNG: a coloured header bar and rows of "text" on white.</summary>
    public static byte[] Screenshot(SKColor colour, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var bar = new SKPaint { Color = colour };
            canvas.DrawRect(0, 0, width, height / 10f, bar);
            using var text = new SKPaint { Color = SKColors.DimGray };
            for (var y = height / 5; y < height - 20; y += 40)
            {
                canvas.DrawRect(width / 20f, y, width * 0.6f, 12, text);
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The ID of a user and of the (first) workspace they belong to.</summary>
    public static async Task<(Guid UserId, Guid WorkspaceId)> MemberAsync(NabuServer server, string email)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var user = await db.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        var workspace = await db.WorkspaceMembers.Where(m => m.UserId == user).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        return (user, workspace);
    }

    /// <summary>
    /// Adds <paramref name="account"/> (confirmed, with its password) to the workspace of <paramref name="inviterEmail"/>,
    /// as an accepted invitation would. Does nothing if the account exists already (tests that share a server).
    /// </summary>
    public static async Task AddMemberAsync(NabuServer server, string inviterEmail, TestAccount account, WorkspaceRole role)
    {
        var (_, workspace) = await MemberAsync(server, inviterEmail);
        await using var scope = server.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = await users.FindByEmailAsync(account.Email);
        if (user is null)
        {
            user = new NabuUser { UserName = account.Email, Email = account.Email, EmailConfirmed = true, DisplayName = account.DisplayName };
            var created = await users.CreateAsync(user, account.Password);
            created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Description)));
        }

        await scope.ServiceProvider.GetRequiredService<WorkspaceService>().AddMemberAsync(workspace, user.Id, role, TestContext.Current.CancellationToken);
    }
}
