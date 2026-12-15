using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Domain.Entities;

namespace CRA.ChatService.Application.Interfaces;

public interface ISessionRepository
{
    Task CreateAsync(Session session, CancellationToken cancellationToken);
    Task<Session?> FindOwnedAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Session>> ListOwnedAsync(Guid userId, int offset, int limit, CancellationToken cancellationToken);
    Task<bool> RenameOwnedAsync(Guid sessionId, Guid userId, string title, DateTimeOffset now, CancellationToken cancellationToken);
    Task<bool> DeleteOwnedAsync(Guid sessionId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);
    Task<bool> TryAcquireGenerationAsync(Guid sessionId, Guid userId, Guid generationId, DateTimeOffset now,
        DateTimeOffset leaseUntil, CancellationToken cancellationToken);
    Task ReleaseGenerationAsync(Guid sessionId, Guid userId, Guid generationId, string status, CancellationToken cancellationToken);
}

public sealed record MessageDraft(string Role, string Content, int TokenCount, string? MetadataJson);

public interface IMessageRepository
{
    // The implementation atomically checks ownership, the active lease and deletion before allocating a sequence.
    Task<Message?> AppendAsync(Guid sessionId, Guid userId, Guid generationId, MessageDraft message,
        DateTimeOffset now, CancellationToken cancellationToken);
    Task<IReadOnlyList<Message>> ListOwnedAsync(Guid sessionId, Guid userId, long afterSequence, int limit,
        CancellationToken cancellationToken);
    Task<Message?> FindLastAssistantOwnedAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Message>> SearchOwnedAsync(Guid userId, string search, int offset, int limit,
        CancellationToken cancellationToken);
}

public interface IChatClient
{
    Task ReceiveToken(string sessionId, string token);
    Task ReceiveMessageComplete(string sessionId, MessageResponse message);
    Task ReceiveError(string sessionId, string error);
    Task TypingIndicator(string sessionId, string userId, bool isTyping);
}

public interface IChatHubContext
{
    Task TokenAsync(Guid sessionId, string token, CancellationToken cancellationToken);
    Task CompleteAsync(Guid sessionId, MessageResponse message, CancellationToken cancellationToken);
    Task ErrorAsync(Guid sessionId, string error, CancellationToken cancellationToken);
    Task TypingAsync(Guid sessionId, Guid userId, bool isTyping, CancellationToken cancellationToken);
}

public sealed record RagMessage(string Role, string Content);
public sealed record RagAttachment(Guid Id, string Name, string Text)
{
    public const int MaxTotalCharacters = 4_000_000;
}
public sealed record RagClarification(string Question, string Answer);
public sealed record RagPending(string UserQuery, IReadOnlyList<RagClarification> ClarificationHistory, string ClarificationQuestion);

public sealed record RagRequest(Guid UserId, Guid SessionId, string Question, IReadOnlyList<Guid> AttachedFileIds)
{
    public IReadOnlyList<RagMessage> Messages { get; init; } = [];
    public IReadOnlyList<RagAttachment> Attachments { get; init; } = [];
    public RagPending? Pending { get; init; }
}

public interface IRagClient
{
    bool SupportsAttachments => true;
    TimeSpan GenerationTimeout => TimeSpan.FromMinutes(2);
    // Remote providers authorize IDs themselves. The local bridge needs vetted text before commit.
    Task<IReadOnlyList<RagAttachment>> ResolveAttachmentsAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RagAttachment>>([]);
    bool UsesConversationState => false;
    int MaxQuestionLength => Message.MaxContentLength;
    RagPending? CompletionPending => null;
    IAsyncEnumerable<string> StreamAsync(RagRequest request, CancellationToken cancellationToken);
}

public interface ICallerContext
{
    string? AccessToken { get; }
}
