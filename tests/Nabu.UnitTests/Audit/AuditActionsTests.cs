using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Localization;

namespace Nabu.UnitTests.Audit;

/// <summary>
/// ADM-04: every event the audit log records can be chosen in the action filter, reads as words rather than its event
/// name, and belongs to a kind of event, so the "What" filter finds it too.
/// </summary>
public sealed class AuditActionsTests
{
    private static readonly IStringLocalizer English = new NeutralStringLocalizer();

    [Fact]
    public void Every_audited_event_is_an_action_to_filter_by_ADM_04()
    {
        AuditLogService.AuditedActions.Should().Contain(["guide.deleted", "page_template.saved", "page_template.deleted", "api_key.created", "audit.exported"]);
        AuditLogService.AuditedActions.Should().OnlyHaveUniqueItems().And.BeInAscendingOrder(StringComparer.Ordinal);
    }

    [Fact]
    public void Every_audited_action_is_described_and_has_a_kind_ADM_04()
    {
        foreach (var action in AuditLogService.AuditedActions)
        {
            AuditLogService.Describe(action, English).Should().NotBe(action, $"{action} needs a description");
            AuditLogService.CategoryOf(action).Should().NotBe(AuditCategory.All, $"{action} needs a kind of event");
        }
    }
}
