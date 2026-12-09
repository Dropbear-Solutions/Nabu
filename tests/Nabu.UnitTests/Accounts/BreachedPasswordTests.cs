using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Localization;
using Nabu.Web;
using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Accounts;

/// <summary>
/// NFR-09 (ASVS 6.2.12, maintainer decision Q14): the breached password check. Only the first five hex characters of
/// the SHA-1 hash are sent, over HTTPS, asking for padding; a match with a count above 0 is refused; anything that goes
/// wrong lets the password through and is logged without the password or its hash. No test calls the real service.
/// </summary>
public sealed class BreachedPasswordTests
{
    private const string Password = "correct horse battery staple";

    [Fact]
    public async Task Only_the_first_five_characters_of_the_hash_are_sent_and_a_listed_password_is_found()
    {
        var (prefix, suffix) = Hash(Password);
        var handler = new FakeHandler(_ => Answer($"0018A45C4D1DEF81644B54AB7F969B88D65:1\r\n{suffix}:3861493\r\nFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF1:0"));
        var checker = Checker(handler, out _);

        (await checker.CheckAsync(Password, Ct)).Should().Be(BreachedPasswordResult.Found);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Uri.Should().Be(new Uri("https://api.pwnedpasswords.com/range/" + prefix));
        request.Uri.AbsoluteUri.Should().NotContain(suffix, "the rest of the hash never leaves the server");
        request.Padding.Should().Be("true");
        prefix.Should().HaveLength(5);
    }

    [Fact]
    public async Task Padding_entries_and_other_suffixes_do_not_count()
    {
        var (_, suffix) = Hash(Password);
        var handler = new FakeHandler(_ => Answer($"{suffix}:0\r\n0018A45C4D1DEF81644B54AB7F969B88D65:12"));

        (await Checker(handler, out _).CheckAsync(Password, Ct)).Should().Be(BreachedPasswordResult.NotFound);
    }

    [Fact]
    public async Task Nothing_is_sent_while_the_check_is_off()
    {
        var handler = new FakeHandler(_ => throw new InvalidOperationException("no request expected"));

        (await Checker(handler, out _, enabled: false).CheckAsync(Password, Ct)).Should().Be(BreachedPasswordResult.NotFound);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unreachable_service_lets_the_password_through_and_logs_neither_it_nor_its_hash()
    {
        var (prefix, suffix) = Hash(Password);
        var failures = new Func<HttpRequestMessage, HttpResponseMessage>[]
        {
            request => throw new HttpRequestException("Connection refused (" + request.RequestUri + ")"),
            _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        };

        foreach (var failure in failures)
        {
            var checker = Checker(new FakeHandler(failure), out var log);
            (await checker.CheckAsync(Password, Ct)).Should().Be(BreachedPasswordResult.Unavailable);
            var logged = log.Messages.Should().ContainSingle().Subject;
            logged.Should().Contain("accepted unchecked");
            logged.Should().NotContain(Password).And.NotContain(prefix).And.NotContain(suffix);
        }
    }

    [Fact]
    public async Task A_breached_password_is_refused_with_a_clear_message_and_a_failed_check_is_not()
    {
        var (_, suffix) = Hash(Password);
        var listed = new BreachedPasswordValidator(Checker(new FakeHandler(_ => Answer(suffix + ":5")), out _), Rules(), new StringLocalizer());
        var result = await listed.ValidateAsync(null!, new NabuUser(), Password);
        result.Succeeded.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(BreachedPasswordValidator.BreachedCode);
        result.Errors.Single().Description.Should().Contain("appeared in a data breach");

        var down = new BreachedPasswordValidator(Checker(new FakeHandler(_ => throw new HttpRequestException("down")), out _), Rules(), new StringLocalizer());
        (await down.ValidateAsync(null!, new NabuUser(), Password)).Succeeded.Should().BeTrue("the check fails open");
    }

    [Fact]
    public async Task A_password_too_short_for_the_rules_is_not_looked_up()
    {
        var handler = new FakeHandler(_ => Answer(string.Empty));
        var validator = new BreachedPasswordValidator(Checker(handler, out _), Rules(), new StringLocalizer());

        (await validator.ValidateAsync(null!, new NabuUser(), "short")).Succeeded.Should().BeTrue();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://api.pwnedpasswords.com/range/", 3, true)]
    [InlineData("https://pwned.internal.example/range/", 30, true)]
    [InlineData("http://api.pwnedpasswords.com/range/", 3, false)]
    [InlineData("https://api.pwnedpasswords.com/range/?x=1", 3, false)]
    [InlineData("not a url", 3, false)]
    [InlineData("https://api.pwnedpasswords.com/range/", 0, false)]
    [InlineData("https://api.pwnedpasswords.com/range/", 31, false)]
    public void The_service_must_be_https_and_the_timeout_short(string url, int timeout, bool valid) =>
        new BreachedPasswordCheckOptionsValidator().Validate(null, new BreachedPasswordCheckOptions { RangeApiUrl = url, TimeoutSeconds = timeout })
            .Succeeded.Should().Be(valid);

    [Fact]
    public void The_check_is_off_unless_the_operator_turns_it_on() =>
        new BreachedPasswordCheckOptions().Enabled.Should().BeFalse();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (string Prefix, string Suffix) Hash(string password)
    {
#pragma warning disable CA5350 // the list's own key
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password)));
#pragma warning restore CA5350
        return (hash[..5], hash[5..]);
    }

    private static HttpResponseMessage Answer(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static IOptions<PasswordOptions> Rules() => Options.Create(new PasswordOptions { RequiredLength = 12 });

    private static BreachedPasswordChecker Checker(FakeHandler handler, out ListLogger log, bool enabled = true)
    {
        log = new ListLogger();
        return new BreachedPasswordChecker(new Factory(handler), Options.Create(new BreachedPasswordCheckOptions { Enabled = enabled }), log);
    }

    private sealed class StringLocalizer : Microsoft.Extensions.Localization.IStringLocalizer<SharedResource>
    {
        private readonly NeutralStringLocalizer _inner = new();

        public Microsoft.Extensions.Localization.LocalizedString this[string name] => _inner[name];

        public Microsoft.Extensions.Localization.LocalizedString this[string name, params object[] arguments] => _inner[name, arguments];

        public IEnumerable<Microsoft.Extensions.Localization.LocalizedString> GetAllStrings(bool includeParentCultures) => _inner.GetAllStrings(includeParentCultures);
    }

    private sealed record SentRequest(Uri Uri, string? Padding);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new SentRequest(request.RequestUri!, request.Headers.TryGetValues("Add-Padding", out var values) ? values.Single() : null));
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ListLogger : ILogger<BreachedPasswordChecker>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + " " + exception);
    }
}
