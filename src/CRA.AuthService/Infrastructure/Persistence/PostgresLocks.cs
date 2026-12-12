using Microsoft.EntityFrameworkCore;

namespace CRA.AuthService.Infrastructure.Persistence;

internal static class PostgresLocks
{
    // Transaction-scoped locks serialize all replicas without storing raw phone numbers in lock keys.
    public static Task AcquireAsync(AuthDbContext db, string key, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
}
