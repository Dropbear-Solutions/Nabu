using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nabu.Core.Events;

namespace Nabu.Infrastructure.Events;

/// <summary>
/// Maps every <see cref="DomainEvent"/> type in Nabu.Core to its stable name and back, and turns events into outbox
/// JSON. A type without an <see cref="EventNameAttribute"/>, or two types with one name, stop the server at start-up.
/// </summary>
public sealed class DomainEventRegistry
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Dictionary<Type, string> _names = [];
    private readonly Dictionary<string, Type> _types = new(StringComparer.Ordinal);

    public DomainEventRegistry()
    {
        foreach (var type in typeof(DomainEvent).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(DomainEvent))))
        {
            var name = type.GetCustomAttribute<EventNameAttribute>()?.Name
                ?? throw new InvalidOperationException($"The domain event {type.Name} has no [EventName].");
            if (!_types.TryAdd(name, type))
            {
                throw new InvalidOperationException($"The event name '{name}' is used by both {_types[name].Name} and {type.Name}.");
            }

            _names[type] = name;
        }
    }

    public IReadOnlyCollection<string> Names => _types.Keys;

    public string NameOf(DomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        return _names.TryGetValue(domainEvent.GetType(), out var name)
            ? name
            : throw new InvalidOperationException($"The domain event {domainEvent.GetType().Name} is not in Nabu.Core.");
    }

    public static string Serialize(DomainEvent domainEvent) => JsonSerializer.Serialize(domainEvent, domainEvent.GetType(), Json);

    public DomainEvent Deserialize(string name, string json) =>
        _types.TryGetValue(name, out var type)
            ? (DomainEvent)(JsonSerializer.Deserialize(json, type, Json) ?? throw new JsonException($"The {name} event is empty."))
            : throw new InvalidOperationException($"No domain event is named '{name}'.");
}
