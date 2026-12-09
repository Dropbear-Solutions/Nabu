using System.Web;
using Microsoft.Extensions.Time.Testing;
using Nabu.Infrastructure.Media;

namespace Nabu.UnitTests.Media;

/// <summary>SEC-15: signed, time-limited media URLs.</summary>
public sealed class MediaUrlSignerTests
{
    private const string Key = "logos/0123456789abcdef0123456789abcdef/fedcba9876543210fedcba9876543210.webp";
    private const string ContentKey = "sha256/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.webp";
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 10, 2, 13, TimeSpan.Zero));

    [Fact]
    public void Urls_verify_and_expire_between_15_and_20_minutes_on_a_5_minute_boundary()
    {
        var signer = Signer(_clock);

        var (key, expires, signature) = Parse(signer.CreateUrl(Key));

        key.Should().Be(Key);
        signer.IsValid(key, expires, signature).Should().BeTrue();
        var lifetime = expires - _clock.GetUtcNow().ToUnixTimeSeconds();
        lifetime.Should().BeInRange(15 * 60, 20 * 60);
        (expires % 300).Should().Be(0);

        _clock.Advance(TimeSpan.FromSeconds(lifetime - 1));
        signer.IsValid(key, expires, signature).Should().BeTrue();
        _clock.Advance(TimeSpan.FromSeconds(2));
        signer.IsValid(key, expires, signature).Should().BeFalse("expired");
    }

    [Fact]
    public void Any_change_to_the_key_expiry_or_signature_is_rejected()
    {
        var signer = Signer(_clock);
        var (key, expires, signature) = Parse(signer.CreateUrl(Key));

        signer.IsValid(key.Replace("logos/", "avatars/", StringComparison.Ordinal), expires, signature).Should().BeFalse();
        signer.IsValid(key, expires + 300, signature).Should().BeFalse();
        signer.IsValid(key, expires, signature[..^1] + (signature[^1] == 'A' ? 'B' : 'A')).Should().BeFalse();
        signer.IsValid(key, expires, null).Should().BeFalse();
        signer.IsValid(key, expires, "not base64!").Should().BeFalse();
        signer.IsValid("../" + key, expires, signature).Should().BeFalse();
        Signer(_clock, fill: 2).IsValid(key, expires, signature).Should().BeFalse("another server's key");
    }

    [Fact]
    public void Urls_from_the_far_future_are_rejected()
    {
        var future = new FakeTimeProvider(_clock.GetUtcNow().AddDays(1));
        var (key, expires, signature) = Parse(Signer(future).CreateUrl(Key));

        Signer(_clock).IsValid(key, expires, signature).Should().BeFalse("an expiry can be at most 20 minutes ahead");
    }

    [Fact]
    public void The_audience_and_the_guide_are_part_of_the_signature()
    {
        var signer = Signer(_clock);
        var alice = MediaAudience.ForUser(Guid.NewGuid());
        var guide = MediaContext.ForGuide(Guid.NewGuid());
        var url = signer.CreateUrl(ContentKey, alice, guide);
        var (key, expires, signature) = Parse(url);
        var query = HttpUtility.ParseQueryString(new Uri("https://nabu.test" + url).Query);

        query["aud"].Should().Be(alice.ToString());
        query["ctx"].Should().Be(guide.ToString());
        signer.IsValid(key, expires, alice, guide, signature).Should().BeTrue();
        signer.IsValid(key, expires, signature).Should().BeFalse("the audience and guide cannot be dropped");
        signer.IsValid(key, expires, alice, null, signature).Should().BeFalse("nor the guide alone (ADR 0027)");
        signer.IsValid(key, expires, alice, MediaContext.ForGuide(Guid.NewGuid()), signature).Should().BeFalse("nor the guide swapped for another that shows the same image");
        signer.IsValid(key, expires, MediaAudience.ForUser(Guid.NewGuid()), guide, signature).Should().BeFalse("nor the audience swapped for another person");
        signer.IsValid(key, expires, MediaAudience.ForLink(alice.Id), guide, signature).Should().BeFalse("nor turned into a link audience");
        signer.IsValid(key, expires, alice, MediaContext.ForPage(guide.Id), signature).Should().BeFalse("nor the guide turned into a page with the same ID (PAG-02, ADR 0080)");

        var (_, plainExpires, plainSignature) = Parse(signer.CreateUrl(ContentKey));
        signer.IsValid(key, plainExpires, alice, guide, plainSignature).Should().BeFalse("nor added to a URL issued without them");
    }

    [Fact]
    public void Contexts_parse_only_in_their_exact_form()
    {
        var id = Guid.NewGuid();

        MediaContext.TryParse("g" + id.ToString("N"), out var guide).Should().BeTrue();
        guide.Should().Be(MediaContext.ForGuide(id));

        // PAG-02 (ADR 0080): a page's files name the page.
        MediaContext.TryParse("p" + id.ToString("N"), out var page).Should().BeTrue();
        page.Should().Be(MediaContext.ForPage(id));
        MediaContext.ForPage(id).ToString().Should().Be("p" + id.ToString("N"));
        foreach (var bad in new[] { null, "", "x" + id.ToString("N"), "g" + id.ToString("D"), "g" + id.ToString("N") + "0", "G" + id.ToString("N"), "P" + id.ToString("N"), "p" + id.ToString("D") })
        {
            MediaContext.TryParse(bad, out _).Should().BeFalse(bad);
        }
    }

    [Fact]
    public void Audiences_parse_only_in_their_exact_form()
    {
        var id = Guid.NewGuid();

        MediaAudience.TryParse(MediaAudience.ForUser(id).ToString(), out var user).Should().BeTrue();
        user.Should().Be(MediaAudience.ForUser(id));
        MediaAudience.TryParse("l" + id.ToString("N"), out var link).Should().BeTrue();
        link.Should().Be(MediaAudience.ForLink(id));

        foreach (var bad in new[] { null, "", "x" + id.ToString("N"), "u" + id.ToString("D"), "u" + id.ToString("N") + "0", "U" + id.ToString("N") })
        {
            MediaAudience.TryParse(bad, out _).Should().BeFalse(bad);
        }
    }

    private static MediaUrlSigner Signer(TimeProvider clock, byte fill = 1)
    {
        var signer = new MediaUrlSigner(clock);
        signer.UseKey(Enumerable.Repeat(fill, 32).ToArray());
        return signer;
    }

    private static (string Key, long Expires, string Signature) Parse(string url)
    {
        url.Should().StartWith(MediaUrlSigner.RoutePrefix);
        var uri = new Uri("https://nabu.test" + url);
        var query = HttpUtility.ParseQueryString(uri.Query);
        return (uri.AbsolutePath[MediaUrlSigner.RoutePrefix.Length..], long.Parse(query["exp"]!, System.Globalization.CultureInfo.InvariantCulture), query["sig"]!);
    }
}
