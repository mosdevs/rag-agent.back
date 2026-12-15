using System.Text.RegularExpressions;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Domain.Entities;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CRA.ChatService.Infrastructure.Persistence;

public sealed class MongoChatRepository(ChatMongoStore store) : ISessionRepository, IMessageRepository
{
    private static readonly TransactionOptions TransactionOptions = new(
        readConcern: ReadConcern.Snapshot, readPreference: ReadPreference.Primary, writeConcern: WriteConcern.WMajority);

    public async Task CreateAsync(Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var document = FromDomain(session);
        var notification = NewEvent(document, "session.created", session.CreatedAt);
        await TransactAsync(async (transaction, ct) =>
        {
            await store.Sessions.InsertOneAsync(transaction, document, cancellationToken: ct).ConfigureAwait(false);
            await store.Outbox.InsertOneAsync(transaction, notification, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Session?> FindOwnedAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken)
    {
        var document = await store.Sessions.Find(Owned(sessionId, userId)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return document is null ? null : ToDomain(document);
    }

    public async Task<IReadOnlyList<Session>> ListOwnedAsync(Guid userId, int offset, int limit, CancellationToken cancellationToken)
    {
        ValidatePage(offset, limit);
        var documents = await store.Sessions.Find(x => x.UserId == userId && !x.IsDeleted)
            .SortByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip(offset).Limit(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return documents.Select(ToDomain).ToArray();
    }

    public Task<bool> RenameOwnedAsync(Guid sessionId, Guid userId, string title, DateTimeOffset now, CancellationToken cancellationToken) =>
        MutateAsync(sessionId, userId, "session.renamed", now, (session, document) => session.Rename(userId, title, now), cancellationToken);

    public Task<bool> DeleteOwnedAsync(Guid sessionId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        MutateAsync(sessionId, userId, "session.deleted", now, (session, document) =>
        {
            session.Delete(userId, now);
            document.Title = "Deleted";
            document.DeletedAt = now.UtcDateTime;
            document.GenerationId = null;
            document.LeaseUntil = null;
        }, cancellationToken);

    private async Task<bool> MutateAsync(Guid sessionId, Guid userId, string kind, DateTimeOffset now,
        Action<Session, SessionDocument> mutate, CancellationToken cancellationToken)
    {
        var eventId = Guid.NewGuid();
        return await TransactAsync(async (transaction, ct) =>
        {
            var document = await store.Sessions.Find(transaction, Owned(sessionId, userId)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (document is null) return false;
            var session = ToDomain(document);
            mutate(session, document);
            document.IsDeleted = session.IsDeleted;
            document.Version = session.Version;
            if (!session.IsDeleted) document.Title = session.Title;
            await store.Sessions.ReplaceOneAsync(transaction, x => x.Id == sessionId && x.UserId == userId, document, cancellationToken: ct).ConfigureAwait(false);
            if (session.IsDeleted)
            {
                await store.Messages.DeleteManyAsync(transaction, x => x.SessionId == sessionId && x.UserId == userId, cancellationToken: ct).ConfigureAwait(false);
                await store.Generations.UpdateManyAsync(transaction, x => x.SessionId == sessionId && x.UserId == userId && x.Status == "started",
                    Builders<GenerationDocument>.Update.Set(x => x.Status, "cancelled"), cancellationToken: ct).ConfigureAwait(false);
                await store.UserStreams.DeleteManyAsync(transaction, x => x.Id == userId && x.SessionId == sessionId, cancellationToken: ct).ConfigureAwait(false);
            }

            var notification = NewEvent(document, kind, now);
            notification.Id = eventId;
            await store.Outbox.InsertOneAsync(transaction, notification, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryAcquireGenerationAsync(Guid sessionId, Guid userId, Guid generationId, DateTimeOffset now,
        DateTimeOffset leaseUntil, CancellationToken cancellationToken)
    {
        if (generationId == Guid.Empty || leaseUntil <= now || leaseUntil > now.AddMinutes(6))
            throw new ArgumentException("A bounded generation lease and identity are required.");
        try
        {
            return await TransactAsync(async (transaction, ct) =>
            {
                var document = await store.Sessions.Find(transaction, Owned(sessionId, userId)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (document is null || document.LeaseUntil > now.UtcDateTime) return false;
                if (await store.Generations.Find(transaction, x => x.Id == generationId).AnyAsync(ct).ConfigureAwait(false)) return false;
                var userStream = await store.UserStreams.Find(transaction, x => x.Id == userId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (userStream?.LeaseUntil > now.UtcDateTime) return false;
                if (userStream is not null)
                {
                    await store.Generations.UpdateOneAsync(transaction, x => x.Id == userStream.GenerationId && x.Status == "started",
                        Builders<GenerationDocument>.Update.Set(x => x.Status, "failed"), cancellationToken: ct).ConfigureAwait(false);
                }

                await store.UserStreams.ReplaceOneAsync(transaction, x => x.Id == userId, new UserStreamDocument
                {
                    Id = userId,
                    SessionId = sessionId,
                    GenerationId = generationId,
                    LeaseUntil = leaseUntil.UtcDateTime
                }, new ReplaceOptions { IsUpsert = true }, ct).ConfigureAwait(false);
                document.GenerationId = generationId;
                document.LeaseUntil = leaseUntil.UtcDateTime;
                await store.Sessions.ReplaceOneAsync(transaction, x => x.Id == sessionId && x.UserId == userId, document, cancellationToken: ct).ConfigureAwait(false);
                await store.Generations.InsertOneAsync(transaction, new GenerationDocument
                {
                    Id = generationId,
                    SessionId = sessionId,
                    UserId = userId,
                    CreatedAt = now.UtcDateTime,
                    LeaseUntil = leaseUntil.UtcDateTime
                }, cancellationToken: ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
        catch (MongoCommandException exception) when (exception.Code == 11000)
        {
            return false;
        }
    }

    public async Task ReleaseGenerationAsync(Guid sessionId, Guid userId, Guid generationId, string status, CancellationToken cancellationToken)
    {
        if (status is not ("completed" or "failed" or "cancelled")) throw new ArgumentException("Invalid generation state.", nameof(status));
        await TransactAsync(async (transaction, ct) =>
        {
            await store.Sessions.UpdateOneAsync(transaction, x => x.Id == sessionId && x.UserId == userId && x.GenerationId == generationId,
                Builders<SessionDocument>.Update.Set(x => x.GenerationId, null).Set(x => x.LeaseUntil, null), cancellationToken: ct).ConfigureAwait(false);
            await store.UserStreams.DeleteOneAsync(transaction, x => x.Id == userId && x.GenerationId == generationId, cancellationToken: ct).ConfigureAwait(false);
            await store.Generations.UpdateOneAsync(transaction, x => x.Id == generationId && x.UserId == userId && x.SessionId == sessionId && x.Status == "started",
                Builders<GenerationDocument>.Update.Set(x => x.Status, status), cancellationToken: ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Message?> AppendAsync(Guid sessionId, Guid userId, Guid generationId, MessageDraft message,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var messageId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        return await TransactAsync(async (transaction, ct) =>
        {
            var document = await store.Sessions.Find(transaction, Owned(sessionId, userId)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (document is null || document.GenerationId != generationId || document.LeaseUntil <= now.UtcDateTime) return null;
            var generation = await store.Generations.Find(transaction, x => x.Id == generationId && x.UserId == userId && x.SessionId == sessionId && x.Status == "started")
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (generation is null) return null;
            var previous = await store.Messages.Find(transaction, x => x.GenerationId == generationId && x.UserId == userId && x.Role == message.Role)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (previous is not null) return ToDomain(previous);
            if (message.Role == "assistant" && !await store.Messages.Find(transaction,
                x => x.GenerationId == generationId && x.UserId == userId && x.Role == "user").AnyAsync(ct).ConfigureAwait(false)) return null;
            if (message.Role is not ("user" or "assistant")) throw new ArgumentException("Only user and assistant messages can be appended.");
            var session = ToDomain(document);
            var entity = Message.Create(messageId, sessionId, userId, message.Role, message.Content, session.MessageCount + 1,
                message.TokenCount, message.MetadataJson, now);
            session.RecordMessage(userId, entity);
            document.MessageCount = session.MessageCount;
            document.LastMessageAt = session.LastMessageAt?.UtcDateTime;
            document.Version = session.Version;
            await store.Sessions.ReplaceOneAsync(transaction, x => x.Id == sessionId && x.UserId == userId, document, cancellationToken: ct).ConfigureAwait(false);
            await store.Messages.InsertOneAsync(transaction, FromDomain(entity, generationId), cancellationToken: ct).ConfigureAwait(false);
            if (message.Role == "assistant")
            {
                // The durable completion state must survive a crash before the best-effort lease cleanup.
                await store.Generations.UpdateOneAsync(transaction, x => x.Id == generationId && x.UserId == userId && x.SessionId == sessionId,
                    Builders<GenerationDocument>.Update.Set(x => x.Status, "completed"), cancellationToken: ct).ConfigureAwait(false);
            }
            var notification = NewEvent(document, "message.sent", now);
            notification.Id = eventId;
            notification.ResourceMessageId = messageId;
            notification.CausationId = generationId;
            await store.Outbox.InsertOneAsync(transaction, notification, cancellationToken: ct).ConfigureAwait(false);
            return entity;
        }, cancellationToken).ConfigureAwait(false);
    }

    async Task<IReadOnlyList<Message>> IMessageRepository.ListOwnedAsync(Guid sessionId, Guid userId, long afterSequence, int limit,
        CancellationToken cancellationToken)
    {
        ValidatePage(0, limit);
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        return await TransactAsync<IReadOnlyList<Message>>(async (transaction, ct) =>
        {
            if (!await store.Sessions.Find(transaction, Owned(sessionId, userId)).AnyAsync(ct).ConfigureAwait(false)) return [];
            var documents = await store.Messages.Find(transaction, x => x.SessionId == sessionId && x.UserId == userId && x.Sequence > afterSequence)
                .SortBy(x => x.Sequence).Limit(limit).ToListAsync(ct).ConfigureAwait(false);
            return documents.Select(ToDomain).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Message>> SearchOwnedAsync(Guid userId, string search, int offset, int limit, CancellationToken cancellationToken)
    {
        ValidatePage(offset, limit);
        if (string.IsNullOrWhiteSpace(search) || search.Length > 200) throw new ArgumentException("Search must contain 1-200 characters.", nameof(search));
        // Literal substring matching; the owner predicate is applied by Mongo before ranking/paging.
        // Deletion physically purges messages in the same transaction as the session tombstone.
        var filter = Builders<MessageDocument>.Filter.Eq(x => x.UserId, userId) &
            Builders<MessageDocument>.Filter.Regex(x => x.Content, new BsonRegularExpression(Regex.Escape(search), "i"));
        var documents = await store.Messages.Find(filter, new FindOptions { MaxTime = TimeSpan.FromSeconds(2) })
            .SortByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip(offset).Limit(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return documents.Select(ToDomain).ToArray();
    }

    public Task<Message?> FindLastAssistantOwnedAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken) =>
        TransactAsync<Message?>(async (transaction, ct) =>
        {
            if (!await store.Sessions.Find(transaction, Owned(sessionId, userId)).AnyAsync(ct).ConfigureAwait(false)) return null;
            var document = await store.Messages.Find(transaction, message => message.SessionId == sessionId &&
                message.UserId == userId && message.Role == "assistant")
                .SortByDescending(message => message.Sequence).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return document is null ? null : ToDomain(document);
        }, cancellationToken);

    private async Task<T> TransactAsync<T>(Func<IClientSessionHandle, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var transaction = await store.Client.StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return await transaction.WithTransactionAsync(action, TransactionOptions, cancellationToken).ConfigureAwait(false);
    }

    private static FilterDefinition<SessionDocument> Owned(Guid id, Guid userId) =>
        Builders<SessionDocument>.Filter.Where(x => x.Id == id && x.UserId == userId && !x.IsDeleted);

    private static void ValidatePage(int offset, int limit)
    {
        if (offset is < 0 or > 100_000 || limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
    }

    public static Session ToDomain(SessionDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Session.Restore(document.Id, document.UserId, document.Title,
        document.MessageCount, document.LastMessageAt is { } last ? new DateTimeOffset(last, TimeSpan.Zero) : null,
        new DateTimeOffset(document.CreatedAt, TimeSpan.Zero), document.Version, document.IsDeleted);
    }

    public static Message ToDomain(MessageDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Message.Restore(document.Id, document.SessionId, document.UserId,
        document.Role, document.Content, document.Sequence, document.TokenCount, document.MetadataJson, new DateTimeOffset(document.CreatedAt, TimeSpan.Zero));
    }

    private static SessionDocument FromDomain(Session session) => new()
    {
        Id = session.Id,
        UserId = session.UserId,
        Title = session.Title,
        MessageCount = session.MessageCount,
        LastMessageAt = session.LastMessageAt?.UtcDateTime,
        CreatedAt = session.CreatedAt.UtcDateTime,
        Version = session.Version,
        IsDeleted = session.IsDeleted
    };

    private static MessageDocument FromDomain(Message message, Guid generationId) => new()
    {
        Id = message.Id,
        SessionId = message.SessionId,
        UserId = message.UserId,
        GenerationId = generationId,
        Role = message.Role,
        Content = message.Content,
        Sequence = message.Sequence,
        TokenCount = message.TokenCount,
        MetadataJson = message.MetadataJson,
        CreatedAt = message.CreatedAt.UtcDateTime
    };

    private static ChatOutboxDocument NewEvent(SessionDocument document, string kind, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        SessionId = document.Id,
        UserId = document.UserId,
        Kind = kind,
        Version = document.Version,
        OccurredAt = now.UtcDateTime,
        NextAttemptAt = now.UtcDateTime,
        CorrelationId = document.Id,
        TraceParent = CRA.Shared.Observability.Tracing.DurableTraceContext.Capture()
    };
}
