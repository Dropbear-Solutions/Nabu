using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;
using NSubstitute;

namespace Nabu.UnitTests.Accounts;

/// <summary>SEC-17: the rules shown and checked by Nabu match ASP.NET Identity's PasswordValidator exactly.</summary>
public sealed class PasswordRulesTests
{
    private static readonly PasswordRules Default = new(12, 4, RequireDigit: true, RequireLowercase: true, RequireUppercase: true, RequireNonAlphanumeric: false);

    [Fact]
    public void Describes_only_the_rules_that_are_on()
    {
        // The pages word each rule in the reader's language (_PasswordRules.cshtml); the order is the policy's.
        Default.Describe().Should().Equal(PasswordRule.Length, PasswordRule.UniqueChars, PasswordRule.Lowercase, PasswordRule.Uppercase, PasswordRule.Digit);
        new PasswordRules(8, 1, false, false, false, true).Describe().Should().Equal(PasswordRule.Length, PasswordRule.NonAlphanumeric);
    }

    [Theory]
    [InlineData("Correct-Horse-42", new PasswordRule[0])]
    [InlineData("short1A", new[] { PasswordRule.Length })]
    [InlineData("aaaaaaaaaaaA1", new[] { PasswordRule.UniqueChars })]
    [InlineData("ALLUPPERCASE12", new[] { PasswordRule.Lowercase })]
    [InlineData("alllowercase12", new[] { PasswordRule.Uppercase })]
    [InlineData("NoDigitsHereAtAll", new[] { PasswordRule.Digit })]
    [InlineData("              ", new[] { PasswordRule.Length, PasswordRule.UniqueChars, PasswordRule.Lowercase, PasswordRule.Uppercase, PasswordRule.Digit })]
    public void Reports_unmet_rules(string password, PasswordRule[] expected) =>
        Default.Unmet(password).Should().Equal(expected);

    [Fact]
    public void Non_ascii_letters_count_as_symbols_like_in_identity()
    {
        var rules = new PasswordRules(8, 1, false, false, false, RequireNonAlphanumeric: true);
        rules.Unmet("abcdefgh").Should().Equal(PasswordRule.NonAlphanumeric);
        rules.Unmet("abcdefgé").Should().BeEmpty();
    }

    [Fact]
    public async Task Agrees_with_identity_for_thousands_of_random_policies_and_passwords()
    {
        var random = new Random(20261206);
        const string alphabet = "aZ09xY!-_ é中\tßÅ";
        var validator = new PasswordValidator<NabuUser>();

        for (var i = 0; i < 3000; i++)
        {
            var options = new PasswordOptions
            {
                RequiredLength = random.Next(0, 14),
                RequiredUniqueChars = random.Next(0, 6),
                RequireDigit = random.Next(2) == 0,
                RequireLowercase = random.Next(2) == 0,
                RequireUppercase = random.Next(2) == 0,
                RequireNonAlphanumeric = random.Next(2) == 0,
            };
            var password = new string([.. Enumerable.Range(0, random.Next(0, 16)).Select(_ => alphabet[random.Next(alphabet.Length)])]);

            var identity = await validator.ValidateAsync(Manager(options), new NabuUser(), password);
            var expected = identity.Errors.Select(e => Map(e.Code)).ToHashSet();

            IdentityPolicy.ToRules(options).Unmet(password).Should().BeEquivalentTo(expected, $"password '{password}' with {Describe(options)}");
        }
    }

    private static UserManager<NabuUser> Manager(PasswordOptions password) => new(
        Substitute.For<IUserStore<NabuUser>>(),
        Options.Create(new IdentityOptions { Password = password }),
        new PasswordHasher<NabuUser>(),
        [],
        [],
        new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(),
        null!,
        NullLogger<UserManager<NabuUser>>.Instance);

    private static PasswordRule Map(string code) => code switch
    {
        nameof(IdentityErrorDescriber.PasswordTooShort) => PasswordRule.Length,
        nameof(IdentityErrorDescriber.PasswordRequiresUniqueChars) => PasswordRule.UniqueChars,
        nameof(IdentityErrorDescriber.PasswordRequiresDigit) => PasswordRule.Digit,
        nameof(IdentityErrorDescriber.PasswordRequiresLower) => PasswordRule.Lowercase,
        nameof(IdentityErrorDescriber.PasswordRequiresUpper) => PasswordRule.Uppercase,
        nameof(IdentityErrorDescriber.PasswordRequiresNonAlphanumeric) => PasswordRule.NonAlphanumeric,
        _ => throw new InvalidOperationException(code),
    };

    private static string Describe(PasswordOptions o) =>
        $"length {o.RequiredLength}, unique {o.RequiredUniqueChars}, digit {o.RequireDigit}, lower {o.RequireLowercase}, upper {o.RequireUppercase}, symbol {o.RequireNonAlphanumeric}";
}
