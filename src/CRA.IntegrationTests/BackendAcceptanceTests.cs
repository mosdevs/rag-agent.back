using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CRA.AuthService.Application.Contracts;
using CRA.ChatService.Application.Contracts;
using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Infrastructure.Messaging;
using CRA.FileService.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CRA.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class BackendAcceptanceTests(BackendFixture fixture)
{
    private static readonly string[] Roles = ["user", "assistant"];
    private static readonly long[] Sequences = [1, 2];
    [Fact]
    public async Task Auth_issued_and_refreshed_credentials_stream_a_persisted_conversation_after_reconnection()
    {
        var hosts = new BackendHosts(fixture);
        await using var hostsLifetime = hosts.ConfigureAwait(true);
        await hosts.StartAsync().ConfigureAwait(true);
        using var auth = hosts.Auth.CreateHttpsClient();
        var phone = BackendHosts.NewPhone();
        var registered = await hosts.LoginAsync(auth, phone).ConfigureAwait(true);
        var loggedIn = await hosts.LoginAsync(auth, phone).ConfigureAwait(true);
        Assert.Equal(registered.User.Id, loggedIn.User.Id);
        using var refreshed = await auth.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = loggedIn.RefreshToken }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var credentials = (await refreshed.Content.ReadFromJsonAsync<AuthTokensResponse>().ConfigureAwait(true))!;
        Assert.Equal(registered.User.Id, credentials.User.Id);
        using var chat = hosts.Chat.CreateHttpsClient(credentials.AccessToken);
        var session = await CreateSessionAsync(chat).ConfigureAwait(true);
        var requestId = Guid.NewGuid();
        var connection = await HubConnection.ConnectAsync(hosts.Chat.Server, credentials.AccessToken).ConfigureAwait(true);
        await using (connection.ConfigureAwait(true))
        {
            Success(await connection.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
            var frames = await SendAsync(connection, session.Id, requestId).ConfigureAwait(true);
            Assert.False(frames[^1].TryGetProperty("error", out _), hosts.Rag.Stage);
            Assert.Equal("پاسخ آزمایشی", AssistantCompletion(frames).GetProperty("content").GetString());
        }
        Assert.Equal(credentials.AccessToken, hosts.Rag.LastBearer);
        Assert.Equal(credentials.User.Id, hosts.Rag.LastUser);
        Assert.Equal(session.Id, hosts.Rag.LastSession);
        Assert.Empty(hosts.Rag.LastAttachments);
        // Reconnect with the independently issued login credential; data is authoritative, not connection-local.
        var reconnected = await HubConnection.ConnectAsync(hosts.Chat.Server, registered.AccessToken).ConfigureAwait(true);
        await using var reconnectedLifetime = reconnected.ConfigureAwait(true);
        Success(await reconnected.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        var duplicate = await SendAsync(reconnected, session.Id, requestId).ConfigureAwait(true);
        Assert.True(duplicate[^1].TryGetProperty("error", out _));
        var messages = await HistoryAsync(chat, session.Id).ConfigureAwait(true);
        Assert.Equal(Roles, messages.Items.Select(message => message.Role));
        Assert.Equal(Sequences, messages.Items.Select(message => message.Sequence));
        Assert.Equal("پاسخ آزمایشی", messages.Items[1].Content);
    }

    [Fact]
    public async Task Upload_processing_delivery_acknowledgment_and_chat_preserve_the_private_file_contract()
    {
        var hosts = new BackendHosts(fixture);
        await using var hostsLifetime = hosts.ConfigureAwait(true);
        await hosts.StartAsync().ConfigureAwait(true);
        using var auth = hosts.Auth.CreateHttpsClient();
        var credentials = await hosts.LoginAsync(auth, BackendHosts.NewPhone()).ConfigureAwait(true);
        var foreignCredentials = await hosts.LoginAsync(auth, BackendHosts.NewPhone()).ConfigureAwait(true);
        using var files = hosts.Files.CreateHttpsClient(credentials.AccessToken);
        using var foreignFiles = hosts.Files.CreateHttpsClient(foreignCredentials.AccessToken);
        const string text = "شماره مجوز آزمایشی ۴۲ است.\nThis is private fixture content.";
        using var upload = new MultipartFormDataContent();
        using var source = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        source.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        upload.Add(source, "file", "fixture.txt");
        using var uploaded = await files.PostAsync("/api/files/upload", upload).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var file = (await uploaded.Content.ReadFromJsonAsync<FileResponse>().ConfigureAwait(true))!;
        Assert.Equal("processing", file.Status);
        using var quarantined = await files.GetAsync($"/api/files/{file.Id}/download").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, quarantined.StatusCode);
        using var foreignMetadata = await foreignFiles.GetAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, foreignMetadata.StatusCode);
        using var attemptedServiceAccess = await files.GetAsync($"/api/files/internal/{file.Id}/extracted?userId={credentials.User.Id}&version=1").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, attemptedServiceAccess.StatusCode);
        using (var scope = hosts.Files.Services.CreateScope())
        {
            var processed = await scope.ServiceProvider.GetRequiredService<ISender>()
                .Send(new ProcessFileCommand(credentials.User.Id, file.Id)).ConfigureAwait(true);
            Assert.True(processed.IsSuccess);
        }
        await DispatchUntilAcceptedAsync(hosts, file.Id).ConfigureAwait(true);
        Assert.Equal("extracted", (await GetFileAsync(files, file.Id).ConfigureAwait(true)).Status);
        await hosts.Rag.AcknowledgeAsync(file.Id).ConfigureAwait(true);
        var ready = await GetFileAsync(files, file.Id).ConfigureAwait(true);
        Assert.Equal("ready", ready.Status);
        Assert.Equal(1, ready.ChunkCount);
        using var chat = hosts.Chat.CreateHttpsClient(credentials.AccessToken);
        var session = await CreateSessionAsync(chat).ConfigureAwait(true);
        var connection = await HubConnection.ConnectAsync(hosts.Chat.Server, credentials.AccessToken).ConfigureAwait(true);
        await using var connectionLifetime = connection.ConfigureAwait(true);
        Success(await connection.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        var frames = await SendAsync(connection, session.Id, Guid.NewGuid(), file.Id).ConfigureAwait(true);
        Success(frames);
        Assert.Equal(text, AssistantCompletion(frames).GetProperty("content").GetString());
        Assert.Equal(file.Id, Assert.Single(hosts.Rag.LastAttachments));
        Assert.Equal(credentials.User.Id, hosts.Rag.LastUser);
        var messages = await HistoryAsync(chat, session.Id).ConfigureAwait(true);
        Assert.Equal(text, messages.Items[1].Content);
        // The controlled peer independently rejects a valid foreign caller's attachment scope.
        using var foreignChat = hosts.Chat.CreateHttpsClient(foreignCredentials.AccessToken);
        var foreignSession = await CreateSessionAsync(foreignChat).ConfigureAwait(true);
        var foreignConnection = await HubConnection.ConnectAsync(hosts.Chat.Server, foreignCredentials.AccessToken).ConfigureAwait(true);
        await using var foreignConnectionLifetime = foreignConnection.ConfigureAwait(true);
        Success(await foreignConnection.InvokeAsync("JoinSession", foreignSession.Id).ConfigureAwait(true));
        var denied = await SendAsync(foreignConnection, foreignSession.Id, Guid.NewGuid(), file.Id).ConfigureAwait(true);
        Assert.DoesNotContain(denied, IsAssistantCompletion);
        Assert.Equal("user", Assert.Single((await HistoryAsync(foreignChat, foreignSession.Id).ConfigureAwait(true)).Items).Role);
        using var deleted = await files.DeleteAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await DispatchUntilDeletedAsync(hosts, file.Id).ConfigureAwait(true);
        Assert.False(hosts.Rag.HasAccepted(file.Id));
        using var hidden = await files.GetAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task Truncated_external_SSE_keeps_only_the_user_message_across_reconnection()
    {
        var hosts = new BackendHosts(fixture);
        await using var hostsLifetime = hosts.ConfigureAwait(true);
        await hosts.StartAsync().ConfigureAwait(true);
        using var auth = hosts.Auth.CreateHttpsClient();
        var credentials = await hosts.LoginAsync(auth, BackendHosts.NewPhone()).ConfigureAwait(true);
        using var chat = hosts.Chat.CreateHttpsClient(credentials.AccessToken);
        var session = await CreateSessionAsync(chat).ConfigureAwait(true);
        hosts.Rag.TruncateNextResponse = true;
        var connection = await HubConnection.ConnectAsync(hosts.Chat.Server, credentials.AccessToken).ConfigureAwait(true);
        await using (connection.ConfigureAwait(true))
        {
            Success(await connection.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
            var frames = await SendAsync(connection, session.Id, Guid.NewGuid()).ConfigureAwait(true);
            Assert.Equal("ask-sse", hosts.Rag.Stage);
            Assert.False(hosts.Rag.TruncateNextResponse);
            Assert.DoesNotContain(frames, IsAssistantCompletion);
            Assert.Contains(frames, frame => frame.TryGetProperty("target", out var target) && target.GetString() == "ReceiveError");
        }
        var reconnected = await HubConnection.ConnectAsync(hosts.Chat.Server, credentials.AccessToken).ConfigureAwait(true);
        await using var reconnectedLifetime = reconnected.ConfigureAwait(true);
        Success(await reconnected.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        Assert.Equal("user", Assert.Single((await HistoryAsync(chat, session.Id).ConfigureAwait(true)).Items).Role);
    }

    private static async Task DispatchUntilAcceptedAsync(BackendHosts hosts, Guid fileId)
    {
        var dispatcher = new FileOutboxDispatcher(hosts.Files.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<FileOutboxDispatcher>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        for (var batch = 0; batch < 20 && !hosts.Rag.HasAccepted(fileId); batch++)
            await dispatcher.DispatchBatchAsync(deadline.Token).ConfigureAwait(true);
        Assert.True(hosts.Rag.HasAccepted(fileId), hosts.Rag.Stage);
        using var scope = hosts.Files.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FileDbContext>();
        Assert.True(await db.Outbox.AnyAsync(row => row.FileId == fileId && row.Kind == "rag.document.ready" && row.DispatchedAt != null,
            deadline.Token).ConfigureAwait(true));
    }

    private static async Task DispatchUntilDeletedAsync(BackendHosts hosts, Guid fileId)
    {
        var dispatcher = new FileOutboxDispatcher(hosts.Files.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<FileOutboxDispatcher>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        for (var batch = 0; batch < 20 && hosts.Rag.HasAccepted(fileId); batch++)
            await dispatcher.DispatchBatchAsync(deadline.Token).ConfigureAwait(true);
    }

    private static async Task<SessionResponse> CreateSessionAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/chat/sessions", new { title = "گفتگوی آزمایشی" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true))!;
    }

    private static async Task<FileResponse> GetFileAsync(HttpClient client, Guid fileId) =>
        (await client.GetFromJsonAsync<FileResponse>($"/api/files/{fileId}").ConfigureAwait(true))!;

    private static async Task<MessagesPageResponse> HistoryAsync(HttpClient client, Guid sessionId) =>
        (await client.GetFromJsonAsync<MessagesPageResponse>($"/api/chat/sessions/{sessionId}/messages").ConfigureAwait(true))!;

    private static Task<IReadOnlyList<JsonElement>> SendAsync(HubConnection connection, Guid sessionId, Guid requestId, params Guid[] attachedFileIds) =>
        connection.InvokeAsync("SendMessage", new { sessionId, requestId, content = "پرسش آزمایشی", attachedFileIds });

    private static void Success(IReadOnlyList<JsonElement> frames) => Assert.False(frames[^1].TryGetProperty("error", out _));

    private static bool IsAssistantCompletion(JsonElement frame) => frame.TryGetProperty("target", out var target) &&
        target.GetString() == "ReceiveMessageComplete" && frame.GetProperty("arguments")[1].GetProperty("role").GetString() == "assistant";

    private static JsonElement AssistantCompletion(IReadOnlyList<JsonElement> frames) =>
        Assert.Single(frames.Where(IsAssistantCompletion)).GetProperty("arguments")[1];
}
