using Nabu.Core.Notifications;

namespace Nabu.UnitTests.Notifications;

/// <summary>COL-06 (ADR 0041): who is told about an event, once each, as the most specific type, never the person who did it.</summary>
public sealed class NotificationRulesTests
{
    private static readonly Guid Author = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Ada = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Ben = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Cy = Guid.Parse("00000000-0000-0000-0000-000000000003");

    [Fact]
    public void A_mention_beats_a_reply_which_beats_a_comment_on_your_item()
    {
        NotificationRules.Specificity(NotificationTypes.Mention).Should().BeGreaterThan(NotificationRules.Specificity(NotificationTypes.Reply));
        NotificationRules.Specificity(NotificationTypes.Reply).Should().BeGreaterThan(NotificationRules.Specificity(NotificationTypes.CommentOnYourItem));
        NotificationRules.Specificity(NotificationTypes.CommentOnYourItem).Should().BeGreaterThan(NotificationRules.Specificity("something.else"));
    }

    [Fact]
    public void A_new_comment_tells_each_person_once_as_the_most_specific_type()
    {
        // Ada owns the guide, is in the thread and is mentioned; Ben is in the thread and owns nothing; Cy is mentioned.
        var told = NotificationRules.ForNewComment(Author, [Ada, Cy], [Ada, Ben], Ada);

        told.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [Ada] = NotificationTypes.Mention,
            [Ben] = NotificationTypes.Reply,
            [Cy] = NotificationTypes.Mention,
        });
    }

    [Fact]
    public void The_owner_of_the_item_hears_of_a_comment_and_of_a_reply_in_their_thread_as_a_reply()
    {
        NotificationRules.ForNewComment(Author, [], [], Ada).Should().BeEquivalentTo(new Dictionary<Guid, string> { [Ada] = NotificationTypes.CommentOnYourItem });
        NotificationRules.ForNewComment(Author, [], [Ada], Ada).Should().BeEquivalentTo(new Dictionary<Guid, string> { [Ada] = NotificationTypes.Reply });
    }

    [Fact]
    public void The_author_is_never_told_about_their_own_comment()
    {
        // Commenting on your own guide, replying in your own thread and mentioning yourself.
        NotificationRules.ForNewComment(Author, [Author], [Author, Ben], Author).Should().BeEquivalentTo(new Dictionary<Guid, string> { [Ben] = NotificationTypes.Reply });
    }

    [Fact]
    public void Pick_leaves_out_the_actor_and_empty_ids_and_keeps_the_most_specific_type_whatever_the_order()
    {
        var told = NotificationRules.Pick(
            [
                (Ada, NotificationTypes.CommentOnYourItem),
                (Ada, NotificationTypes.Mention),
                (Ada, NotificationTypes.Reply),
                (Guid.Empty, NotificationTypes.Mention),
                (Ben, NotificationTypes.AccessGranted),
            ],
            actorId: Ben);

        told.Should().BeEquivalentTo(new Dictionary<Guid, string> { [Ada] = NotificationTypes.Mention });
    }

    [Fact]
    public void Without_an_actor_everyone_named_is_told()
    {
        NotificationRules.Pick([(Ada, NotificationTypes.OwnershipTransferred)], actorId: null)
            .Should().BeEquivalentTo(new Dictionary<Guid, string> { [Ada] = NotificationTypes.OwnershipTransferred });
    }

    [Fact]
    public void Mentions_ownership_and_reviews_are_emailed_at_once_by_default_and_the_rest_in_the_daily_digest()
    {
        NotificationTypes.All.Should().OnlyHaveUniqueItems().And.HaveCount(8);
        NotificationTypes.All.Where(t => NotificationTypes.DefaultEmail(t) == NotificationEmail.Immediately)
            .Should().BeEquivalentTo(
                NotificationTypes.Mention,
                NotificationTypes.OwnershipTransferred,
                NotificationTypes.ReviewRequested,
                NotificationTypes.ReviewApproved,
                NotificationTypes.ChangesRequested);
        NotificationTypes.All.Where(t => NotificationTypes.DefaultEmail(t) == NotificationEmail.DailyDigest)
            .Should().BeEquivalentTo(NotificationTypes.Reply, NotificationTypes.CommentOnYourItem, NotificationTypes.AccessGranted);
    }
}
