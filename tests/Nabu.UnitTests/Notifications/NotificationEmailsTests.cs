using System.Globalization;
using Microsoft.Extensions.Localization;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Notifications;

namespace Nabu.UnitTests.Notifications;

/// <summary>COL-06 (ADR 0041): notification emails encode every value and always link to "Manage notifications".</summary>
public sealed class NotificationEmailsTests
{
    private static readonly IStringLocalizer English = new NeutralStringLocalizer();
    private static readonly Uri Manage = new("https://nabu.test/Account/Notifications");
    private static readonly DateTime CreatedUtc = new(2027, 1, 15, 9, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void A_single_notification_encodes_what_it_shows_and_links_to_the_comment_and_to_manage_notifications()
    {
        var view = View(NotificationTypes.Mention, "Eve <script> mentioned you in a comment on “Tom & Jerry”", excerpt: "<b>Look</b> at this\n• and this", commentId: Guid.NewGuid());
        var link = new Uri("https://nabu.test/guides/1?a=1&b=2#comment-2");

        var message = NotificationEmails.Single(English, "ada@example.com", view, link, Manage);

        message.To.Should().Be("ada@example.com");
        message.Subject.Should().Be(view.Text);
        message.HtmlBody.Should().NotContain("<script>").And.NotContain("<b>Look</b>")
            .And.Contain("Eve &lt;script&gt; mentioned you").And.Contain("Tom &amp; Jerry")
            .And.Contain("&lt;b&gt;Look&lt;/b&gt; at this<br>• and this")
            .And.Contain("href=\"https://nabu.test/guides/1?a=1&amp;b=2#comment-2\"")
            .And.Contain("Open the comment")
            .And.Contain("href=\"https://nabu.test/Account/Notifications\"").And.Contain("Manage notifications");
        message.TextBody.Should().Contain("> <b>Look</b> at this").And.Contain("Open the comment: https://nabu.test/guides/1?a=1&b=2#comment-2")
            .And.Contain("Manage notifications: https://nabu.test/Account/Notifications");
    }

    [Theory]
    [InlineData(NotificationTypes.AccessGranted, ItemType.Folder, "Open the folder", "You can now open it in Nabu.")]
    [InlineData(NotificationTypes.AccessGranted, ItemType.Guide, "Open the guide", "You can now open it in Nabu.")]
    [InlineData(NotificationTypes.OwnershipTransferred, ItemType.Guide, "Open the guide", "You are its owner now")]
    public void Other_notifications_say_what_the_person_can_do_now(string type, ItemType itemType, string button, string sentence)
    {
        var message = NotificationEmails.Single(English, "ada@example.com", View(type, "Olive did something", itemType: itemType), new Uri("https://nabu.test/x"), Manage);

        message.TextBody.Should().Contain(button).And.Contain(sentence).And.Contain("Manage notifications: https://nabu.test/Account/Notifications");
        message.HtmlBody.Should().NotContain("<blockquote");
    }

    [Fact]
    public void A_digest_lists_each_notification_with_its_link_and_its_time_where_the_person_is()
    {
        using var culture = CultureScope.For("en-GB");
        var views = new[]
        {
            View(NotificationTypes.Reply, "Ben replied in a thread on “A & B”", excerpt: "Sure", url: "/guides/1#comment-2"),
            View(NotificationTypes.AccessGranted, "Cy gave you access to a guide you can no longer open", url: null),
        };

        var message = NotificationEmails.Digest(English, "ada@example.com", views, "Asia/Tokyo", path => new Uri(new Uri("https://nabu.test/"), path), Manage, Manage);

        message.Subject.Should().Be("2 new notifications on Nabu");
        message.HtmlBody.Should().Contain("href=\"https://nabu.test/guides/1#comment-2\"").And.Contain("Ben replied in a thread on “A &amp; B”")
            .And.Contain("Cy gave you access to a guide you can no longer open").And.Contain("Manage notifications");
        var tokyo = new DateTime(2027, 1, 15, 18, 30, 0).ToString("g", CultureInfo.GetCultureInfo("en-GB"));
        message.TextBody.Should().Contain("(" + tokyo + ")").And.Contain("Times are in Asia/Tokyo.")
            .And.Contain("  > Sure").And.Contain("Manage notifications: https://nabu.test/Account/Notifications")
            .And.NotContain("more");
    }

    [Fact]
    public void A_long_digest_shows_the_first_fifty_and_says_how_many_more_there_are()
    {
        var views = Enumerable.Range(1, NotificationEmails.DigestMaxItems + 3)
            .Select(i => View(NotificationTypes.CommentOnYourItem, $"Comment {i}", url: $"/guides/{i}"))
            .ToList();

        var message = NotificationEmails.Digest(English, "ada@example.com", views, null, path => new Uri(new Uri("https://nabu.test/"), path), Manage, Manage);

        message.Subject.Should().Be("53 new notifications on Nabu");
        message.TextBody.Should().Contain("Comment 50 (").And.NotContain("Comment 51 (").And.Contain("And 3 more.").And.Contain("Times are in UTC.");
    }

    private static NotificationView View(string type, string text, string? excerpt = null, Guid? commentId = null, ItemType itemType = ItemType.Guide, string? url = "/guides/1") =>
        new(Guid.NewGuid(), type, text, Guid.NewGuid(), "Someone", itemType, Guid.NewGuid(), "Item", commentId, excerpt, url, CreatedUtc, null);
}
