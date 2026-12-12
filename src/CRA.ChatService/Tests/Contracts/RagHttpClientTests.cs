using System.Net;
using System.Text;
using System.Text.Json;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Infrastructure.Rag;
using Xunit;

namespace CRA.ChatService.Tests.Contracts;

public sealed class RagHttpClientTests
{
    private static readonly string[] ExpectedTokens = ["سلام", " دنیا"];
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
}
