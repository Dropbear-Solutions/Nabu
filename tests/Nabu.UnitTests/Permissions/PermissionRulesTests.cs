using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;

namespace Nabu.UnitTests.Permissions;

/// <summary>
/// ADR 0025 (decided 2026-12-07): the permission rule for every role, ownership, grant and Restricted folder. Folder
/// tree used throughout: Top (unrestricted) &gt; Locked (Restricted) &gt; Inner (unrestricted), and items in Top,
/// Locked or Inner.
/// </summary>
public sealed class PermissionRulesTests
{
    private static readonly Guid Top = Guid.NewGuid();
    private static readonly Guid Locked = Guid.NewGuid();
    private static readonly Guid Inner = Guid.NewGuid();
    private static readonly Guid Item = Guid.NewGuid();

    public enum Place
    {
        InTop,
        InLocked,
        InInner,
    }

    public enum GrantOn
    {
        Nothing,
        TheItem,
        Top,
        Locked,
        Inner,
    }

    private static readonly WorkspaceRole?[] Roles = [null, WorkspaceRole.Guest, WorkspaceRole.Viewer, WorkspaceRole.Editor, WorkspaceRole.Admin, WorkspaceRole.Owner];

    public static TheoryData<WorkspaceRole?, bool, Place, GrantOn, AccessLevel, AccessLevel> Examples => new()
    {
        // Not a member: nothing, whatever ownership and grants say.
        { null, true, Place.InTop, GrantOn.TheItem, AccessLevel.Manage, AccessLevel.None },

        // Owners and Admins manage everything, Restricted folders included.
        { WorkspaceRole.Owner, false, Place.InLocked, GrantOn.Nothing, AccessLevel.None, AccessLevel.Manage },
        { WorkspaceRole.Admin, false, Place.InInner, GrantOn.Nothing, AccessLevel.None, AccessLevel.Manage },

        // Role defaults outside Restricted folders: Editors and Viewers read, Guests get nothing.
        { WorkspaceRole.Editor, false, Place.InTop, GrantOn.Nothing, AccessLevel.None, AccessLevel.View },
        { WorkspaceRole.Viewer, false, Place.InTop, GrantOn.Nothing, AccessLevel.None, AccessLevel.View },
        { WorkspaceRole.Guest, false, Place.InTop, GrantOn.Nothing, AccessLevel.None, AccessLevel.None },

        // A Restricted folder stops the role default, for everything below it too.
        { WorkspaceRole.Editor, false, Place.InLocked, GrantOn.Nothing, AccessLevel.None, AccessLevel.None },
        { WorkspaceRole.Viewer, false, Place.InInner, GrantOn.Nothing, AccessLevel.None, AccessLevel.None },

        // Grants are inherited downwards...
        { WorkspaceRole.Editor, false, Place.InTop, GrantOn.Top, AccessLevel.Edit, AccessLevel.Edit },
        { WorkspaceRole.Editor, false, Place.InInner, GrantOn.Locked, AccessLevel.Edit, AccessLevel.Edit },
        { WorkspaceRole.Editor, false, Place.InInner, GrantOn.Inner, AccessLevel.Manage, AccessLevel.Manage },

        // ...but never across a Restricted folder from above it.
        { WorkspaceRole.Editor, false, Place.InLocked, GrantOn.Top, AccessLevel.Manage, AccessLevel.None },
        { WorkspaceRole.Editor, false, Place.InInner, GrantOn.Top, AccessLevel.Edit, AccessLevel.None },

        // A grant on the item itself always counts.
        { WorkspaceRole.Editor, false, Place.InLocked, GrantOn.TheItem, AccessLevel.Edit, AccessLevel.Edit },
        { WorkspaceRole.Guest, false, Place.InInner, GrantOn.TheItem, AccessLevel.View, AccessLevel.View },

        // The owner manages their item, wherever it is.
        { WorkspaceRole.Editor, true, Place.InLocked, GrantOn.Nothing, AccessLevel.None, AccessLevel.Manage },

        // Viewers and Guests reach at most Comment, whatever they are given or own.
        { WorkspaceRole.Viewer, false, Place.InTop, GrantOn.Top, AccessLevel.Manage, AccessLevel.Comment },
        { WorkspaceRole.Viewer, true, Place.InTop, GrantOn.Nothing, AccessLevel.None, AccessLevel.Comment },
        { WorkspaceRole.Guest, false, Place.InLocked, GrantOn.Locked, AccessLevel.Edit, AccessLevel.Comment },
        { WorkspaceRole.Guest, false, Place.InTop, GrantOn.Top, AccessLevel.View, AccessLevel.View },

        // The highest source wins: the default View does not lower a grant, and a grant does not lower ownership.
        { WorkspaceRole.Editor, false, Place.InTop, GrantOn.TheItem, AccessLevel.Comment, AccessLevel.Comment },
        { WorkspaceRole.Editor, true, Place.InTop, GrantOn.TheItem, AccessLevel.View, AccessLevel.Manage },
    };

