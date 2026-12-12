using CRA.AuthService.Domain.Entities;

namespace CRA.AuthService.Application.Interfaces;

public interface IUserRepository
{
    Task<User?> FindByIdAsync(Guid userId, CancellationToken cancellationToken);
    Task UpdateAsync(User user, CancellationToken cancellationToken);
}
