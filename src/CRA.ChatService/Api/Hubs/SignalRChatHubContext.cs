using CRA.ChatService.Api.Authentication;
using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Interfaces;
using Microsoft.AspNetCore.SignalR;

namespace CRA.ChatService.Api.Hubs;

internal sealed class SignalRChatHubContext(IHubContext<ChatHub, IChatClient> hub,
    ISessionRepository sessions, CallerContext caller) : IChatHubContext
{
    public Task TokenAsync(Guid sessionId, string token, CancellationToken cancellationToken) =>
        SendOwnedAsync(sessionId, client => client.ReceiveToken(sessionId.ToString(), token), cancellationToken);

    public Task CompleteAsync(Guid sessionId, MessageResponse message, CancellationToken cancellationToken) =>
        SendOwnedAsync(sessionId, client => client.ReceiveMessageComplete(sessionId.ToString(), message), cancellationToken);

    public Task ErrorAsync(Guid sessionId, string error, CancellationToken cancellationToken) =>
        SendOwnedAsync(sessionId, client => client.ReceiveError(sessionId.ToString(), error), cancellationToken);

    public Task TypingAsync(Guid sessionId, Guid userId, bool isTyping, CancellationToken cancellationToken) =>
        SendOwnedAsync(sessionId, client => client.TypingIndicator(sessionId.ToString(), userId.ToString(), isTyping), cancellationToken);

    private async Task SendOwnedAsync(Guid sessionId, Func<IChatClient, Task> send, CancellationToken cancellationToken)
    {
        if (await sessions.FindOwnedAsync(sessionId, caller.UserId, cancellationToken).ConfigureAwait(false) is not null)
            await send(hub.Clients.Group(ChatHub.SessionGroup(sessionId))).WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
