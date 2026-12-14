using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CourierTracking.Infrastructure.Persistence;

/// <summary>
/// Lets <c>dotnet ef</c> build the context without starting a host. Adding a migration or generating a script needs no
/// database; commands that connect (<c>database update</c>) read <c>ConnectionStrings__CourierDb</c> from the environment.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__CourierDb")
                         ?? "Server=localhost;Database=CourierTrackingDb;Integrated Security=True;TrustServerCertificate=True";
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options);
    }
}
