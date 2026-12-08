using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;

namespace Nabu.UnitTests.Accounts;

/// <summary>NFR-09 (ADR 0073): guessable passwords are turned down (ASVS 6.2.4, 6.2.11) without composition rules (6.2.5).</summary>
public sealed class GuessablePasswordsTests
{
    private static readonly HashSet<string> BuiltIn = new(GuessablePasswords.BuiltInWords, StringComparer.Ordinal);

    private static readonly IReadOnlyList<string> Ada = GuessablePasswords.ContextWords("ada.lovelace@analytical-engines.example", "Ada Lovelace");

    [Theory]
    [InlineData("password1234")]
    [InlineData("Password1234")]
    [InlineData("PASSWORD!!!!")]
    [InlineData("P@ssw0rd2024")]
    [InlineData("p4ssw0rd2024")]
    [InlineData("2024!password")]
    [InlineData("Summer2024!!")]
    [InlineData("  welcome123")]
    [InlineData("Qwerty123456")]
    [InlineData("Football#2025")]
    [InlineData("iloveyou1234")]
    [InlineData("trustno1trustno1")]
    [InlineData("CorrectHorseBatteryStaple")]
    [InlineData("Nabu20242024")]
    [InlineData("@dmin2024!!")]
    [InlineData("l0g1n-123456")]
    public void Common_passwords_and_common_words_with_digits_or_symbols_around_them_are_turned_down(string password) =>
        Check(password).Should().BeOneOf(PasswordWeakness.Common, PasswordWeakness.Pattern);

    [Theory]
    [InlineData("123456789012")]
    [InlineData("987654321098")]
    [InlineData("qwertyuiop12")]
    [InlineData("asdfghjkl;'#")]
    [InlineData("abcdefghijkl")]
    [InlineData("zyxwvutsrqpo")]
    [InlineData("1qaz2wsx3edc")]
    [InlineData("1q2w3e4r5t6y")]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData("abcabcabcabc")]
    [InlineData("xk7xk7xk7xk7")]
    [InlineData("78901234567890")]
    [InlineData("zz!123456789")]
    public void Runs_along_the_keyboard_or_the_alphabet_and_repeated_pieces_are_turned_down(string password) =>
        Check(password).Should().Be(PasswordWeakness.Pattern);

    [Theory]
    [InlineData("AdaLovelace1815")]
    [InlineData("ada.lovelace!!")]
    [InlineData("lovelace-1815")]
    [InlineData("Analytical-Engines")]
    [InlineData("ada.lovelace@analytical-engines.example")]
    [InlineData("nabu-ada-2025")]
    public void Passwords_made_of_the_persons_name_address_or_the_site_are_turned_down(string password) =>
        Check(password).Should().Be(PasswordWeakness.Personal);

    [Theory]
    [InlineData("Correct-Horse-Battery-9")]
    [InlineData("correct horse battery staple 7")]
    [InlineData("Brand-New-Secret-7")]
    [InlineData("tangerine otter violin")]
    [InlineData("m7#Qv9!tLp2$")]
    [InlineData("Lovelace-and-the-engine")]
    [InlineData("summer-picnic-by-the-lake")]
    [InlineData("password manager generated: Xq8vT2mLr9")]
    [InlineData("ÄpfelBäumeWälder")]
    public void Long_and_unpredictable_passwords_are_accepted_whatever_characters_they_use(string password) =>
        Check(password).Should().Be(PasswordWeakness.None);

    [Fact]
    public void Context_words_come_from_the_address_and_the_name_and_leave_out_short_parts()
    {
        GuessablePasswords.ContextWords("Jo.Smith+guides@Contoso.co.uk", "Jo de la Smith-Jones", ["Acme Guides"])
            .Should().Equal(
                "jo.smith+guides@contoso.co.uk", "jodelasmithjones", "jo.smith+guides", "contoso.co.uk", "acme guides", "contoso",
                "guides", "jones", "smith", "acme", "nabu");
    }

    [Fact]
    public void Words_on_the_operators_block_list_turn_down_passwords_like_the_built_in_ones()
    {
        var operatorList = new HashSet<string>(PasswordBlockList.Read(["# Contoso's own words", "", "  Contoso  ", "Widget-Factory"]), StringComparer.Ordinal);
        operatorList.Should().BeEquivalentTo("contoso", "widget-factory");

        GuessablePasswords.Check("Contoso2024!", [], operatorList.Contains).Should().Be(PasswordWeakness.Common);
        GuessablePasswords.Check("WIDGET-FACTORY-1", [], operatorList.Contains).Should().Be(PasswordWeakness.Common);
        GuessablePasswords.Check("Contoso2024!", [], BuiltIn.Contains).Should().Be(PasswordWeakness.None);
    }

    [Fact]
    public void The_block_list_reads_the_operators_file_after_the_built_in_words()
    {
        var file = Path.Combine(Path.GetTempPath(), "nabu-blocklist-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllLines(file, ["# Words of our own", "Contoso", "fabrikam2025"]);
        try
        {
            var list = new PasswordBlockList(Options.Create(new PasswordCheckOptions { BlockListPath = file }), NullLogger<PasswordBlockList>.Instance);

            list.Count.Should().Be(BuiltIn.Count + 2);
            list.Contains("contoso").Should().BeTrue();
            list.Contains("fabrikam2025").Should().BeTrue();
            list.Contains("password").Should().BeTrue();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_block_list_that_does_not_exist_stops_start_up_and_hashing_uses_owasps_iteration_count()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Password:BlockListPath"] = "/no/such/list.txt",
        }).Build();
        using var services = new ServiceCollection().AddLogging().AddNabuIdentityPolicy(configuration).BuildServiceProvider();

        var read = () => services.GetRequiredService<IOptions<PasswordCheckOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("Identity:Password:BlockListPath is '/no/such/list.txt', but there is no such file.");
        services.GetRequiredService<IOptions<PasswordHasherOptions>>().Value.IterationCount.Should().Be(210_000);
        services.GetRequiredService<IOptions<PasswordHasherOptions>>().Value.CompatibilityMode.Should().Be(PasswordHasherCompatibilityMode.IdentityV3);
    }

    [Fact]
    public void A_hash_made_with_fewer_iterations_still_verifies_and_is_marked_for_rehashing()
    {
        var old = new PasswordHasher<object>(Options.Create(new PasswordHasherOptions { IterationCount = 100_000 }));
        var current = new PasswordHasher<object>(Options.Create(new PasswordHasherOptions { IterationCount = PasswordHashing.IterationCount }));
        var hash = old.HashPassword(new object(), "Correct-Horse-Battery-9");

        current.VerifyHashedPassword(new object(), hash, "Correct-Horse-Battery-9").Should().Be(PasswordVerificationResult.SuccessRehashNeeded);
        current.VerifyHashedPassword(new object(), current.HashPassword(new object(), "Correct-Horse-Battery-9"), "Correct-Horse-Battery-9").Should().Be(PasswordVerificationResult.Success);
    }

    private static PasswordWeakness Check(string password) => GuessablePasswords.Check(password, Ada, BuiltIn.Contains);
}
