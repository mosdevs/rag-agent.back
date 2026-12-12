using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRA.AuthService.Infrastructure.Authentication;
using CRA.FileService.Application.Contracts;
using CRA.Shared.Messaging.Contracts.Files;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CRA.IntegrationTests;

/// <summary>A controlled HTTP contract peer, not the Python engine or an implementation of retrieval.</summary>
internal sealed class ControlledRag(BackendFixture fixture) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, (DocumentReadyForIngestionV1 Event, string Text)> _accepted = new();
    private WebApplication _app = null!;
    internal string Origin { get; private set; } = string.Empty;
    internal HttpClient FileClient { get; set; } = null!;
    internal Guid LastUser { get; private set; }
    internal Guid LastSession { get; private set; }
    internal Guid[] LastAttachments { get; private set; } = [];
    internal string? LastBearer { get; private set; }
    internal bool TruncateNextResponse { get; set; }
    internal string Stage { get; private set; } = "not-called";
    internal bool HasAccepted(Guid fileId) => _accepted.ContainsKey(fileId);

    internal static async Task<ControlledRag> StartAsync(BackendFixture fixture)
    {
        var peer = new ControlledRag(fixture);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        // API project references copy their settings to the test output. The controlled
        // peer has its own configuration and must not inherit localhost host filtering.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AllowedHosts"] = "127.0.0.1" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 32 * 1024);
        peer._app = builder.Build();
        peer._app.Use(async (context, next) =>
        {
            try { await next(context).ConfigureAwait(false); }
            catch (Exception exception) { peer.Stage += ":" + exception.GetType().Name; throw; }
        });
        peer._app.MapPost("/api/rag/ingest", peer.IngestAsync);
        peer._app.MapPost("/api/rag/delete", peer.DeleteAsync);
        peer._app.MapPost("/api/rag/ask", peer.AskAsync);
        await peer._app.StartAsync().ConfigureAwait(true);
        peer.Origin = peer._app.Urls.Single() + "/";
        return peer;
    }

    private ClaimsPrincipal? Caller(HttpContext context, string audience, string? scope = null)
    {
        var bearer = context.Request.Headers.Authorization.ToString();
        if (!bearer.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
        var parameters = JwtKeyMaterial.CreateValidationParameters(fixture.Jwt);
        parameters.ValidAudience = audience;
        try
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var principal = handler.ValidateToken(bearer[7..], parameters, out _);
            if (scope is not null && (principal.FindFirst("sub")?.Value != "rag-service" || principal.FindFirst("scope")?.Value != scope))
                return null;
            return principal;
        }
        catch (Microsoft.IdentityModel.Tokens.SecurityTokenException) { return null; }
    }

    private async Task IngestAsync(HttpContext context)
    {
        Stage = "ingest-auth";
        if (Caller(context, "acceptance-rag-ingestion", "rag.ingest") is null)
        {
            context.Response.StatusCode = 401;
            return;
        }
        var notification = await JsonSerializer.DeserializeAsync<DocumentReadyForIngestionV1>(context.Request.Body,
            cancellationToken: context.RequestAborted).ConfigureAwait(false) ?? throw new InvalidDataException("Missing notification.");
        Stage = "ingest-envelope";
        Assert.Equal(notification.MessageId.ToString("D"), context.Request.Headers["Idempotency-Key"]);
        Assert.Equal("user_upload", notification.SourceType);
        Assert.Equal($"/api/files/internal/{notification.FileId}/extracted?userId={notification.UserId}&version={notification.Version}", notification.ContentPath);
        using var request = new HttpRequestMessage(HttpMethod.Get, notification.ContentPath);
        request.Headers.Authorization = new("Bearer", fixture.ServiceToken("acceptance-file-ingestion", "files.extract.read"));
        using var response = await FileClient.SendAsync(request, context.RequestAborted).ConfigureAwait(false);
        Stage = "ingest-fetch-" + (int)response.StatusCode;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(context.RequestAborted).ConfigureAwait(false);
        Assert.Equal(notification.ExtractedTextHash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant());
        _accepted[notification.FileId] = (notification, text);
        Stage = "ingest-accepted";
        context.Response.StatusCode = StatusCodes.Status202Accepted;
    }

    internal async Task AcknowledgeAsync(Guid fileId)
    {
        var accepted = _accepted[fileId].Event;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/files/internal/{fileId}/ingested")
        {
            Content = JsonContent.Create(new FileIngestionAcknowledgment(Guid.NewGuid(), fileId, accepted.UserId,
                accepted.Version, accepted.ExtractedTextHash, 1, accepted.CorrelationId, accepted.MessageId))
        };
        request.Headers.Authorization = new("Bearer", fixture.ServiceToken("acceptance-file-ingestion", "files.ingestion.ack"));
        using var response = await FileClient.SendAsync(request).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task DeleteAsync(HttpContext context)
    {
        if (Caller(context, "acceptance-rag-ingestion", "rag.ingest") is null)
        {
            context.Response.StatusCode = 401;
            return;
        }
        var notification = await JsonSerializer.DeserializeAsync<DocumentDeletedV1>(context.Request.Body,
            cancellationToken: context.RequestAborted).ConfigureAwait(false) ?? throw new InvalidDataException("Missing deletion.");
        Assert.Equal(notification.MessageId.ToString("D"), context.Request.Headers["Idempotency-Key"]);
        _accepted.TryRemove(notification.FileId, out _);
        context.Response.StatusCode = StatusCodes.Status202Accepted;
    }

    private async Task AskAsync(HttpContext context)
    {
        Stage = "ask-auth";
        var principal = Caller(context, fixture.Jwt.Audience);
        if (!Guid.TryParse(principal?.FindFirst("sub")?.Value, out var userId))
        {
            context.Response.StatusCode = 401;
            return;
        }
        using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        Stage = "ask-body";
        var root = body.RootElement;
        Assert.False(root.TryGetProperty("userId", out _));
        LastUser = userId;
        LastBearer = context.Request.Headers.Authorization.ToString()[7..];
        LastSession = root.GetProperty("sessionId").GetGuid();
        LastAttachments = root.GetProperty("attachedFileIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();
        if (LastAttachments.Any(id => !_accepted.TryGetValue(id, out var accepted) || accepted.Event.UserId != userId))
        {
            context.Response.StatusCode = 403;
            return;
        }
        var answer = LastAttachments.Length == 0 ? "پاسخ آزمایشی" : _accepted[Assert.Single(LastAttachments)].Text;
        Stage = "ask-sse";
        context.Response.ContentType = "text/event-stream";
        await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new { token = answer }) + "\n\n", context.RequestAborted).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        if (TruncateNextResponse) { TruncateNextResponse = false; return; }
        await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        FileClient?.Dispose();
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