    [Theory]
    [MemberData(nameof(Examples))]
    public void Level_follows_role_ownership_grants_and_restricted_folders(WorkspaceRole? role, bool owner, Place place, GrantOn grantOn, AccessLevel grant, AccessLevel expected) =>
        PermissionRules.Resolve(Facts(role, owner, place, grantOn, grant)).Should().Be(expected);

    [Fact]
    public void A_deleted_item_is_nothing_for_everyone()
    {
        foreach (var role in Roles)
        {
            PermissionRules.Resolve(Facts(role, owner: true, Place.InTop, GrantOn.TheItem, AccessLevel.Manage) with { IsDeleted = true })
                .Should().Be(AccessLevel.None);
        }
    }

    /// <summary>No deny rules (ADR 0025): giving more never takes anything away, for any role, place or grant.</summary>
    [Fact]
    public void Adding_a_grant_never_lowers_anyone_s_level()
    {
        foreach (var (role, owner, place) in Combinations())
        {
            var without = PermissionRules.Resolve(Facts(role, owner, place, GrantOn.Nothing, AccessLevel.None));
            foreach (var grantOn in Enum.GetValues<GrantOn>())
            {
                foreach (var level in Enum.GetValues<AccessLevel>())
                {
                    ((int)PermissionRules.Resolve(Facts(role, owner, place, grantOn, level))).Should().BeGreaterThanOrEqualTo((int)without, $"{role} {owner} {place} {grantOn} {level}");
                }
            }
        }
    }

    [Fact]
    public void Nobody_ever_exceeds_what_their_role_allows()
    {
        foreach (var (role, owner, place) in Combinations())
        {
            foreach (var grantOn in Enum.GetValues<GrantOn>())
            {
                var level = PermissionRules.Resolve(Facts(role, owner, place, grantOn, AccessLevel.Manage));
                if (role is { } member)
                {
                    ((int)level).Should().BeLessThanOrEqualTo((int)PermissionRules.Cap(member));
                }
                else
                {
                    level.Should().Be(AccessLevel.None);
                }
            }
        }
    }

    [Theory]
    [InlineData(WorkspaceRole.Guest, Place.InTop, false)]
    [InlineData(WorkspaceRole.Viewer, Place.InTop, false)]
    [InlineData(WorkspaceRole.Editor, Place.InTop, true)]
    [InlineData(WorkspaceRole.Editor, Place.InLocked, false)]
    [InlineData(WorkspaceRole.Admin, Place.InLocked, true)]
    public void Editors_add_items_to_folders_outside_restricted_ones_and_where_they_can_edit(WorkspaceRole role, Place folder, bool expected)
    {
        var facts = FolderFacts(role, folder, grant: AccessLevel.None);
        PermissionRules.CanCreateIn(facts).Should().Be(expected);
    }

