using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Tests.Integration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CRA.ChatService.Tests.Api;

[Collection(ChatCollection.Name)]
public sealed class ChatHubTests(ChatFixture fixture)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ExpectedTokens = ["", "سلام", " دنیا"];
    private static readonly string[] ExpectedRoles = ["user", "assistant"];
    private static readonly string[] ExpectedContents = ["یک پرسش فارسی", "سلام دنیا"];
    private static readonly long[] ExpectedSequences = [1, 2];

    [Fact]
    public async Task Dual_credentials_forward_the_exact_token_that_authenticated_the_hub_subject()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var owner = Guid.NewGuid();
        var ownerToken = fixture.CreateToken(owner);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);
        var session = await CreateSessionAsync(client).ConfigureAwait(true);
        var otherToken = fixture.CreateToken(Guid.NewGuid());
        var hub = await HubConnection.ConnectAsync(factory.Server, ownerToken, otherToken).ConfigureAwait(true);
        await using var hubScope = hub.ConfigureAwait(true);
        AssertSuccess(await hub.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        AssertSuccess(await hub.InvokeAsync("SendMessage", new
        {
            sessionId = session.Id,
            requestId = Guid.NewGuid(),
            content = "credential scope",
            attachedFileIds = Array.Empty<Guid>()
        }).ConfigureAwait(true));
        Assert.Equal(owner, factory.Rag.LastRequest?.UserId);
        Assert.Equal(ownerToken, factory.Rag.LastAccessToken);
    }
    [Fact]
    public async Task Hub_streams_persian_tokens_persists_ordered_exchange_and_survives_reconnect()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var owner = Guid.NewGuid();
        var token = fixture.CreateToken(owner);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await CreateSessionAsync(client).ConfigureAwait(true);
        var hub = await HubConnection.ConnectAsync(factory.Server, token).ConfigureAwait(true);
        await using (hub.ConfigureAwait(true))
        {
            AssertSuccess(await hub.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
            var frames = await hub.InvokeAsync("SendMessage", new
            {
                sessionId = session.Id,
                requestId = Guid.NewGuid(),
                content = "یک پرسش فارسی",
                attachedFileIds = Array.Empty<Guid>()
            }).ConfigureAwait(true);
            AssertSuccess(frames);
            var tokens = Callbacks(frames, "ReceiveToken")
                .Select(frame => frame.GetProperty("arguments")[1].GetString()).ToArray();
            Assert.Equal(ExpectedTokens, tokens);
            var completions = Callbacks(frames, "ReceiveMessageComplete").ToArray();
            Assert.Equal(2, completions.Length);
            var completed = Assert.Single(completions.Where(frame => frame.GetProperty("arguments")[1].GetProperty("role").GetString() == "assistant"));
            var message = completed.GetProperty("arguments")[1].Deserialize<MessageResponse>(JsonOptions);
            Assert.NotNull(message);
            Assert.Equal("assistant", message.Role);
            Assert.Equal("سلام دنیا", message.Content);
            Assert.Equal(2, message.Sequence);
        }

        Assert.Equal(owner, factory.Rag.LastRequest?.UserId);
        Assert.Equal(session.Id, factory.Rag.LastRequest?.SessionId);
        Assert.Equal("یک پرسش فارسی", factory.Rag.LastRequest?.Question);
        using var scope = factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IMessageRepository>()
            .ListOwnedAsync(session.Id, owner, 0, 50, default).ConfigureAwait(true);
        Assert.Equal(ExpectedRoles, stored.Select(message => message.Role));
        Assert.Equal(ExpectedContents, stored.Select(message => message.Content));
        Assert.Equal(ExpectedSequences, stored.Select(message => message.Sequence));
        var reconnected = await HubConnection.ConnectAsync(factory.Server, token).ConfigureAwait(true);
        await using var reconnectedScope = reconnected.ConfigureAwait(true);
        AssertSuccess(await reconnected.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        using var detail = await client.GetAsync($"/api/chat/sessions/{session.Id}").ConfigureAwait(true);
        Assert.Equal(2, (await detail.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true))!.MessageCount);
        using var messagesResponse = await client.GetAsync($"/api/chat/sessions/{session.Id}/messages?afterSequence=1&limit=1").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, messagesResponse.StatusCode);
    }

    [Fact]
    public async Task Hub_denies_foreign_joins_mutations_and_typing_without_exposing_messages()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var owner = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(owner));
        var session = await CreateSessionAsync(client).ConfigureAwait(true);
        var otherToken = fixture.CreateToken(Guid.NewGuid());
        var foreign = await HubConnection.ConnectAsync(factory.Server, otherToken).ConfigureAwait(true);
        await using var foreignScope = foreign.ConfigureAwait(true);
        AssertFailure(await foreign.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        AssertFailure(await foreign.InvokeAsync("SetTyping", session.Id, true).ConfigureAwait(true));
        AssertFailure(await foreign.InvokeAsync("SendMessage", new
        {
            sessionId = session.Id,
            requestId = Guid.NewGuid(),
            content = "forbidden",
            attachedFileIds = Array.Empty<Guid>()
        }).ConfigureAwait(true));
        using var scope = factory.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IMessageRepository>()
            .ListOwnedAsync(session.Id, owner, 0, 50, default).ConfigureAwait(true));
        Assert.Null(factory.Rag.LastRequest);
    }

    [Fact]
    public async Task Hub_typing_leave_and_invalid_message_follow_authorized_command_path()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var token = fixture.CreateToken(Guid.NewGuid());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await CreateSessionAsync(client).ConfigureAwait(true);
        var hub = await HubConnection.ConnectAsync(factory.Server, token).ConfigureAwait(true);
        await using var hubScope = hub.ConfigureAwait(true);
        AssertSuccess(await hub.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        var typing = await hub.InvokeAsync("SetTyping", session.Id, true).ConfigureAwait(true);
        AssertSuccess(typing);
        var notification = Assert.Single(Callbacks(typing, "TypingIndicator"));
        Assert.Equal(session.Id.ToString(), notification.GetProperty("arguments")[0].GetString());
        Assert.True(notification.GetProperty("arguments")[2].GetBoolean());
        AssertFailure(await hub.InvokeAsync("SendMessage", new
        {
            sessionId = session.Id,
            requestId = Guid.NewGuid(),
            content = " ",
            attachedFileIds = Array.Empty<Guid>()
        }).ConfigureAwait(true));
        Assert.Null(factory.Rag.LastRequest);
        AssertSuccess(await hub.InvokeAsync("LeaveSession", session.Id).ConfigureAwait(true));
    }

    [Fact]
    public async Task Rag_stream_failure_retains_user_message_and_sends_sanitized_error_without_assistant_completion()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        factory.Rag.FailAfterFirstToken = true;
        using var client = factory.CreateHttpsClient();
        var owner = Guid.NewGuid();
        var token = fixture.CreateToken(owner);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await CreateSessionAsync(client).ConfigureAwait(true);
        var hub = await HubConnection.ConnectAsync(factory.Server, token).ConfigureAwait(true);
        await using var hubScope = hub.ConfigureAwait(true);
        AssertSuccess(await hub.InvokeAsync("JoinSession", session.Id).ConfigureAwait(true));
        var frames = await hub.InvokeAsync("SendMessage", new
        {
            sessionId = session.Id,
            requestId = Guid.NewGuid(),
            content = "پرسش",
            attachedFileIds = Array.Empty<Guid>()
        }).ConfigureAwait(true);
        Assert.DoesNotContain(Callbacks(frames, "ReceiveMessageComplete"), frame => frame.GetProperty("arguments")[1].GetProperty("role").GetString() == "assistant");
        var error = Assert.Single(Callbacks(frames, "ReceiveError"));
        Assert.DoesNotContain("private diagnostic", error.GetRawText(), StringComparison.Ordinal);
        using var scope = factory.Services.CreateScope();
        var messages = await scope.ServiceProvider.GetRequiredService<IMessageRepository>()
            .ListOwnedAsync(session.Id, owner, 0, 50, default).ConfigureAwait(true);
        Assert.Equal("user", Assert.Single(messages).Role);
    }

    private static async Task<SessionResponse> CreateSessionAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/chat/sessions", new { title = "گفتگو" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true) ?? throw new InvalidOperationException("Missing session.");
    }

    private static IEnumerable<JsonElement> Callbacks(IEnumerable<JsonElement> frames, string target) => frames
        .Where(frame => frame.TryGetProperty("target", out var name) && name.GetString() == target);

    private static void AssertSuccess(IReadOnlyList<JsonElement> frames) =>
        Assert.False(frames[^1].TryGetProperty("error", out _));

    private static void AssertFailure(IReadOnlyList<JsonElement> frames) =>
        Assert.True(frames[^1].TryGetProperty("error", out _));
}
