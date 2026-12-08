using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Security;
using Nabu.Infrastructure.Workspaces;

namespace Nabu.UnitTests.Workspaces;

/// <summary>USR-03: the role matrix.</summary>
public sealed class WorkspacePermissionsTests
{
    [Fact]
    public void Owners_and_admins_manage_members_and_settings_editors_record()
    {
        foreach (var role in Enum.GetValues<WorkspaceRole>())
        {
            WorkspacePermissions.CanManageMembers(role).Should().Be(role >= WorkspaceRole.Admin);
            WorkspacePermissions.CanManageSettings(role).Should().Be(role >= WorkspaceRole.Admin);
            WorkspacePermissions.CanRecord(role).Should().Be(role >= WorkspaceRole.Editor);

            // USR-08: whoever receives a deactivated member's guides must be able to own them.
            WorkspacePermissions.CanReceiveContent(role).Should().Be(role >= WorkspaceRole.Editor);
        }
    }

    [Fact]
    public void Admins_grant_up_to_admin_and_never_touch_owners()
    {
        // USR-07: Guests can be invited now that their pages exist (M6).
        WorkspacePermissions.GrantableRoles(WorkspaceRole.Owner).Should().Equal(WorkspaceRole.Owner, WorkspaceRole.Admin, WorkspaceRole.Editor, WorkspaceRole.Viewer, WorkspaceRole.Guest);
        WorkspacePermissions.GrantableRoles(WorkspaceRole.Admin).Should().Equal(WorkspaceRole.Admin, WorkspaceRole.Editor, WorkspaceRole.Viewer, WorkspaceRole.Guest);
        WorkspacePermissions.GrantableRoles(WorkspaceRole.Editor).Should().BeEmpty();
        WorkspacePermissions.CanManage(WorkspaceRole.Admin, WorkspaceRole.Owner).Should().BeFalse();
        WorkspacePermissions.CanManage(WorkspaceRole.Admin, WorkspaceRole.Admin).Should().BeTrue();
        WorkspacePermissions.CanManage(WorkspaceRole.Owner, WorkspaceRole.Owner).Should().BeTrue();
        WorkspacePermissions.CanManage(WorkspaceRole.Editor, WorkspaceRole.Viewer).Should().BeFalse();
    }

    [Theory]
    [InlineData("  Acme \t Corp  ", "Acme Corp")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Workspace_names_are_tidied(string? input, string expected) =>
        WorkspaceService.CleanName(input).Should().Be(expected);

    [Fact]
    public void Secret_tokens_for_invitations_and_links_are_random_and_only_well_formed_tokens_are_hashed()
    {
        var (token, hash) = SecretTokens.Create();
        var (other, _) = SecretTokens.Create();

        token.Should().HaveLength(43).And.NotBe(other).And.MatchRegex("^[A-Za-z0-9_-]+$");
        SecretTokens.TryHash(token).Should().Equal(hash);
        SecretTokens.TryHash(null).Should().BeNull();
        SecretTokens.TryHash(token[..42]).Should().BeNull();
        SecretTokens.TryHash(token[..42] + "=").Should().BeNull();
    }
}
