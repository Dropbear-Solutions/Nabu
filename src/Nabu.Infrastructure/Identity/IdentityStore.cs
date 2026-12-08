using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Nabu.Infrastructure.Identity;

/// <summary>
/// The Identity store settings that shape the database schema. <c>IdentityUserContext</c> reads them from the
/// application's <see cref="IdentityOptions"/> while building its model, so the running app and the design-time
/// factory used by <c>dotnet ef</c> must both apply exactly these values or migrations drift from the model.
/// </summary>
public static class IdentityStore
{
    public static void Configure(StoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.SchemaVersion = IdentitySchemaVersions.Version3;
        options.MaxLengthForKeys = 128;
    }

    /// <summary>A service provider holding only the store settings, for building the model outside the app.</summary>
    public static ServiceProvider CreateModelServices() =>
        new ServiceCollection()
            .AddOptions<IdentityOptions>().Configure(o => Configure(o.Stores)).Services
            .BuildServiceProvider();
}
