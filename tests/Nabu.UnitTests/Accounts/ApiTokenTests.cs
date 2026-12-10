using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Accounts;

/// <summary>SEC-08 (ADR 0037): the format of personal access tokens and API keys, their hashes and their scopes.</summary>
public sealed class ApiTokenTests
{
    [Theory]
    [InlineData(ApiTokenKind.Personal, "nabu_pat_")]
    [InlineData(ApiTokenKind.WorkspaceKey, "nabu_key_")]
    public void A_new_token_is_its_prefix_and_43_base64url_characters_from_32_random_bytes(ApiTokenKind kind, string prefix)
    {
        var made = ApiTokenSecret.Create(kind);

        made.Token.Should().StartWith(prefix).And.HaveLength(prefix.Length + 43);
        made.Token[prefix.Length..].Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        Convert.FromBase64String(made.Token[prefix.Length..].Replace('-', '+').Replace('_', '/') + "=").Should().HaveCount(32);
        made.Prefix.Should().Be(made.Token[..13]).And.StartWith(prefix);
        made.Hash.Should().Equal(SHA256.HashData(Encoding.ASCII.GetBytes(made.Token)), "only SHA-256 of the whole token is stored");
        ApiTokenSecret.Create(kind).Token.Should().NotBe(made.Token);
    }

    [Theory]
    [InlineData(ApiTokenKind.Personal)]
    [InlineData(ApiTokenKind.WorkspaceKey)]
    public void A_well_formed_token_parses_to_its_kind_and_hash(ApiTokenKind kind)
    {
        var made = ApiTokenSecret.Create(kind);

        var parsed = ApiTokenSecret.TryParse(made.Token);

        parsed.Should().NotBeNull();
        parsed!.Kind.Should().Be(kind);
        parsed.Hash.Should().Equal(made.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nabu_pat_")]
    [InlineData("nabu_pat_tooShort")]
    [InlineData("nabu_pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("nabu_pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    [InlineData("nabu_pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("nabu_pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA ")]
    [InlineData("nabu_xyz_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("NABU_PAT_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJlc2lnbmF0dXJl")]
    public void Anything_else_is_not_a_token(string? value) =>
        ApiTokenSecret.TryParse(value).Should().BeNull();

    [Theory]
    [InlineData("nabu_pat_anything", true)]
    [InlineData("nabu_key_x", true)]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e30.c2ln", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Tokens_are_told_from_the_extensions_by_their_prefix(string? value, bool expected) =>
        ApiTokenSecret.HasTokenPrefix(value).Should().Be(expected);

    [Fact]
    public void Scopes_are_known_names_each_once_in_a_fixed_order()
    {
        ApiScopes.All.Select(s => s.Name).Should().Equal("guides:read", "guides:write", "pages:read", "pages:write", "sharing", "recordings:write", "audit:read", "admin");
        ApiScopes.Normalize(["sharing", "guides:read", "sharing", " guides:write ", "Admin", "workspace", null, ""])
            .Should().Equal("guides:read", "guides:write", "sharing");
        ApiScopes.Normalize(null).Should().BeEmpty();
        ApiScopes.Join(["guides:read", "sharing"]).Should().Be("guides:read sharing");
        ApiScopes.Split("sharing  guides:read retired:scope").Should().Equal("guides:read", "sharing");
        ApiScopes.IsKnown("recordings:write").Should().BeTrue();
        ApiScopes.IsKnown("Guides:Read").Should().BeFalse();
    }

    [Fact]
    public void The_admin_scope_is_named_admin_and_its_former_name_still_counts()
    {
        // SEC-08 (ADR 0084): the brief names it admin; tokens made or stored with workspace:admin keep it.
        ApiScopes.Normalize(["workspace:admin", "guides:read"]).Should().Equal("guides:read", "admin");
        ApiScopes.Normalize(["admin", " workspace:admin "]).Should().Equal("admin");
        ApiScopes.Split("guides:read workspace:admin").Should().Equal("guides:read", "admin");
        ApiScopes.IsKnown("admin").Should().BeTrue();
        ApiScopes.IsKnown("workspace:admin").Should().BeFalse("only the new name is listed, and endpoints declare it");
    }

    [Fact]
    public void Guide_scopes_and_page_scopes_are_kept_apart()
    {
        // SEC-08 (ADR 0084): a guide scope no longer stands in for a page scope, so a token made with the guide scopes
        // has only those; tokens made before were given the page scopes when Nabu was upgraded.
        ApiScopes.Normalize(["guides:read", "guides:write"]).Should().Equal("guides:read", "guides:write");
        ApiScopes.Split("pages:read").Should().Equal("pages:read");
    }

    [Theory]
    [InlineData("  Nightly   export ", "Nightly export")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void Names_are_trimmed_and_must_not_be_empty(string name, string? expected) =>
        ApiTokenService.CleanName(name).Should().Be(expected);

    [Fact]
    public void Names_are_at_most_100_characters() =>
        ApiTokenService.CleanName(new string('n', 101)).Should().BeNull();

    [Fact]
    public void A_token_reaches_only_endpoints_whose_scope_it_has()
    {
        var token = TokenPrincipal("guides:read", "sharing");

        token.FindApiTokenId().Should().NotBeNull();
        token.HasApiScope("guides:read").Should().BeTrue();
        token.HasApiScope("sharing").Should().BeTrue();
        token.HasApiScope("guides:write").Should().BeFalse();
        token.HasApiScope("recordings:write").Should().BeFalse();
    }

    [Fact]
    public void The_sign_in_cookie_and_the_extensions_tokens_are_not_limited_by_scopes()
    {
        var userId = Guid.NewGuid().ToString();
        var cookie = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "Identity.Application"));
        var extension = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId), new Claim("oi_scp", "nabu.api")], "OpenIddict.Validation.AspNetCore"));

        // A claim that looks like a token's, on another kind of sign-in, changes nothing.
        var forged = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ApiTokenClaims.TokenId, Guid.NewGuid().ToString())], "Identity.Application"));

        foreach (var principal in new[] { cookie, extension, forged })
        {
            principal.FindApiTokenId().Should().BeNull();
            principal.HasApiScope("guides:write").Should().BeTrue();
        }
    }

    private static ClaimsPrincipal TokenPrincipal(params string[] scopes) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(ApiTokenClaims.TokenId, Guid.NewGuid().ToString()),
                .. scopes.Select(s => new Claim(ApiTokenClaims.Scope, s)),
            ],
            ApiTokenAuthentication.Scheme));
}
