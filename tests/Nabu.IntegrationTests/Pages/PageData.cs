using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Pages;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Pages;

/// <summary>PAG-01: pages made as the page service makes them, for tests about who owns what.</summary>
internal static class PageData
{
    /// <summary>A page of <paramref name="ownerId"/> from the SOP template, in their personal space when no folder is named.</summary>
    public static async Task<Guid> CreatePageAsync(this NabuAppFactory factory, Guid workspaceId, Guid ownerId, string title, Guid? folderId = null, WorkspaceRole role = WorkspaceRole.Editor)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<PageService>()
            .CreateAsync(workspaceId, ownerId, role, title, folderId, PageTemplates.Sop, TestContext.Current.CancellationToken);
        created.Succeeded.Should().BeTrue(created.Error);
        return created.Value!.Id;
    }
}
