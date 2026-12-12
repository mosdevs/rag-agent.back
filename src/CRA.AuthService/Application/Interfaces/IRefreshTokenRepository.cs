using CRA.AuthService.Domain.Entities;
using CRA.AuthService.Domain.ValueObjects;

namespace CRA.AuthService.Application.Interfaces;

/// <summary>Persists a login or token rotation as one atomic operation.</summary>
public interface IRefreshTokenRepository
{
    Task<User> CreateSessionAsync(
        PhoneNumber phoneNumber,
        string phoneHash,
        string tokenHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken);

    /// <summary>Rejects invalid credentials and revokes the family on reuse, including concurrent reuse.</summary>
    Task<User?> RotateAsync(
        string oldHash,
        string newHash,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken);
}
