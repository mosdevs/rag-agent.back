using CRA.ChatService.Api.Authentication;
using CRA.ChatService.Api.Contracts;
using CRA.ChatService.Application.Commands;
using CRA.ChatService.Application.Interfaces;
using FluentResults;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace CRA.ChatService.Api.Hubs;

[Authorize]
public sealed class ChatHub(ISender sender, ISessionRepository sessions, CallerContext caller) : Hub<IChatClient>
{
    public static string SessionGroup(Guid id) => $"session-{id:D}";
    public static string UserGroup(Guid id) => $"user-{id:D}";
    private Guid UserId => Guid.Parse(Context.UserIdentifier ?? throw new HubException("Invalid credentials."));

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(UserId), Context.ConnectionAborted).ConfigureAwait(false);
        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    public async Task JoinSession(Guid sessionId)
    {
        await RequireOwnedAsync(sessionId).ConfigureAwait(false);
        await Groups.AddToGroupAsync(Context.ConnectionId, SessionGroup(sessionId), Context.ConnectionAborted).ConfigureAwait(false);
    }

    public async Task LeaveSession(Guid sessionId)
    {
        await RequireOwnedAsync(sessionId).ConfigureAwait(false);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionGroup(sessionId), Context.ConnectionAborted).ConfigureAwait(false);
    }

    public async Task SendMessage(SendMessageRequest request)
    {
        if (request is null) throw new HubException("Invalid request.");
        await RequireOwnedAsync(request.SessionId).ConfigureAwait(false);
        SetCaller();
        await Groups.AddToGroupAsync(Context.ConnectionId, SessionGroup(request.SessionId), Context.ConnectionAborted).ConfigureAwait(false);
        await ExecuteAsync(new SendMessageCommand(UserId, request.SessionId, request.Content,
            request.AttachedFileIds, request.RequestId)).ConfigureAwait(false);
    }

    public async Task SetTyping(Guid sessionId, bool isTyping)
    {
        SetCaller();
        await ExecuteAsync(new SetTypingCommand(UserId, sessionId, isTyping)).ConfigureAwait(false);
    }

    private void SetCaller()
    {
        var http = Context.GetHttpContext() ?? throw new HubException("Invalid credentials.");
        caller.AccessToken = http.Items[typeof(CallerContext)] as string
            ?? throw new HubException("Invalid credentials.");
        caller.UserId = UserId;
    }

    private async Task RequireOwnedAsync(Guid id)
    {
        if (await sessions.FindOwnedAsync(id, UserId, Context.ConnectionAborted).ConfigureAwait(false) is null)
            throw new HubException("Session not found.");
    }

    private async Task ExecuteAsync<T>(IRequest<Result<T>> command)
    {
        try
        {
            var result = await sender.Send(command, Context.ConnectionAborted).ConfigureAwait(false);
            if (result.IsFailed) throw Failure(result.Errors);
        }
        catch (ValidationException) { throw new HubException("Invalid request."); }
    }

    private async Task ExecuteAsync(IRequest<Result> command)
    {
        try
        {
            var result = await sender.Send(command, Context.ConnectionAborted).ConfigureAwait(false);
            if (result.IsFailed) throw Failure(result.Errors);
        }
        catch (ValidationException) { throw new HubException("Invalid request."); }
    }

    private static HubException Failure(IReadOnlyList<IError> errors)
    {
        var code = errors.Select(error => error.Metadata.GetValueOrDefault("ErrorCode") as string).FirstOrDefault();
        return new HubException(code switch
        {
            "NOT_FOUND" => "Session not found.",
            "ATTACHMENT_UNAVAILABLE" => "ATTACHMENT_UNAVAILABLE",
            "CONFLICT" or "CONCURRENCY_CONFLICT" => "A turn is already processing or this request was already used.",
            "VALIDATION_ERROR" or "BAD_REQUEST" => "Invalid request.",
            _ => "Unable to complete the request."
        });
    }
}
