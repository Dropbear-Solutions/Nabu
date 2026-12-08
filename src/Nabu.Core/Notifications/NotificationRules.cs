namespace Nabu.Core.Notifications;

/// <summary>
/// COL-06 (ADR 0041): who is told about an event, and as which type. Pure, so it is tested by example. Each person is
/// told once per event, as the most specific type they qualify for (a mention before a reply, a reply before a comment
/// on their item), and the person who did it is never told. Whether someone may be told at all (an active account, a
/// person rather than an API key, able to open the item) is checked by the caller against the database.
/// </summary>
public static class NotificationRules
{
    /// <summary>How specific a type is: when someone qualifies for several, the highest wins.</summary>
    public static int Specificity(string type) => type switch
    {
        NotificationTypes.Mention => 3,
        NotificationTypes.Reply => 2,
        NotificationTypes.CommentOnYourItem => 1,
        _ => 0,
    };

    /// <summary>
    /// One type per person, the most specific, leaving out <paramref name="actorId"/> (who did it) and empty IDs.
    /// </summary>
    public static IReadOnlyDictionary<Guid, string> Pick(IEnumerable<(Guid UserId, string Type)> candidates, Guid? actorId)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var chosen = new Dictionary<Guid, string>();
        foreach (var (userId, type) in candidates)
        {
            if (userId == Guid.Empty || userId == actorId)
            {
                continue;
            }

            if (!chosen.TryGetValue(userId, out var current) || Specificity(type) > Specificity(current))
            {
                chosen[userId] = type;
            }
        }

        return chosen;
    }

    /// <summary>
    /// COL-01 and COL-02: a new comment. The people it mentions are told of a mention; everyone in its thread (who
    /// started it and who replied in it) of a reply; the item's owner of a comment on their item. The author is never
    /// told.
    /// </summary>
    /// <param name="threadPeople">For a reply, the authors of the thread's comments (its first one included); empty otherwise.</param>
    public static IReadOnlyDictionary<Guid, string> ForNewComment(Guid authorId, IEnumerable<Guid> mentioned, IEnumerable<Guid> threadPeople, Guid? itemOwnerId)
    {
        ArgumentNullException.ThrowIfNull(mentioned);
        ArgumentNullException.ThrowIfNull(threadPeople);
        IEnumerable<(Guid UserId, string Type)> candidates =
        [
            .. mentioned.Select(id => (id, NotificationTypes.Mention)),
            .. threadPeople.Select(id => (id, NotificationTypes.Reply)),
        ];
        if (itemOwnerId is { } owner)
        {
            candidates = candidates.Append((owner, NotificationTypes.CommentOnYourItem));
        }

        return Pick(candidates, authorId);
    }
}
