using Microsoft.AspNetCore.Authentication;
using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Accounts;

/// <summary>NFR-09 (ADR 0073): the session limits are checked at start-up, and the sign-in time survives a round trip.</summary>
public sealed class SignInSessionTests
{
    [Fact]
    public void The_defaults_are_fourteen_days_idle_thirty_days_in_all_and_fifteen_minutes_to_sign_in_again()
    {
        var options = new SignInSessionOptions();

        options.IdleTimeout.Should().Be(TimeSpan.FromDays(14));
        options.AbsoluteLifetime.Should().Be(TimeSpan.FromDays(30));
        options.ReauthenticationWindow.Should().Be(TimeSpan.FromMinutes(15));
        new SignInSessionOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("IdleTimeout", "00:01:00", "Identity:Sessions:IdleTimeout is 00:01:00; it must be between 00:05:00 and 90.00:00:00.")]
    [InlineData("IdleTimeout", "100.00:00:00", "Identity:Sessions:IdleTimeout is 100.00:00:00; it must be between 00:05:00 and 90.00:00:00.")]
    [InlineData("AbsoluteLifetime", "00:10:00", "Identity:Sessions:AbsoluteLifetime is 00:10:00; it must be between 00:15:00 and 365.00:00:00.")]
    [InlineData("ReauthenticationWindow", "2.00:00:00", "Identity:Sessions:ReauthenticationWindow is 2.00:00:00; it must be between 00:01:00 and 1.00:00:00.")]
    public void Limits_outside_their_range_stop_start_up_with_a_message_naming_the_setting(string setting, string value, string message)
    {
        var options = new SignInSessionOptions();
        typeof(SignInSessionOptions).GetProperty(setting)!.SetValue(options, TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture));

        var result = new SignInSessionOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(message);
    }

    [Fact]
    public void The_sign_in_time_is_kept_in_the_ticket_and_in_the_extensions_tokens_to_the_second()
    {
        var time = new DateTimeOffset(2026, 12, 8, 10, 30, 15, 123, TimeSpan.FromHours(1));
        var properties = new AuthenticationProperties();

        SignInTime.Of(properties).Should().BeNull("a ticket from before v1.0 has none");
        SignInTime.Set(properties, time);
        SignInTime.Of(properties).Should().Be(time);
        SignInTime.FromClaim(SignInTime.ToClaim(time)).Should().Be(time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond)));
        SignInTime.FromClaim("not a time").Should().BeNull();
        SignInTime.Of(new AuthenticationProperties(new Dictionary<string, string?> { [SignInTime.PropertyKey] = "yesterday" })).Should().BeNull();

        // When the person last authenticated is the sign-in time unless a provider said otherwise.
        SignInTime.AuthenticatedAt(properties).Should().Be(time);
        SignInTime.SetAuthenticated(properties, time.AddHours(-2));
        SignInTime.AuthenticatedAt(properties).Should().Be(time.AddHours(-2));
        SignInTime.Of(properties).Should().Be(time, "the session still began when it began");
    }
}
