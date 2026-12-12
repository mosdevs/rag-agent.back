using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CRA.AuthService.Infrastructure.Persistence;

public sealed class AuthDbContextFactory : IDesignTimeDbContextFactory<AuthDbContext>
{
    public AuthDbContext CreateDbContext(string[] args)
    {
        // Design-time generation never connects. Applying migrations requires an explicit connection.
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__AuthDatabase")
            ?? "Host=localhost;Database=cra_auth;Username=cra_auth";
        return new AuthDbContext(new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql(connection,
            postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "auth")).Options);
    }
}