    [Fact]
    public void An_edit_grant_on_a_restricted_folder_lets_an_editor_add_to_it_but_not_a_viewer()
    {
        PermissionRules.CanCreateIn(FolderFacts(WorkspaceRole.Editor, Place.InLocked, AccessLevel.Edit)).Should().BeTrue();
        PermissionRules.CanCreateIn(FolderFacts(WorkspaceRole.Viewer, Place.InLocked, AccessLevel.Manage)).Should().BeFalse();
    }

    [Theory]
    [InlineData(WorkspaceRole.Owner, true)]
    [InlineData(WorkspaceRole.Admin, true)]
    [InlineData(WorkspaceRole.Editor, false)]
    [InlineData(WorkspaceRole.Guest, false)]
    public void Only_owners_and_admins_see_unredacted_originals(WorkspaceRole role, bool expected) =>
        PermissionRules.CanSeeOriginals(role).Should().Be(expected);

    [Theory]
    [InlineData(WorkspaceRole.Viewer, SharePermission.View)]
    [InlineData(WorkspaceRole.Editor, SharePermission.Edit)]
    [InlineData(WorkspaceRole.Admin, SharePermission.Edit)]
    public void The_role_caps_the_share_that_can_be_given(WorkspaceRole role, SharePermission max) =>
        GuidePermissions.MaxShare(role).Should().Be(max);

    [Theory]
    [InlineData(LinkAccess.Anyone, true, false, null, AccessLevel.View)]
    [InlineData(LinkAccess.Anyone, true, false, WorkspaceRole.Viewer, AccessLevel.View)]
    [InlineData(LinkAccess.Workspace, true, false, null, AccessLevel.None)]
    [InlineData(LinkAccess.Workspace, true, false, WorkspaceRole.Guest, AccessLevel.None)]
    [InlineData(LinkAccess.Workspace, true, false, WorkspaceRole.Viewer, AccessLevel.View)]
    [InlineData(LinkAccess.Workspace, true, false, WorkspaceRole.Owner, AccessLevel.View)]
    [InlineData(LinkAccess.Anyone, false, false, null, AccessLevel.None)]
    [InlineData(LinkAccess.Anyone, true, true, null, AccessLevel.None)]
    public void Share_links_only_ever_grant_viewing(LinkAccess access, bool active, bool deleted, WorkspaceRole? role, AccessLevel expected) =>
        GuidePermissions.ResolveLink(access, active, deleted, role).Should().Be(expected);

    private static IEnumerable<(WorkspaceRole? Role, bool Owner, Place Place)> Combinations() =>
        from role in Roles
        from owner in new[] { false, true }
        from place in Enum.GetValues<Place>()
        select (role, owner, place);

    private static IReadOnlyList<FolderNode> Chain(Place place) => place switch
    {
        Place.InTop => [new FolderNode(Top, false)],
        Place.InLocked => [new FolderNode(Top, false), new FolderNode(Locked, true)],
        _ => [new FolderNode(Top, false), new FolderNode(Locked, true), new FolderNode(Inner, false)],
    };

    private static PermissionFacts Facts(WorkspaceRole? role, bool owner, Place place, GrantOn grantOn, AccessLevel grant)
    {
        var grants = new Dictionary<Guid, AccessLevel>();
        var target = grantOn switch
        {
            GrantOn.TheItem => Item,
            GrantOn.Top => Top,
            GrantOn.Locked => Locked,
            GrantOn.Inner => Inner,
            _ => Guid.Empty,
        };
        var chain = Chain(place);
        if (grant != AccessLevel.None && (target == Item || chain.Any(f => f.Id == target)))
        {
            grants[target] = grant;
        }

        return new PermissionFacts(role, owner, chain, grants, Item);
    }

    private static PermissionFacts FolderFacts(WorkspaceRole role, Place folder, AccessLevel grant)
    {
        var chain = Chain(folder);
        var grants = grant == AccessLevel.None ? new Dictionary<Guid, AccessLevel>() : new Dictionary<Guid, AccessLevel> { [chain[^1].Id] = grant };
        return new PermissionFacts(role, false, chain, grants, chain[^1].Id);
    }
}
