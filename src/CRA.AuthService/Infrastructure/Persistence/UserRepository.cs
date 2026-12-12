using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace CRA.AuthService.Infrastructure.Persistence;

public sealed class UserRepository(AuthDbContext db) : IUserRepository
{
    public Task<User?> FindByIdAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users.SingleOrDefaultAsync(x => x.Id == userId, cancellationToken);

    public async Task UpdateAsync(User user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
