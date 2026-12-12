using CRA.ChatService.Domain.Events;
using CRA.Shared.Kernel.Domain;

namespace CRA.ChatService.Domain.Entities;

public sealed class Session : AggregateRoot<Guid>
{
    public const int MaxTitleLength = 200;
    public Guid UserId { get; }
    public string Title { get; private set; }
    public long MessageCount { get; private set; }
    public DateTimeOffset? LastMessageAt { get; private set; }
    public DateTimeOffset CreatedAt { get; }
    public long Version { get; private set; }
    public bool IsDeleted { get; private set; }

    private Session(Guid id, Guid userId, string title, long messageCount, DateTimeOffset? lastMessageAt,
        DateTimeOffset createdAt, long version, bool isDeleted) : base(id)
    {
        if (id == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Session and owner identities are required.");
        if (!IsValidTitle(title)) throw new ArgumentException("A valid title is required.", nameof(title));
        if (messageCount < 0 || version <= 0) throw new ArgumentOutOfRangeException(nameof(messageCount));
        UserId = userId;
        Title = title.Trim();
        MessageCount = messageCount;
        LastMessageAt = lastMessageAt is { } last ? DateTimeOffset.FromUnixTimeMilliseconds(last.ToUnixTimeMilliseconds()) : null;
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(createdAt.ToUnixTimeMilliseconds());
        Version = version;
        IsDeleted = isDeleted;
    }

    public static Session Create(Guid id, Guid userId, string title, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(title);
        var session = new Session(id, userId, title, 0, null, now, 1, false);
        session.AddDomainEvent(new SessionCreated(id, userId) { OccurredOn = now });
        return session;
    }

    public static Session Restore(Guid id, Guid userId, string title, long messageCount, DateTimeOffset? lastMessageAt,
        DateTimeOffset createdAt, long version, bool isDeleted)
    {
        ArgumentNullException.ThrowIfNull(title);
        return new(id, userId, title, messageCount, lastMessageAt, createdAt, version, isDeleted);
    }

    public static bool IsValidTitle(string? title) => !string.IsNullOrWhiteSpace(title) &&
        title.Trim().Length <= MaxTitleLength && !title.Any(char.IsControl);

    public bool IsOwnedBy(Guid userId) => !IsDeleted && userId != Guid.Empty && UserId == userId;

    public void Rename(Guid userId, string title, DateTimeOffset now)
    {
        EnsureOwner(userId);
        if (!IsValidTitle(title)) throw new ArgumentException("A valid title is required.", nameof(title));
        Title = title.Trim();
        Version++;
    }

    public void RecordMessage(Guid userId, Message message)
    {
        EnsureOwner(userId);
        ArgumentNullException.ThrowIfNull(message);
        if (message.SessionId != Id || message.UserId != UserId || message.Sequence != MessageCount + 1)
            throw new InvalidOperationException("Messages must belong to this session and follow sequence order.");
        MessageCount++;
        LastMessageAt = LastMessageAt is null || message.CreatedAt > LastMessageAt ? message.CreatedAt : LastMessageAt;
        Version++;
        AddDomainEvent(new MessageSent(message.Id, Id, UserId, message.Role, message.Sequence) { OccurredOn = message.CreatedAt });
    }

    public void Delete(Guid userId, DateTimeOffset now)
    {
        EnsureOwner(userId);
        IsDeleted = true;
        Version++;
        AddDomainEvent(new SessionDeleted(Id, UserId) { OccurredOn = now });
    }

    private void EnsureOwner(Guid userId)
    {
        if (!IsOwnedBy(userId)) throw new InvalidOperationException("Session is unavailable.");
    }
}
