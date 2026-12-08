using Microsoft.Extensions.Logging;
using Nabu.Infrastructure.Configuration;
using Nabu.Web.Accounts;
using NSubstitute;

namespace Nabu.UnitTests.Accounts;

/// <summary>ADR 0003: the one-time setup code.</summary>
public sealed class SetupCodeServiceTests
{
    [Fact]
    public void Issued_codes_are_logged_and_matched_forgivingly_until_retired()
    {
        var logger = new ListLogger<SetupCodeService>();
        var urls = Substitute.For<IPublicUrls>();
        urls.Absolute("/Setup").Returns(new Uri("https://nabu.test/Setup"));
        using var service = new SetupCodeService(urls, logger);

        service.IsActive.Should().BeFalse();
        service.Matches("anything").Should().BeFalse();

        service.Issue();
        var line = logger.Messages.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        var code = line.Text[^14..];
        code.Should().MatchRegex("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$");
        line.Text.Should().Contain("https://nabu.test/Setup");

        service.Matches(code).Should().BeTrue();
        service.Matches(code.Replace("-", " ", StringComparison.Ordinal).ToLowerInvariant()).Should().BeTrue();
        service.Matches(code[..^1] + (code[^1] == '0' ? '1' : '0')).Should().BeFalse();
        service.Matches(null).Should().BeFalse();

        service.Retire();
        service.IsActive.Should().BeFalse();
        service.Matches(code).Should().BeFalse();
    }

    [Theory]
    [InlineData("abcd-efgh-ijkl", "ABCDEFGH1JK1")]
    [InlineData(" O0o0-1lIi ", "00001111")]
    public void Normalizes_easily_confused_characters(string input, string expected) =>
        SetupCodeService.Normalize(input).Should().Be(expected);

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }
}
