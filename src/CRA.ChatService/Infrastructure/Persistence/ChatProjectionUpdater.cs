using CRA.ChatService.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace CRA.ChatService.Infrastructure.Persistence;

/// <summary>Idempotent projection effects plus inbox commit together in PostgreSQL.</summary>
public sealed class ChatProjectionUpdater(ChatMongoStore store, ChatDbContext db, TimeProvider timeProvider)
{
    public async Task ApplyAsync(ChatChangedV1 notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (notification.ContractVersion != 1 || notification.SessionId == Guid.Empty || notification.UserId == Guid.Empty ||
            notification.MessageId == Guid.Empty || notification.Version <= 0 || notification.Kind is not
                ("session.created" or "session.renamed" or "session.deleted" or "message.sent"))
            throw new InvalidOperationException("Unsupported chat event.");
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        // Serialize this session's effects across consumer replicas without sharing a DbContext.
        var lockKey = BitConverter.ToInt64(notification.SessionId.ToByteArray(), 0);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", cancellationToken).ConfigureAwait(false);
        if (await db.Inbox.AnyAsync(x => x.Id == notification.MessageId, cancellationToken).ConfigureAwait(false)) return;
        var canonical = await store.Sessions.Find(x => x.Id == notification.SessionId && x.UserId == notification.UserId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Canonical session is unavailable; retain notification for repair.");
        if (canonical.Version < notification.Version) throw new InvalidOperationException("Canonical chat state is behind the event.");
        var current = await db.Sessions.SingleOrDefaultAsync(x => x.Id == canonical.Id, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            current = new SessionProjection { Id = canonical.Id };
            db.Sessions.Add(current);
        }

        if (current.Version <= canonical.Version && !current.IsDeleted)
        {
            current.UserId = canonical.UserId;
            current.Title = canonical.Title;
            current.MessageCount = canonical.MessageCount;
            current.LastMessageAt = canonical.LastMessageAt is { } last ? new DateTimeOffset(last, TimeSpan.Zero) : null;
            current.CreatedAt = new DateTimeOffset(canonical.CreatedAt, TimeSpan.Zero);
            current.Version = canonical.Version;
            current.IsDeleted = canonical.IsDeleted;
        }

        if (current.IsDeleted)
        {
            await db.Messages.Where(x => x.SessionId == current.Id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (notification.ResourceMessageId is { } id)
        {
            var message = await store.Messages.Find(x => x.Id == id && x.SessionId == canonical.Id && x.UserId == canonical.UserId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (message is not null && !await db.Messages.AnyAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false))
            {
                db.Messages.Add(new MessageProjection
                {
                    Id = message.Id,
                    SessionId = message.SessionId,
                    UserId = message.UserId,
                    Role = message.Role,
                    Content = message.Content,
                    Sequence = message.Sequence,
                    TokenCount = message.TokenCount,
                    MetadataJson = message.MetadataJson,
                    CreatedAt = new DateTimeOffset(message.CreatedAt, TimeSpan.Zero)
                });
            }
        }

        db.Inbox.Add(new ChatInboxEntry { Id = notification.MessageId, ProcessedAt = timeProvider.GetUtcNow() });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    /// <summary>Replays canonical state in bounded pages without truncating live projections.</summary>
    public async Task<long> RebuildAsync(CancellationToken cancellationToken)
    {
        long count = 0;
        using var sessions = await store.Sessions.FindAsync(Builders<SessionDocument>.Filter.Empty,
            new FindOptions<SessionDocument> { BatchSize = 100 }, cancellationToken).ConfigureAwait(false);
        while (await sessions.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var session in sessions.Current)
            {
                await ApplyAsync(RebuildNotification(session, null), cancellationToken).ConfigureAwait(false);
                if (!session.IsDeleted)
                {
                    using var messages = await store.Messages.FindAsync(x => x.SessionId == session.Id && x.UserId == session.UserId,
                        new FindOptions<MessageDocument> { BatchSize = 100 }, cancellationToken).ConfigureAwait(false);
                    while (await messages.MoveNextAsync(cancellationToken).ConfigureAwait(false))
                        foreach (var message in messages.Current)
                            await ApplyAsync(RebuildNotification(session, message.Id), cancellationToken).ConfigureAwait(false);
                }
                count++;
            }
        }
        return count;
    }

    private static ChatChangedV1 RebuildNotification(SessionDocument session, Guid? messageId) =>
        new(Guid.NewGuid(), session.Id, session.UserId, messageId, session.IsDeleted ? "session.deleted" : messageId is null ? "session.created" : "message.sent",
            session.Version, DateTimeOffset.UtcNow, session.Id, null);
}
