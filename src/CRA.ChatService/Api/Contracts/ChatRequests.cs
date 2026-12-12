using System.ComponentModel.DataAnnotations;

namespace CRA.ChatService.Api.Contracts;

/// <summary>Creates or renames a private chat session.</summary>
public sealed record SessionTitleRequest([Required, StringLength(200)] string Title);

/// <summary>Sends a user turn. Reuse RequestId only to retry that same turn.</summary>
public sealed record SendMessageRequest(Guid SessionId, string Content, IReadOnlyList<Guid> AttachedFileIds, Guid RequestId);
