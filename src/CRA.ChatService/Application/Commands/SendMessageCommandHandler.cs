using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Domain.Entities;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;
using Microsoft.Extensions.Logging;

namespace CRA.ChatService.Application.Commands;

public sealed partial class SendMessageCommandHandler(ISessionRepository sessions, IMessageRepository messages,
    IRagClient rag, IChatHubContext hub, TimeProvider timeProvider, ILogger<SendMessageCommandHandler> logger)
    : ICommandHandler<SendMessageCommand, MessageResponse>
{
    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task<Result<MessageResponse>> Handle(SendMessageCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await sessions.FindOwnedAsync(request.SessionId, request.UserId, cancellationToken).ConfigureAwait(false) is null)
            return Result.Fail<MessageResponse>(Errors.NotFound("Session"));
        if (!rag.SupportsAttachments && request.AttachedFileIds.Count > 0)
            return Result.Fail<MessageResponse>(Errors.BadRequest("The configured RAG corpus does not support private attachments."));
        if (request.Content.Length > rag.MaxQuestionLength)
            return Result.Fail<MessageResponse>(Errors.BadRequest("The question exceeds the configured RAG input limit."));
        var timeout = rag.GenerationTimeout;
        var now = timeProvider.GetUtcNow();
        if (!await sessions.TryAcquireGenerationAsync(request.SessionId, request.UserId, request.RequestId, now,
                now.Add(timeout).AddMinutes(1), cancellationToken).ConfigureAwait(false))
            return Result.Fail<MessageResponse>(Errors.Conflict("This request was already submitted or another response is in progress."));

        var status = "failed";
        MessageResponse? committedAssistant = null;
        using var deadline = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var ct = linked.Token;
        var userSaved = false;
        try
        {
            IReadOnlyList<RagAttachment> attachments = [];
            if (request.AttachedFileIds.Count > 0)
            {
                try
                {
                    attachments = await rag.ResolveAttachmentsAsync(request.AttachedFileIds, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                    exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    return Result.Fail<MessageResponse>(new Error("Attachment unavailable.").WithMetadata("ErrorCode", "ATTACHMENT_UNAVAILABLE"));
                }
            }
            IReadOnlyList<RagMessage> history = [];
            RagPending? pending = null;
            if (rag.UsesConversationState)
            {
                var session = await sessions.FindOwnedAsync(request.SessionId, request.UserId, ct).ConfigureAwait(false);
                if (session is null) return Result.Fail<MessageResponse>(Errors.NotFound("Session"));
                var previous = await messages.ListOwnedAsync(request.SessionId, request.UserId,
                    Math.Max(0, session.MessageCount - 20), 20, ct).ConfigureAwait(false);
                var lastAssistant = await messages.FindLastAssistantOwnedAsync(request.SessionId, request.UserId, ct).ConfigureAwait(false);
                // Attaching a document starts a new, private retrieval scope for this question.
                if (attachments.Count == 0) pending = ReadPending(lastAssistant?.MetadataJson);
                var selected = new List<RagMessage>();
                var length = 0;
                foreach (var message in previous.Reverse())
                {
                    if (message.Role is not ("user" or "assistant")) continue;
                    if (message.Content.Length > Message.MaxContentLength - length) break;
                    selected.Add(new RagMessage(message.Role, message.Content));
                    length += message.Content.Length;
                }
                selected.Reverse();
                history = selected;
            }
            // Token counts remain zero when the upstream contract supplies no authoritative tokenizer usage.
            var metadata = JsonSerializer.Serialize(new { requestId = request.RequestId, attachedFileIds = request.AttachedFileIds });
            var user = await messages.AppendAsync(request.SessionId, request.UserId, request.RequestId,
                new MessageDraft("user", request.Content, 0, metadata), timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
            if (user is null) return Result.Fail<MessageResponse>(Errors.NotFound("Session"));
            userSaved = true;
            await hub.CompleteAsync(request.SessionId, MessageResponse.FromMessage(user), ct).ConfigureAwait(false);
            await hub.TokenAsync(request.SessionId, string.Empty, ct).ConfigureAwait(false);

            var content = new StringBuilder();
            var ragRequest = new RagRequest(request.UserId, request.SessionId, request.Content, request.AttachedFileIds)
            {
                Messages = history,
                Attachments = attachments,
                Pending = pending
            };
            await foreach (var token in rag.StreamAsync(ragRequest, ct).WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(token)) continue;
                if (token.Length > Message.MaxContentLength - content.Length)
                    throw new InvalidDataException("The generated response exceeds the configured limit.");
                content.Append(token);
                await hub.TokenAsync(request.SessionId, token, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (!Message.IsValidContent(content.ToString())) throw new InvalidDataException("The generated response is empty.");
            var assistantMetadata = rag.UsesConversationState
                ? JsonSerializer.Serialize(new { requestId = request.RequestId, attachedFileIds = request.AttachedFileIds, ragPending = rag.CompletionPending }, StateJson)
                : metadata;
            if (assistantMetadata.Length > Message.MaxMetadataLength)
                throw new InvalidDataException("The generated conversation state exceeds its limit.");
            var assistant = await messages.AppendAsync(request.SessionId, request.UserId, request.RequestId,
                new MessageDraft("assistant", content.ToString(), 0, assistantMetadata), timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
            if (assistant is null) return Result.Fail<MessageResponse>(Errors.NotFound("Session"));
            var response = MessageResponse.FromMessage(assistant);
            committedAssistant = response;
            status = "completed";
            await hub.CompleteAsync(request.SessionId, response, ct).ConfigureAwait(false);
            return Result.Ok(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (committedAssistant is null) status = "cancelled";
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or OperationCanceledException or IOException or TimeoutException)
        {
            var timedOut = deadline.IsCancellationRequested || exception is TimeoutException;
            if (logger.IsEnabled(LogLevel.Warning))
            {
                var failureType = exception.GetType().Name;
                LogGenerationFailure(logger, failureType, timedOut, timeout.TotalSeconds);
            }
            // A delivery failure cannot undo a committed assistant; reconnects read that message from storage.
            if (committedAssistant is not null) return Result.Ok(committedAssistant);
            if (!userSaved) return Result.Fail<MessageResponse>(Errors.Internal("The request could not be started."));
            using var notify = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var reason = timedOut ? "RAG_TIMEOUT" : "The response could not be completed. Your message was saved.";
                await hub.ErrorAsync(request.SessionId, reason, notify.Token).ConfigureAwait(false);
            }
            catch (Exception deliveryFailure) when (deliveryFailure is IOException or OperationCanceledException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    var failureType = deliveryFailure.GetType().Name;
                    LogNotificationFailure(logger, failureType);
                }
            }
            return Result.Fail<MessageResponse>(Errors.Internal("The response could not be completed."));
        }
        finally
        {
            // The disconnected caller's token cannot prevent lease cleanup. A crashed process is recovered by lease expiry.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await sessions.ReleaseGenerationAsync(request.SessionId, request.UserId, request.RequestId, status, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    var failureType = cleanupFailure.GetType().Name;
                    LogCleanupFailure(logger, failureType);
                }
            }
        }
    }

    private static RagPending? ReadPending(string? metadata)
    {
        if (metadata is null) return null;
        try
        {
            using var document = JsonDocument.Parse(metadata, new JsonDocumentOptions { MaxDepth = 16 });
            return document.RootElement.TryGetProperty("ragPending", out var pending) && pending.ValueKind != JsonValueKind.Null
                ? pending.Deserialize<RagPending>(StateJson) : null;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The saved RAG conversation state is invalid.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat generation failed with {FailureType}. Timed out: {TimedOut}. Budget: {TimeoutSeconds}s.")]
    private static partial void LogGenerationFailure(ILogger logger, string failureType, bool timedOut, double timeoutSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat error notification failed with {FailureType}.")]
    private static partial void LogNotificationFailure(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chat lease cleanup failed with {FailureType}; its bounded lease will expire.")]
    private static partial void LogCleanupFailure(ILogger logger, string failureType);
}
