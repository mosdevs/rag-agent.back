using System.Text.Json;
using CRA.Shared.Kernel.Domain;

namespace CRA.ChatService.Domain.Entities;

public sealed class Message : Entity<Guid>
{
    public const int MaxContentLength = 32_000;
    public const int MaxMetadataLength = 8_000;
    public Guid SessionId { get; }
    public Guid UserId { get; }
    public string Role { get; }
    public string Content { get; }
    public long Sequence { get; }
    public int TokenCount { get; }
    public string? MetadataJson { get; }
    public DateTimeOffset CreatedAt { get; }

    private Message(Guid id, Guid sessionId, Guid userId, string role, string content, long sequence,
        int tokenCount, string? metadataJson, DateTimeOffset createdAt) : base(id)
    {
        if (id == Guid.Empty || sessionId == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Message, session and owner identities are required.");
        if (role is not ("user" or "assistant" or "system"))
            throw new ArgumentException("Unsupported message role.", nameof(role));
        if (!IsValidContent(content))
            throw new ArgumentException("Message content must contain between 1 and 32000 characters.", nameof(content));
        if (sequence <= 0 || tokenCount < 0)
            throw new ArgumentOutOfRangeException(nameof(sequence));
        if (metadataJson is not null)
        {
            if (metadataJson.Length > MaxMetadataLength)
                throw new ArgumentException("Message metadata is too large.", nameof(metadataJson));
            using var json = JsonDocument.Parse(metadataJson, new JsonDocumentOptions { MaxDepth = 16 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Message metadata must be an object.", nameof(metadataJson));
        }

        SessionId = sessionId;
        UserId = userId;
        Role = role;
        Content = content;
        Sequence = sequence;
        TokenCount = tokenCount;
        MetadataJson = metadataJson;
        // Canonical MongoDB dates have millisecond precision; immediate and reloaded DTOs must agree.
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(createdAt.ToUnixTimeMilliseconds());
    }

    public static bool IsValidContent(string? content) => !string.IsNullOrWhiteSpace(content) &&
        content.Length <= MaxContentLength && !content.Contains('\0', StringComparison.Ordinal);

    public static Message Create(Guid id, Guid sessionId, Guid userId, string role, string content, long sequence,
        int tokenCount, string? metadataJson, DateTimeOffset createdAt) =>
        new(id, sessionId, userId, role, content, sequence, tokenCount, metadataJson, createdAt);

    public static Message Restore(Guid id, Guid sessionId, Guid userId, string role, string content, long sequence,
        int tokenCount, string? metadataJson, DateTimeOffset createdAt) =>
        new(id, sessionId, userId, role, content, sequence, tokenCount, metadataJson, createdAt);
}
