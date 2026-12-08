using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>SEC-17 and acceptance criterion 4: the password policy comes from configuration and is shown and enforced identically.</summary>
public sealed class PasswordPolicyTests(SqlServerFixture sql)
{
    [Fact]
    public async Task A_required_length_of_16_is_shown_and_enforced()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        factory.Settings["Identity:Password:RequiredLength"] = "16";
        factory.Settings["Authentication:LocalAccounts:AllowSelfRegistration"] = "true";
        using var owner = new TestBrowser(factory);
        await owner.OpenAsync("/Setup");

        // Shown: the rule list and the JSON that the jQuery check reads.
        var list = owner.Page!.QuerySelector("[data-password-rules]")!;
        list.TextContent.Should().Contain("At least 16 characters");
        using (var rules = JsonDocument.Parse(list.GetAttribute("data-password-rules")!))
        {
            rules.RootElement.GetProperty("requiredLength").GetInt32().Should().Be(16);
        }

        // Enforced on the server: 15 characters fail, 16 succeed.
        await owner.SubmitAndFollowAsync("main form", SetupForm(factory, "Fifteen-chars-1"));
        owner.Messages().Should().Contain("at least 16 characters");
        var response = await owner.SubmitAsync("main form", SetupForm(factory, "Sixteen-chars-12"));
        TestBrowser.Location(response).Should().Be("/");

        // The same policy applies to self-registration, invitations, resets and password changes.
        using var visitor = new TestBrowser(factory);
        await visitor.OpenAsync("/Account/Register");
        visitor.Page!.QuerySelector("[data-password-rules]")!.TextContent.Should().Contain("At least 16 characters");
        var link = await owner.InviteAsync(factory, "invitee@example.com", Core.Workspaces.WorkspaceRole.Editor);
        await visitor.OpenAsync(link);
        visitor.Page!.QuerySelector("[data-password-rules]")!.TextContent.Should().Contain("At least 16 characters");
    }

    [Fact]
    public async Task Guessable_passwords_are_turned_down_wherever_a_password_is_set_and_there_are_no_composition_rules()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        using var owner = new TestBrowser(factory);
        await owner.OpenAsync("/Setup");

        // NFR-09 (ADR 0073, ASVS 6.2.5): length only; no upper case, digits or symbols required.
        var list = owner.Page!.QuerySelector("[data-password-rules]")!;
        list.QuerySelectorAll("li").Select(li => li.GetAttribute("data-rule")).Should().Equal("Length", "UniqueChars");
        owner.Page!.QuerySelector("#password-rules-help")!.TextContent.Should().Contain("Nabu turns down common passwords");

        // ASVS 6.2.4 and 6.2.11: common passwords, patterns and the person's own name are turned down.
        await owner.SubmitAndFollowAsync("main form", SetupForm(factory, "Password2024!"));
        owner.Messages().Should().Contain("This password is too easy to guess: it is a common password");
        await owner.SubmitAndFollowAsync("main form", SetupForm(factory, "1qaz2wsx3edc4rfv"));
        owner.Messages().Should().Contain("This password is too easy to guess: it is a common password");
        await owner.SubmitAndFollowAsync("main form", SetupForm(factory, "OliveOwner1234"));
        owner.Messages().Should().Contain("it is mostly your name, your email address or the name of this site");

        var response = await owner.SubmitAsync("main form", SetupForm(factory, "tangerine otter violin"));
        TestBrowser.Location(response).Should().Be("/");

        // The same check when the password changes.
        await owner.OpenAsync("/Account/ChangePassword");
        await owner.SubmitAndFollowAsync("main form", new Dictionary<string, string?>
        {
            ["Input.CurrentPassword"] = "tangerine otter violin",
            ["Input.NewPassword"] = "Summer2025!!",
            ["Input.ConfirmPassword"] = "Summer2025!!",
        });
        owner.Messages().Should().Contain("This password is too easy to guess");
    }

    [Fact]
    public async Task A_password_hashed_with_fewer_iterations_is_hashed_again_when_its_owner_signs_in()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        using (var setup = new TestBrowser(factory))
        {
            await setup.SetupOwnerAsync(factory);
        }

        // As an install before v1.0 stored it: PBKDF2-HMAC-SHA512 with ASP.NET Identity's 100,000 iterations.
        var old = new PasswordHasher<NabuUser>(Options.Create(new PasswordHasherOptions { IterationCount = 100_000 }))
            .HashPassword(new NabuUser(), AccountScenarios.Password);
        await GuideData.ExecuteAsync(factory, db => db.Users.ExecuteUpdateAsync(set => set.SetProperty(u => u.PasswordHash, old), TestContext.Current.CancellationToken));
        (await IterationsAsync(factory)).Should().Be(100_000);

        using var browser = new TestBrowser(factory);
        TestBrowser.Location(await browser.SignInAsync("owner@example.com")).Should().Be("/");

        (await IterationsAsync(factory)).Should().Be(PasswordHashing.IterationCount);
        using var again = new TestBrowser(factory);
        TestBrowser.Location(await again.SignInAsync("owner@example.com")).Should().Be("/", "the new hash checks the same password");
    }

    /// <summary>The iteration count in the owner's ASP.NET Identity v3 hash (big-endian, after the format byte and the PRF).</summary>
    private static async Task<int> IterationsAsync(NabuAppFactory factory)
    {
        var hash = await GuideData.QueryAsync(factory, db => db.Users.Select(u => u.PasswordHash!).SingleAsync(TestContext.Current.CancellationToken));
        return BinaryPrimitives.ReadInt32BigEndian(Convert.FromBase64String(hash).AsSpan(5, 4));
    }

    [Theory]
    [InlineData("6")]
    [InlineData("7")]
    public async Task A_required_length_below_8_stops_startup_with_a_clear_error(string length)
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Identity:Password:RequiredLength"] = length;

        var start = () => factory.Server;

        start.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain($"Identity:Password:RequiredLength is {length}; it must be at least 8.");
    }

    private static Dictionary<string, string?> SetupForm(NabuAppFactory factory, string password) => new()
    {
        ["Input.SetupCode"] = factory.SetupCode(),
        ["Input.WorkspaceName"] = "Acme",
        ["Input.DisplayName"] = "Olive Owner",
        ["Input.Email"] = "owner@example.com",
        ["Input.Password"] = password,
        ["Input.ConfirmPassword"] = password,
    };
}
