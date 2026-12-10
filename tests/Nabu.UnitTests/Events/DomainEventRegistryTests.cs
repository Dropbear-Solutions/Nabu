using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Nabu.Core.Events;
using Nabu.Infrastructure.Events;
using Nabu.Web.Security;
using NSubstitute;

namespace Nabu.UnitTests.Events;

/// <summary>ADR 0022: every event has a stable, unique name and survives the trip through the outbox's JSON.</summary>
public sealed partial class DomainEventRegistryTests
{
    private static readonly DomainEventRegistry Registry = new();

    private static readonly Type[] AllEventTypes =
        [.. typeof(DomainEvent).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(DomainEvent))).OrderBy(t => t.Name)];

    public static TheoryData<Type> EventTypes => [.. AllEventTypes];

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void Every_event_has_a_lower_case_dotted_name(Type type)
    {
        var name = type.GetCustomAttribute<EventNameAttribute>()?.Name;
        name.Should().NotBeNull($"{type.Name} needs an [EventName]");
        EventName().IsMatch(name!).Should().BeTrue($"'{name}' should look like 'guide.deleted' or 'api_key.created'");
        Registry.Names.Should().Contain(name);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void Every_event_round_trips_through_the_outbox_json(Type type)
    {
        var sample = Sample(type);
        var json = DomainEventRegistry.Serialize(sample);
        var back = Registry.Deserialize(Registry.NameOf(sample), json);

        back.Should().BeOfType(type);
        DomainEventRegistry.Serialize(back).Should().Be(json);
        back.WorkspaceId.Should().Be(sample.WorkspaceId);
        back.ActorUserId.Should().Be(sample.ActorUserId);
    }

    [Fact]
    public void Audited_events_never_put_an_email_address_in_their_details()
    {
        foreach (var type in AllEventTypes.Where(t => typeof(IAuditedEvent).IsAssignableFrom(t)))
        {
            var audited = (IAuditedEvent)Sample(type);
            audited.AuditDetails.Values.Should().NotContain(v => v.Contains('@'), $"{type.Name} keeps personal data out of the audit database (ADR 0023)");
        }
    }

    [Fact]
    public void ANL06_anonymous_events_are_never_audited_ADR_0080()
    {
        // An anonymous event keeps no actor; the audit log needs one (ADR 0023).
        AllEventTypes.Where(t => typeof(IAnonymousEvent).IsAssignableFrom(t)).Should().NotBeEmpty()
            .And.NotContain(t => typeof(IAuditedEvent).IsAssignableFrom(t));
    }

    [Fact]
    public void An_unknown_name_is_refused()
    {
        var act = () => Registry.Deserialize("nothing.happened", "{}");
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Request_info_reads_the_signed_in_user_their_address_and_browser()
    {
        var userId = Guid.NewGuid();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test")),
        };
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.7");
        context.Request.Headers.UserAgent = "Mozilla/5.0 (test)";
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);

        var info = new HttpRequestInfo(accessor);

        info.UserId.Should().Be(userId);
        info.ClientIp.Should().Be("203.0.113.7", "IPv4 clients are recorded as IPv4");
        info.UserAgent.Should().Be("Mozilla/5.0 (test)");
    }

    /// <summary>An instance of an event type with every parameter filled in.</summary>
    private static DomainEvent Sample(Type type)
    {
        var constructor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var arguments = constructor.GetParameters().Select(p => SampleValue(p.ParameterType, p.Name!)).ToArray();
        var domainEvent = (DomainEvent)constructor.Invoke(arguments);
        return domainEvent with { WorkspaceId = Guid.NewGuid(), ActorUserId = Guid.NewGuid() };
    }

    private static object? SampleValue(Type type, string name) =>
        type == typeof(Guid) || type == typeof(Guid?) ? Guid.NewGuid()
        : type == typeof(string) ? (name.Contains("mail", StringComparison.OrdinalIgnoreCase) ? "someone@example.com" : "sample " + name)
        : type == typeof(IReadOnlyList<string>) ? new List<string> { "title", "description" }
        : type == typeof(IReadOnlyList<Guid>) ? new List<Guid> { Guid.NewGuid(), Guid.NewGuid() }
        : type == typeof(IReadOnlyDictionary<string, string>) ? new Dictionary<string, string> { ["name"] = "Acme" }
        : type == typeof(int) || type == typeof(int?) ? 7
        : type == typeof(bool) ? true
        : type == typeof(DateTime) ? new DateTime(2027, 3, 10, 9, 0, 0, DateTimeKind.Utc)
        : type == typeof(byte[]) ? new byte[] { 1, 2, 3, 4 }
        : (Nullable.GetUnderlyingType(type) ?? type) is { IsEnum: true } kind ? Enum.GetValues(kind).GetValue(Enum.GetValues(kind).Length - 1)
        : throw new InvalidOperationException($"No sample value for {type.Name} {name}.");

    [GeneratedRegex("^[a-z][a-z_]*(\\.[a-z_]+)+$")]
    private static partial Regex EventName();
}
