using System.Text.RegularExpressions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Workspaces;

namespace Nabu.UnitTests.Workspaces;

/// <summary>USR-11 (ADR 0034): slugs made from workspace names, and the addresses library and admin pages move to.</summary>
public sealed partial class WorkspaceSlugTests
{
    [Theory]
    [InlineData("Acme", "acme")]
    [InlineData("Acme Expenses", "acme-expenses")]
    [InlineData("  Café   Ünïcode  ", "cafe-unicode")]
    [InlineData("Straße & Söhne", "strasse-sohne")]
    [InlineData("Ærø Ølstue", "aero-olstue")]
    [InlineData("Łódź Œuvre", "lodz-oeuvre")]
    [InlineData("Bob's Team", "bobs-team")]
    [InlineData("Bob’s Team", "bobs-team")]
    [InlineData("Team 42 — Ops/QA", "team-42-ops-qa")]
    [InlineData("Ｆｕｌｌ ｗｉｄｔｈ", "full-width")]
    [InlineData("--Acme--", "acme")]
    [InlineData("Sales Отдел продаж", "sales")]
    [InlineData("Отдел продаж", WorkspaceSlugs.Fallback)]
    [InlineData("日本の会社", WorkspaceSlugs.Fallback)]
    [InlineData("!!!", WorkspaceSlugs.Fallback)]
    [InlineData("", WorkspaceSlugs.Fallback)]
    [InlineData("   ", WorkspaceSlugs.Fallback)]
    [InlineData(null, WorkspaceSlugs.Fallback)]
    public void Names_give_slugs_of_lower_case_letters_digits_and_hyphens(string? name, string expected)
    {
        var slug = WorkspaceSlugs.FromName(name);

        slug.Should().Be(expected);
        slug.Should().MatchRegex(SafeSlug());
    }

    [Fact]
    public void Long_names_are_cut_to_leave_room_for_a_suffix_without_a_trailing_hyphen()
    {
        var name = string.Join(' ', Enumerable.Repeat("Department", 10));

        var slug = WorkspaceSlugs.FromName(name);

        slug.Should().Be("department-department-department-department", "the name is cut between words");
        slug.Length.Should().BeLessThanOrEqualTo(WorkspaceSlugs.StemMaxLength);
        WorkspaceSlugs.FromName(new string('a', 100)).Should().Be(new string('a', WorkspaceSlugs.StemMaxLength), "a single long word is cut where it must be");
        WorkspaceSlugs.Candidates(slug).Take(1000).Should().OnlyContain(c => c.Length <= Workspace.SlugMaxLength && SafeSlug().IsMatch(c));
    }

    [Fact]
    public void A_taken_slug_gets_a_numbered_suffix()
    {
        WorkspaceSlugs.Candidates("acme").Take(4).Should().Equal("acme", "acme-2", "acme-3", "acme-4");
    }

    [Fact]
    public void Reserved_words_always_get_a_suffix()
    {
        foreach (var word in WorkspaceSlugs.Reserved)
        {
            WorkspaceSlugs.Candidates(word).First().Should().Be(word + "-2");
        }

        WorkspaceSlugs.Candidates(WorkspaceSlugs.FromName("New")).First().Should().Be("new-2");
    }

    [Theory]
    [InlineData("", "w/{slug}")]
    [InlineData("trash", "w/{slug}/trash")]
    [InlineData("Workspace/Members", "w/{slug}/members")]
    [InlineData("Workspace/Settings", "w/{slug}/settings")]
    [InlineData("Workspace/Tags", "w/{slug}/tags")]
    [InlineData("Workspace/Teams", "w/{slug}/teams")]
    [InlineData("Workspace/Teams/{teamId:guid?}", "w/{slug}/teams/{teamId:guid?}")]
    public void Library_and_admin_pages_move_under_their_workspace(string template, string expected) =>
        WorkspaceRoutes.Move(template).Should().Be(expected);

    [Theory]
    [InlineData("/Index", true)]
    [InlineData("/Trash", true)]
    [InlineData("/Workspace/Members", true)]
    [InlineData("/Workspace/Teams", true)]
    [InlineData("/Guides/Viewer", false)]
    [InlineData("/Guides/Editor", false)]
    [InlineData("/Links/Guide", false)]
    [InlineData("/Account/Profile", false)]
    [InlineData("/Setup/Index", false)]
    [InlineData(null, false)]
    public void Guide_share_link_and_account_pages_keep_their_addresses(string? page, bool moves) =>
        WorkspaceRoutes.IsWorkspacePage(page).Should().Be(moves);

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SafeSlug();
}
