using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Nabu.Infrastructure.Identity;

namespace Nabu.Infrastructure.Data;

/// <summary>Used only by <c>dotnet ef</c> to create migrations; it never connects to a database.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<NabuDbContext>
{
    public NabuDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("NABU_DESIGN_CONNECTION")
            ?? "Server=localhost;Database=Nabu;Integrated Security=true;TrustServerCertificate=true";
        // The Identity part of the model depends on the store options, so give the context the app's values.
        var options = new DbContextOptionsBuilder<NabuDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsAssembly(typeof(NabuDbContext).Assembly.FullName))
            .UseApplicationServiceProvider(IdentityStore.CreateModelServices())
            .Options;
        return new NabuDbContext(options);
    }
}
