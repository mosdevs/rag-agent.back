using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Rag;
using CRA.ChatService.Tests.Integration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CRA.ChatService.Tests.Api;

[Collection(ChatCollection.Name)]
public sealed class PythonRagHubTests(ChatFixture fixture)
{
    private static readonly string[] ExpectedMessages = ["clarify", "کدام موضوع؟", "شبکه", "پاسخ: شبکه"];
    private static readonly long[] ExpectedSequences = [1, 2, 3, 4];
    [Fact]
    public async Task Authenticated_hub_uses_Python_bridge_and_resumes_durable_clarification_after_host_restart()
    {
        var owner = Guid.NewGuid();
        var token = fixture.CreateToken(owner);
        Guid sessionId;
        var options = PythonOptions();
        var first = new ChatApiFactory(fixture, options);
        await using (first.ConfigureAwait(true))
        {
            using var client = first.CreateHttpsClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var created = await client.PostAsJsonAsync("/api/chat/sessions", new { title = "گفتگو" }).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            sessionId = (await created.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true))!.Id;
            var hub = await HubConnection.ConnectAsync(first.Server, token).ConfigureAwait(true);
            await using var hubScope = hub.ConfigureAwait(true);
            AssertSuccess(await hub.InvokeAsync("JoinSession", sessionId).ConfigureAwait(true));
            var frames = await SendAsync(hub, sessionId, "clarify").ConfigureAwait(true);
            AssertSuccess(frames);
            Assert.Equal("کدام موضوع؟", string.Concat(Callbacks(frames, "ReceiveToken")
                .Select(frame => frame.GetProperty("arguments")[1].GetString())));
            using var scope = first.Services.CreateScope();
            var saved = await scope.ServiceProvider.GetRequiredService<IMessageRepository>()
                .FindLastAssistantOwnedAsync(sessionId, owner, default).ConfigureAwait(true);
            using var metadata = JsonDocument.Parse(saved!.MetadataJson!);
            Assert.Equal("clarify", metadata.RootElement.GetProperty("ragPending").GetProperty("userQuery").GetString());
        }
        var restarted = new ChatApiFactory(fixture, options);
        await using var restartedScope = restarted.ConfigureAwait(true);
        var reconnected = await HubConnection.ConnectAsync(restarted.Server, token).ConfigureAwait(true);
        await using var connectionScope = reconnected.ConfigureAwait(true);
        AssertSuccess(await reconnected.InvokeAsync("JoinSession", sessionId).ConfigureAwait(true));
        var resumed = await SendAsync(reconnected, sessionId, "شبکه").ConfigureAwait(true);
        AssertSuccess(resumed);
        Assert.Equal("پاسخ: شبکه", string.Concat(Callbacks(resumed, "ReceiveToken")
            .Select(frame => frame.GetProperty("arguments")[1].GetString())));
        using var read = restarted.Services.CreateScope();
        var messages = await read.ServiceProvider.GetRequiredService<IMessageRepository>()
            .ListOwnedAsync(sessionId, owner, 0, 20, default).ConfigureAwait(true);
        Assert.Equal(ExpectedMessages, messages.Select(message => message.Content));
        Assert.Equal(ExpectedSequences, messages.Select(message => message.Sequence));
        using var final = JsonDocument.Parse(messages[^1].MetadataJson!);
        Assert.Equal(JsonValueKind.Null, final.RootElement.GetProperty("ragPending").ValueKind);
    }

    [Fact]
    public async Task Python_corpus_denies_private_attachments_and_foreign_sessions_before_writing()
    {
        var factory = new ChatApiFactory(fixture, PythonOptions());
        await using var factoryScope = factory.ConfigureAwait(true);
        var owner = Guid.NewGuid();
        var token = fixture.CreateToken(owner);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var created = await client.PostAsJsonAsync("/api/chat/sessions", new { title = "shared corpus" }).ConfigureAwait(true);
        var sessionId = (await created.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true))!.Id;
        var hub = await HubConnection.ConnectAsync(factory.Server, token).ConfigureAwait(true);
        await using var hubScope = hub.ConfigureAwait(true);
        AssertSuccess(await hub.InvokeAsync("JoinSession", sessionId).ConfigureAwait(true));
        var attachment = await SendAsync(hub, sessionId, "private", [Guid.NewGuid()]).ConfigureAwait(true);
        Assert.True(attachment[^1].TryGetProperty("error", out _));
        var foreign = await HubConnection.ConnectAsync(factory.Server, fixture.CreateToken(Guid.NewGuid())).ConfigureAwait(true);
        await using var foreignScope = foreign.ConfigureAwait(true);
        var denied = await SendAsync(foreign, sessionId, "forbidden").ConfigureAwait(true);
        Assert.True(denied[^1].TryGetProperty("error", out _));
        using var scope = factory.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IMessageRepository>()
            .ListOwnedAsync(sessionId, owner, 0, 20, default).ConfigureAwait(true));
    }

    [Fact]
    public async Task Python_readiness_is_unavailable_when_the_runtime_or_indexes_are_missing()
    {
        var options = PythonOptions();
        options.RagRoot = Path.Combine(Path.GetTempPath(), "absent-rag-" + Guid.NewGuid().ToString("N"));
        var factory = new ChatApiFactory(fixture, options);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/ready").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private static Task<IReadOnlyList<JsonElement>> SendAsync(HubConnection hub, Guid sessionId, string question, Guid[]? attachments = null) =>
        hub.InvokeAsync("SendMessage", new
        {
            sessionId,
            requestId = Guid.NewGuid(),
            content = question,
            attachedFileIds = attachments ?? []
        });

    private static PythonRagOptions PythonOptions()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CRA.RagChatbot.sln"))) directory = directory.Parent;
        var root = directory?.FullName ?? throw new DirectoryNotFoundException("Cannot locate backend source root.");
        return new PythonRagOptions
        {
            PythonExecutable = PythonTestRuntime.Executable,
            RagRoot = Path.Combine(root, "CRA.RagService", "Bridge", "tests", "fixtures", "rag"),
            BridgePath = Path.Combine(root, "CRA.RagService", "Bridge", "rag_bridge.py")
        };
    }

    private static IEnumerable<JsonElement> Callbacks(IEnumerable<JsonElement> frames, string target) =>
        frames.Where(frame => frame.TryGetProperty("target", out var value) && value.GetString() == target);

    private static void AssertSuccess(IReadOnlyList<JsonElement> frames) => Assert.False(frames[^1].TryGetProperty("error", out _));
}
