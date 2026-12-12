using CRA.ChatService.Domain.Entities;

namespace CRA.ChatService.Application.Contracts;

/// <summary>A session owned by the authenticated user.</summary>
public sealed record SessionResponse(Guid Id, string Title, long MessageCount, DateTimeOffset? LastMessageAt,
    DateTimeOffset CreatedAt, long Version)
{
    public static SessionResponse FromSession(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new(session.Id, session.Title, session.MessageCount, session.LastMessageAt, session.CreatedAt, session.Version);
    }
}

/// <summary>A committed message in monotonic session sequence order.</summary>
public sealed record MessageResponse(Guid Id, Guid SessionId, string Role, string Content, long Sequence,
    int TokenCount, string? MetadataJson, DateTimeOffset CreatedAt)
{
    public static MessageResponse FromMessage(Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new(message.Id, message.SessionId, message.Role, message.Content, message.Sequence, message.TokenCount,
            message.MetadataJson, message.CreatedAt);
    }
}

/// <summary>A bounded page; a full page may be followed by another request.</summary>
public sealed record PageResponse<T>(IReadOnlyList<T> Items, int Offset, int Limit);

/// <summary>A message page following the specified committed sequence.</summary>
public sealed record MessagesPageResponse(IReadOnlyList<MessageResponse> Items, long AfterSequence, int Limit);
