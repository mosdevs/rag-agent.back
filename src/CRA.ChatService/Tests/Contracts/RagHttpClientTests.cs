using System.Net;
using System.Text;
using System.Text.Json;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Rag;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CRA.ChatService.Tests.Contracts;

public sealed class RagHttpClientTests
{
    private static readonly string[] ExpectedTokens = ["سلام", " دنیا"];
    [Theory]
    [InlineData(32000, true)]
    [InlineData(32001, false)]
    public async Task Sse_answer_budget_matches_persistable_message_limit(int length, bool accepted)
    {
        var wire = string.Concat(Enumerable.Range(0, length / 4000 + 1).Select(index =>
            "data: " + JsonSerializer.Serialize(new { token = new string('x', Math.Min(4000, length - Math.Min(length, index * 4000))) }) + "\n\n")) + "data: [DONE]\n\n";
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Stream(wire)));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://rag.test.invalid") };
        var client = new RagHttpClient(http, new Caller("trusted-user-jwt"));
        if (accepted) Assert.Equal(length, string.Concat(await CollectAsync(client, Request()).ConfigureAwait(true)).Length);
        else await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(client, Request())).ConfigureAwait(true);
    }
    [Fact]
    public async Task Sse_stream_forwards_trusted_credential_and_attachment_scope_and_requires_completion()
    {
        string? body = null;
        using var handler = new ScriptedHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://rag.test.invalid/api/rag/ask", request.RequestUri?.ToString());
            Assert.Equal("Bearer trusted-user-jwt", request.Headers.Authorization?.ToString());
            Assert.Equal("text/event-stream", Assert.Single(request.Headers.Accept).MediaType);
            body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(true);
            return Stream(": keepalive\r\ndata: {\"token\":\"سلام\"}\r\n\r\ndata: {\"token\":\" دنیا\"}\n\ndata: [DONE]\n\n");
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://rag.test.invalid") };
        var client = new RagHttpClient(http, new Caller("trusted-user-jwt"));
        var sessionId = Guid.NewGuid();
        var attachment = Guid.NewGuid();
        var tokens = await CollectAsync(client, new RagRequest(Guid.NewGuid(), sessionId, "پرسش", [attachment])).ConfigureAwait(true);
        Assert.Equal(ExpectedTokens, tokens);
        using var json = JsonDocument.Parse(body!);
        Assert.Equal("پرسش", json.RootElement.GetProperty("question").GetString());
        Assert.Equal(sessionId, json.RootElement.GetProperty("sessionId").GetGuid());
        Assert.Equal(attachment, json.RootElement.GetProperty("attachedFileIds")[0].GetGuid());
        Assert.False(json.RootElement.TryGetProperty("userId", out _));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("error")]
    [InlineData("malformed")]
    [InlineData("unicode")]
    [InlineData("oversized")]
    [InlineData("content-type")]
    public async Task Invalid_or_incomplete_upstream_streams_fail_without_committing_completion(string scenario)
    {
        var wire = scenario switch
        {
            "truncated" => "data: {\"token\":\"partial\"}\n\n",
            "error" => "event: error\ndata: {\"error\":\"private upstream error\"}\n\n",
            "malformed" => "data: {\"unexpected\":true}\n\n",
            "unicode" => "data: {\"token\":\"\\uD800\"}\n\n",
            "oversized" => "data: " + new string('x', 16_385) + "\n\n",
            _ => "data: [DONE]\n\n"
        };
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(Stream(wire,
            scenario == "content-type" ? "application/json" : "text/event-stream")));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://rag.test.invalid") };
        var client = new RagHttpClient(http, new Caller("trusted-user-jwt"));
        await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(client, Request())).ConfigureAwait(true);
    }

    [Fact]
    public async Task Missing_credentials_prevent_any_upstream_call()
    {
        var called = false;
        using var handler = new ScriptedHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(Stream("data: [DONE]\n\n"));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://rag.test.invalid") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(new RagHttpClient(http, new Caller(null)), Request())).ConfigureAwait(true);
        Assert.False(called);
    }

    [Fact]
    public async Task Caller_cancellation_reaches_upstream_transport()
    {
        using var source = new CancellationTokenSource();
        using var handler = new ScriptedHandler(async (_, cancellationToken) =>
        {
            source.Cancel();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(true);
            return Stream("data: [DONE]\n\n");
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://rag.test.invalid") };
        var client = new RagHttpClient(http, new Caller("trusted-user-jwt"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(Request(), source.Token).ConfigureAwait(true)) { }
        }).ConfigureAwait(true);
    }

    [Fact]
    public async Task Http_transport_relays_tokens_before_completion_and_forwards_only_trusted_identity()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionId = Guid.NewGuid();
        var fileId = Guid.NewGuid();
        string? authorization = null;
        string? accept = null;
        string? body = null;
        var server = await LoopbackServer.StartAsync(async context =>
        {
            authorization = context.Request.Headers.Authorization;
            accept = context.Request.Headers.Accept;
            using var reader = new StreamReader(context.Request.Body);
            body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(true);
            context.Response.ContentType = "text/event-stream";
            // Split a Persian UTF-8 code point across transport writes.
            var first = Encoding.UTF8.GetBytes("\uFEFFdata: {\"token\":\"سلام\"}\r\n\r\n");
            var split = Array.IndexOf(first, (byte)0xD8) + 1;
            await context.Response.Body.WriteAsync(first.AsMemory(0, split), context.RequestAborted).ConfigureAwait(true);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(true);
            await context.Response.Body.WriteAsync(first.AsMemory(split), context.RequestAborted).ConfigureAwait(true);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(true);
            await release.Task.WaitAsync(context.RequestAborted).ConfigureAwait(true);
            await context.Response.WriteAsync("data: {\"token\":\" دنیا\"}\n\ndata: [DONE]\n\n", context.RequestAborted).ConfigureAwait(true);
        }).ConfigureAwait(true);
        await using var serverLifetime = server.ConfigureAwait(true);
        using var http = new HttpClient { BaseAddress = server.Address };
        var client = new RagHttpClient(http, new Caller("trusted-user-jwt"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var enumerator = client.StreamAsync(new RagRequest(Guid.NewGuid(), sessionId, "پرسش", [fileId]), deadline.Token)
            .GetAsyncEnumerator(deadline.Token);
        await using var enumeratorLifetime = enumerator.ConfigureAwait(true);
        try
        {
            Assert.True(await enumerator.MoveNextAsync().ConfigureAwait(true));
            Assert.Equal("سلام", enumerator.Current);
            Assert.False(release.Task.IsCompleted);
            Assert.Equal("Bearer trusted-user-jwt", authorization);
            Assert.Equal("text/event-stream", accept);
            using var json = JsonDocument.Parse(body!);
            Assert.Equal("پرسش", json.RootElement.GetProperty("question").GetString());
            Assert.Equal(sessionId, json.RootElement.GetProperty("sessionId").GetGuid());
            Assert.Equal(fileId, json.RootElement.GetProperty("attachedFileIds")[0].GetGuid());
            Assert.False(json.RootElement.TryGetProperty("userId", out _));
            release.TrySetResult();
            Assert.True(await enumerator.MoveNextAsync().ConfigureAwait(true));
            Assert.Equal(" دنیا", enumerator.Current);
            Assert.False(await enumerator.MoveNextAsync().ConfigureAwait(true));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Clarification_question_is_a_complete_message_and_follow_up_keeps_session_scope()
    {
        var sessionId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var questions = new List<string>();
        var sessions = new List<Guid>();
        var server = await LoopbackServer.StartAsync(async context =>
        {
            using var json = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(true);
            questions.Add(json.RootElement.GetProperty("question").GetString()!);
            sessions.Add(json.RootElement.GetProperty("sessionId").GetGuid());
            context.Response.ContentType = "text/event-stream";
            var text = questions.Count == 1 ? "کدام بخش را می‌خواهید؟" : "پاسخ نهایی";
            await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new { token = text }) + "\n\ndata: [DONE]\n\n", context.RequestAborted).ConfigureAwait(true);
        }).ConfigureAwait(true);
        await using var serverLifetime = server.ConfigureAwait(true);
        using var http = new HttpClient { BaseAddress = server.Address };
        var client = new RagHttpClient(http, new Caller("trusted-user-jwt"));
        Assert.Equal("کدام بخش را می‌خواهید؟", Assert.Single(
            await CollectAsync(client, new RagRequest(userId, sessionId, "پرسش اولیه", [])).ConfigureAwait(true)));
        Assert.Equal("پاسخ نهایی", Assert.Single(
            await CollectAsync(client, new RagRequest(userId, sessionId, "بخش اول", [])).ConfigureAwait(true)));
        Assert.Collection(questions, question => Assert.Equal("پرسش اولیه", question), question => Assert.Equal("بخش اول", question));
        Assert.Equal(new[] { sessionId, sessionId }, sessions);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("error-without-space")]
    [InlineData("invalid-utf8")]
    public async Task Http_transport_rejects_incomplete_error_or_corrupt_streams(string scenario)
    {
        var server = await LoopbackServer.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            if (scenario == "invalid-utf8")
            {
                await context.Response.Body.WriteAsync("data: {\"token\":\""u8.ToArray(), context.RequestAborted).ConfigureAwait(true);
                await context.Response.Body.WriteAsync(new byte[] { 0xC3, 0x28 }, context.RequestAborted).ConfigureAwait(true);
                await context.Response.WriteAsync("\"}\n\ndata: [DONE]\n\n", context.RequestAborted).ConfigureAwait(true);
            }
            else
            {
                var wire = scenario == "truncated" ? "data: {\"token\":\"partial\"}\n\n" : "event:error\ndata: [DONE]\n\n";
                await context.Response.WriteAsync(wire, context.RequestAborted).ConfigureAwait(true);
            }
        }).ConfigureAwait(true);
        await using var serverLifetime = server.ConfigureAwait(true);
        using var http = new HttpClient { BaseAddress = server.Address };
        await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(new RagHttpClient(http, new Caller("trusted-user-jwt")), Request())).ConfigureAwait(true);
    }

    [Fact]
    public async Task Caller_cancellation_stops_an_active_http_response_body()
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = await LoopbackServer.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: {\"token\":\"partial\"}\n\n", context.RequestAborted).ConfigureAwait(true);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(true);
            try { await Task.Delay(Timeout.Infinite, context.RequestAborted).ConfigureAwait(true); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { disconnected.TrySetResult(); }
        }).ConfigureAwait(true);
        await using var serverLifetime = server.ConfigureAwait(true);
        using var http = new HttpClient { BaseAddress = server.Address };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var client = new RagHttpClient(http, new Caller("trusted-user-jwt"));
        var enumerator = client.StreamAsync(Request(), cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        await using var enumeratorLifetime = enumerator.ConfigureAwait(true);
        Assert.True(await enumerator.MoveNextAsync().ConfigureAwait(true));
        Assert.Equal("partial", enumerator.Current);
        var pendingRead = enumerator.MoveNextAsync().AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingRead).ConfigureAwait(true);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);
    }

    [Theory]
    [InlineData("https-root", true)]
    [InlineData("loopback-ipv4", true)]
    [InlineData("loopback-ipv6", true)]
    [InlineData("remote-http", false)]
    [InlineData("credentials", false)]
    [InlineData("query", false)]
    [InlineData("fragment", false)]
    [InlineData("subpath", false)]
    [InlineData("relative", false)]
    public void External_rag_origin_validation_allows_only_https_or_loopback_origins(string scenario, bool valid)
    {
        var url = scenario switch
        {
            "https-root" => "https://rag.example.test/",
            "loopback-ipv4" => "http://127.0.0.1:8000/",
            "loopback-ipv6" => "http://[::1]:8000/",
            "remote-http" => "http://rag.example.test/",
            "credentials" => "https://user:secret@rag.example.test/",
            "query" => "https://rag.example.test/?token=secret",
            "fragment" => "https://rag.example.test/#fragment",
            "subpath" => "https://rag.example.test/api/",
            _ => "/api/rag/ask"
        };
        Assert.Equal(valid, RagClientOptions.IsValid(new RagClientOptions { BaseUrl = url }));
    }

    private static RagRequest Request() => new(Guid.NewGuid(), Guid.NewGuid(), "question", []);

    private static async Task<IReadOnlyList<string>> CollectAsync(IRagClient client, RagRequest request)
    {
        var tokens = new List<string>();
        await foreach (var token in client.StreamAsync(request, default).ConfigureAwait(true)) tokens.Add(token);
        return tokens;
    }

    private static HttpResponseMessage Stream(string wire, string contentType = "text/event-stream") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(wire, Encoding.UTF8, contentType)
    };

    private sealed record Caller(string? AccessToken) : ICallerContext;

    private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class LoopbackServer(WebApplication application, Uri address) : IAsyncDisposable
    {
        public Uri Address { get; } = address;

        public static async Task<LoopbackServer> StartAsync(RequestDelegate handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AllowedHosts"] = "*" });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var application = builder.Build();
            application.MapPost("/api/rag/ask", handler);
            await application.StartAsync().ConfigureAwait(true);
            var addresses = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            return new LoopbackServer(application, new Uri(Assert.Single(addresses.Addresses)));
        }

        public ValueTask DisposeAsync() => application.DisposeAsync();
    }
}
