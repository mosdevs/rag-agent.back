using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Infrastructure.Rag;
using CRA.FileService.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using CRA.Shared.Messaging.Contracts.Files;
using Microsoft.Extensions.Options;
using Xunit;

namespace CRA.FileService.Tests.Contracts;

public sealed class ExternalRagDeliveryTests
{
    [Theory]
    [InlineData(ExternalRagOperation.Ingest, "api/rag/ingest")]
    [InlineData(ExternalRagOperation.Delete, "api/rag/delete")]
    public async Task Accepted_delivery_preserves_v1_payload_identity_and_service_credential(ExternalRagOperation operation, string path)
    {
        var notification = Notification(operation);
        using var handler = new ScriptedHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://rag.test.invalid/" + path, request.RequestUri?.ToString());
            Assert.Equal("Bearer service.jwt.token", request.Headers.Authorization?.ToString());
            Assert.Equal(notification.MessageId.ToString("D"), Assert.Single(request.Headers.GetValues("Idempotency-Key")));
            Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
            using var expected = JsonDocument.Parse(notification.Payload);
            using var actual = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(true));
            Assert.Equal(expected.RootElement.GetRawText(), actual.RootElement.GetRawText());
            return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{\"accepted\":true}") };
        });
        using var http = new HttpClient(handler);
        await Client(http).DeliverAsync(notification, default).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Only_durable_accepted_response_confirms_delivery(HttpStatusCode status)
    {
        var calls = 0;
        using var handler = new ScriptedHandler((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(status) { Content = new StringContent("private remote error") };
            response.Headers.Location = new Uri("https://other.test.invalid/");
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => Client(http).DeliverAsync(Notification(), default)).ConfigureAwait(true);
        Assert.Equal(status, exception.StatusCode);
        Assert.DoesNotContain("private remote error", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Oversized_acknowledgments_fail_with_or_without_content_length(bool contentLength)
    {
        using var handler = new ScriptedHandler((_, _) =>
        {
            HttpContent content = contentLength ? new StringContent(new string('x', 8193)) : new StreamContent(new UnseekableBytes(8193));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted) { Content = content });
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(http).DeliverAsync(Notification(), default)).ConfigureAwait(true);
    }

    [Fact]
    public async Task Caller_cancellation_reaches_remote_transport()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new ScriptedHandler(async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(true);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http).DeliverAsync(Notification(), cancellation.Token)).ConfigureAwait(true);
    }

    [Fact]
    public async Task Configured_deadline_stops_a_silent_remote()
    {
        using var handler = new ScriptedHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(true);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        using var http = new HttpClient(handler);
        var options = ValidOptions(); options.TimeoutSeconds = 1;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ExternalRagDelivery(http, Options.Create(options))
            .DeliverAsync(Notification(), default)).ConfigureAwait(true);
    }

    [Fact]
    public async Task Disabled_delivery_makes_no_http_request()
    {
        var calls = 0;
        using var handler = new ScriptedHandler((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)); });
        using var http = new HttpClient(handler);
        var client = new ExternalRagDelivery(http, Options.Create(new ExternalRagOptions()));
        Assert.False(client.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeliverAsync(Notification(), default)).ConfigureAwait(true);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("https://rag.test.invalid/", true)]
    [InlineData("http://127.0.0.1:9000/", true)]
    [InlineData("http://localhost:9000/", true)]
    [InlineData("http://rag.test.invalid/", false)]
    [InlineData("https://user:password@rag.test.invalid/", false)]
    [InlineData("https://rag.test.invalid/api/", false)]
    [InlineData("https://rag.test.invalid/?token=value", false)]
    [InlineData("https://rag.test.invalid/#fragment", false)]
    [InlineData("relative", false)]
    public void Enabled_options_limit_destinations_to_safe_root_origins(string url, bool expected)
    {
        var options = ValidOptions(); options.BaseUrl = url;
        Assert.Equal(expected, ExternalRagOptions.IsValid(options));
    }

    [Theory]
    [InlineData("zero-timeout")]
    [InlineData("long-timeout")]
    [InlineData("missing-token")]
    [InlineData("header-injection")]
    public void Enabled_options_reject_invalid_deadlines_and_credentials(string scenario)
    {
        var options = ValidOptions();
        if (scenario == "zero-timeout") options.TimeoutSeconds = 0;
        if (scenario == "long-timeout") options.TimeoutSeconds = 31;
        if (scenario == "missing-token") options.ServiceToken = string.Empty;
        if (scenario == "header-injection") options.ServiceToken = "token\r\nOther: value";
        Assert.False(ExternalRagOptions.IsValid(options));
        Assert.True(ExternalRagOptions.IsValid(new ExternalRagOptions()));
    }

    [Theory]
    [InlineData("missing-id")]
    [InlineData("empty-payload")]
    [InlineData("oversized-payload")]
    [InlineData("unknown-operation")]
    public async Task Invalid_notifications_fail_before_any_http_call(string scenario)
    {
        var calls = 0;
        using var handler = new ScriptedHandler((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)); });
        using var http = new HttpClient(handler);
        var original = Notification();
        var notification = scenario switch
        {
            "missing-id" => original with { MessageId = Guid.Empty },
            "empty-payload" => original with { Payload = string.Empty },
            "oversized-payload" => original with { Payload = new string('x', 16_385) },
            _ => original with { Operation = (ExternalRagOperation)99 }
        };
        await Assert.ThrowsAsync<ArgumentException>(() => Client(http).DeliverAsync(notification, default)).ConfigureAwait(true);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Registered_transport_does_not_follow_redirect_with_service_credentials()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = RespondRedirectAsync(listener, origin, timeout.Token);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["File:Rag:Enabled"] = "true",
            ["File:Rag:BaseUrl"] = origin,
            ["File:Rag:ServiceToken"] = "service.jwt.token"
        }).Build();
        using var provider = new ServiceCollection().AddFileInfrastructure(configuration).BuildServiceProvider();
        using var scope = provider.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IExternalRagDelivery>();
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.DeliverAsync(Notification(), timeout.Token)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Redirect, exception.StatusCode);
        await response.ConfigureAwait(true);
    }

    private static async Task RespondRedirectAsync(TcpListener listener, string origin, CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(true);
        var stream = connection.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        for (var count = 0; count < 100; count++)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(true);
            if (string.IsNullOrEmpty(line)) break;
        }
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\nLocation: " + origin + "/redirected\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cancellationToken).ConfigureAwait(true);
        listener.Stop();
    }

    private static ExternalRagDelivery Client(HttpClient http) => new(http, Options.Create(ValidOptions()));
    private static ExternalRagOptions ValidOptions() => new()
    { Enabled = true, BaseUrl = "https://rag.test.invalid/", ServiceToken = "service.jwt.token" };

    private static ExternalRagNotification Notification(ExternalRagOperation operation = ExternalRagOperation.Ingest)
    {
        var id = Guid.NewGuid(); var fileId = Guid.NewGuid(); var owner = Guid.NewGuid();
        var payload = operation == ExternalRagOperation.Ingest
            ? JsonSerializer.Serialize(new DocumentReadyForIngestionV1(id, fileId, owner, 3, "user_upload",
                $"/api/files/internal/{fileId}/extracted?userId={owner}&version=3", new string('a', 64), "file-extraction-v1",
                DateTimeOffset.UtcNow, fileId, null))
            : JsonSerializer.Serialize(new DocumentDeletedV1(id, fileId, owner, 4, DateTimeOffset.UtcNow, fileId, null));
        return new(id, operation, payload);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class UnseekableBytes(int count) : MemoryStream(new byte[count])
    {
        public override bool CanSeek => false;
    }
}
