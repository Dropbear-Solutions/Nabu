using System.Globalization;
using System.Net;
using Nabu.Recorder.Core.Properties;
using Nabu.Recorder.Core.Upload;

namespace Nabu.Recorder.Core.Tests;

/// <summary>DSK-06 (RFC 8252): the sign-in answer comes back to a loopback port the operating system picked.</summary>
public sealed class LoopbackReceiverTests
{
    [Fact]
    public async Task The_redirect_with_its_code_is_received_and_other_requests_are_turned_away()
    {
        using var receiver = new LoopbackReceiver();
        using var http = new HttpClient();
        receiver.RedirectUri.Should().Be(new Uri($"http://127.0.0.1:{receiver.Port}/"));

        var received = receiver.ReceiveAsync(TestContext.Current.CancellationToken);
        using var favicon = await http.GetAsync(new Uri(receiver.RedirectUri, "favicon.ico"), TestContext.Current.CancellationToken);
        using var answer = await http.GetAsync(new Uri(receiver.RedirectUri, "?code=abc&state=xyz"), TestContext.Current.CancellationToken);

        favicon.StatusCode.Should().Be(HttpStatusCode.NotFound);
        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        (await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("close this tab");
        answer.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await received).Should().Be(new Uri($"http://127.0.0.1:{receiver.Port}/?code=abc&state=xyz"));
    }

    [Fact]
    public void L10N_01_the_page_is_in_the_language_windows_shows_and_falls_back_to_english()
    {
        var culture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");

            var page = LoopbackReceiver.Page();

            page.Should().Contain("<html lang=\"fr-FR\">", "the browser is told the language the page asked for")
                .And.Contain(WebUtility.HtmlEncode(Strings.SignInPageText), "French has no translation yet, so the text is English");
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    [Fact]
    public async Task Waiting_ends_when_the_person_gives_up()
    {
        using var receiver = new LoopbackReceiver();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var waiting = () => receiver.ReceiveAsync(cancel.Token);

        await waiting.Should().ThrowAsync<OperationCanceledException>();
    }
}
