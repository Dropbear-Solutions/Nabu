using Nabu.Core.Guides;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Privacy;

namespace Nabu.UnitTests.Privacy;

/// <summary>ADR 0075 (Review all): a reviewer's decisions on detected regions, and how pending ones are found.</summary>
public sealed class RedactionReviewDecisionTests
{
    private static readonly Redaction Email = new(Guid.NewGuid(), new ImageRect(10, 20, 100, 16), RedactionKind.Email);
    private static readonly Redaction Card = new(Guid.NewGuid(), new ImageRect(10, 60, 160, 16), RedactionKind.CardNumber);
    private static readonly Redaction Phone = new(Guid.NewGuid(), new ImageRect(10, 90, 120, 16), RedactionKind.Phone, Kept: true);

    private static readonly StepView View = new() { Blurs = [new ImageRect(0, 0, 5, 5)], Redactions = [Email, Card, Phone] };

    [Fact]
    public void Keeping_and_removing_change_only_the_regions_named()
    {
        var decided = RedactionReviewService.Decide(View, new HashSet<Guid> { Email.Id }, new HashSet<Guid> { Phone.Id });

        decided.Redactions.Should().Equal(Email with { Kept = true }, Card);
        decided.Blurs.Should().Equal(View.Blurs, "what people blurred is not part of the review list");
        decided.PendingRedactions.Should().Be(1);
    }

    [Fact]
    public void The_step_service_takes_a_decision_exactly_as_it_takes_the_image_editors()
    {
        var decided = RedactionReviewService.Decide(View, new HashSet<Guid> { Card.Id }, new HashSet<Guid> { Email.Id });

        View.WithReviewFrom(decided).Redactions.Should().Equal(decided.Redactions);
    }

    [Fact]
    public void A_stored_view_with_a_region_nobody_reviewed_carries_the_marker_the_list_filters_on()
    {
        View.ToJson().Should().Contain(RedactionReviewService.PendingMarker);
        (View with { Redactions = [Phone] }).ToJson().Should().NotContain(RedactionReviewService.PendingMarker, "a kept region waits for nothing");
        StepView.Default.ToJson().Should().NotContain(RedactionReviewService.PendingMarker);
    }
}
