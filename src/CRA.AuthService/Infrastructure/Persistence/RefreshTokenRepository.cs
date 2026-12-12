using System.Text.Json;
using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.Entities;
using CRA.AuthService.Domain.Events;
using CRA.AuthService.Domain.ValueObjects;
using CRA.AuthService.Infrastructure.Messaging;
using CRA.Shared.Observability.Tracing;
using Microsoft.EntityFrameworkCore;

namespace CRA.AuthService.Infrastructure.Persistence;

public sealed class RefreshTokenRepository(AuthDbContext db) : IRefreshTokenRepository
{
    public async Task<User> CreateSessionAsync(PhoneNumber phoneNumber, string phoneHash, string tokenHash,
        DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        await PostgresLocks.AcquireAsync(db, "login:" + phoneHash, cancellationToken).ConfigureAwait(false);
        var user = await db.Users.SingleOrDefaultAsync(x => x.PhoneHash == phoneHash, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            user = User.Register(phoneNumber, phoneHash, now);
            db.Users.Add(user);
            var domainEvent = user.DomainEvents.OfType<UserRegistered>().Single();
            var integrationEvent = new UserRegisteredV1(domainEvent.EventId, user.Id, now,
                domainEvent.CorrelationId, domainEvent.CausationId);
            db.OutboxMessages.Add(new AuthOutboxMessage
            {
                Id = integrationEvent.MessageId,
                OccurredAt = now,
                TraceParent = DurableTraceContext.Capture(),
                Payload = JsonSerializer.Serialize(integrationEvent)
            });
            user.ClearDomainEvents();
        }

        db.RefreshTokens.Add(RefreshToken.Create(user.Id, Guid.NewGuid(), tokenHash, now, expiresAt));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user;
    }

    public async Task<User?> RotateAsync(string oldHash, string newHash, DateTimeOffset now,
        DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        // Resolve the family without tracking, then read again after the family lock to see concurrent rotations.
        var family = await db.RefreshTokens.AsNoTracking().Where(x => x.TokenHash == oldHash)
            .Select(x => (Guid?)x.FamilyId).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (family is null)
        {
            return null;
        }

        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        await PostgresLocks.AcquireAsync(db, "refresh:" + family.Value, cancellationToken).ConfigureAwait(false);
        var token = await db.RefreshTokens.SingleAsync(x => x.TokenHash == oldHash, cancellationToken).ConfigureAwait(false);
        await db.Entry(token).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (!token.IsActive(now))
        {
            if (token.RevokedAt is not null)
            {
                await db.RefreshTokens.Where(x => x.FamilyId == family && x.RevokedAt == null)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, now), cancellationToken)
                    .ConfigureAwait(false);
            }

            // Reuse revocation must commit even though authentication is rejected.
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var replacement = RefreshToken.Create(token.UserId, token.FamilyId, newHash, now, expiresAt);
        token.RotateTo(replacement, now);
        db.RefreshTokens.Add(replacement);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var user = await db.Users.SingleAsync(x => x.Id == token.UserId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user;
    }
}
