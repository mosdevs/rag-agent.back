using System.Net;
using System.Text.Json;
using CRA.AuthService.Infrastructure.Otp;
using Microsoft.Extensions.Options;
using Xunit;

namespace CRA.AuthService.Tests.Contracts;

public sealed class SmsIrClientTests
{
    [Fact]
    public async Task SendUsesSmsIrVerificationWireContract()
    {
        var calls = 0;
        using var handler = new StubHttpHandler(async (request, cancellationToken) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://sms.test/v1/send/verify", request.RequestUri?.AbsoluteUri);
            Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("x-api-key")));
            Assert.NotNull(request.Content);
            using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true));
            Assert.Equal("09123456789", json.RootElement.GetProperty("mobile").GetString());
            Assert.Equal(136721, json.RootElement.GetProperty("templateId").GetInt32());
            var parameter = Assert.Single(json.RootElement.GetProperty("parameters").EnumerateArray());
            Assert.Equal("CODE", parameter.GetProperty("name").GetString());
            Assert.Equal("004321", parameter.GetProperty("value").GetString());
            return JsonResponse(HttpStatusCode.OK, "{\"status\":1,\"data\":{\"messageId\":12}}");
        });
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        Assert.True(await client.SendAsync("+989123456789", "004321", CancellationToken.None).ConfigureAwait(true));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"status\":0}")]
    [InlineData(HttpStatusCode.OK, "{\"status\":\"1\"}")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "null")]
    [InlineData(HttpStatusCode.OK, "1")]
    [InlineData(HttpStatusCode.OK, "true")]
    [InlineData(HttpStatusCode.OK, "\"text\"")]
    [InlineData(HttpStatusCode.OK, "not-json")]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"status\":1}")]
    [InlineData(HttpStatusCode.InternalServerError, "{\"status\":1}")]
    public async Task ProviderRejectionOrMalformedResponseIsFailureWithoutRetry(HttpStatusCode status, string body)
    {
        var calls = 0;
        using var handler = new StubHttpHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse(status, body));
        });
        using var http = new HttpClient(handler);

        Assert.False(await CreateClient(http).SendAsync("+989123456789", "123456", CancellationToken.None).ConfigureAwait(true));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TransportFailureIsFailureWithoutRetry()
    {
        var calls = 0;
        using var handler = new StubHttpHandler((_, _) =>
        {
            calls++;
            throw new HttpRequestException("Provider connection failed.");
        });
        using var http = new HttpClient(handler);

        Assert.False(await CreateClient(http).SendAsync("+989123456789", "123456", CancellationToken.None).ConfigureAwait(true));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new StubHttpHandler((_, token) =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"status\":1}"));
        });
        using var http = new HttpClient(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateClient(http).SendAsync("+989123456789", "123456", cancellation.Token)).ConfigureAwait(true);
    }

    [Fact]
    public async Task ProviderTimeoutReturnsFailure()
    {
        using var handler = new StubHttpHandler((_, _) => throw new TaskCanceledException("Provider timeout."));
        using var http = new HttpClient(handler);

        Assert.False(await CreateClient(http).SendAsync("+989123456789", "123456", CancellationToken.None).ConfigureAwait(true));
    }

    [Fact]
    public async Task OversizedProviderResponseIsRejected()
    {
        using var handler = new StubHttpHandler((_, _) => Task.FromResult(
            JsonResponse(HttpStatusCode.OK, "{\"status\":1,\"message\":\"" + new string('a', 16 * 1024) + "\"}")));
        using var http = new HttpClient(handler);

        Assert.False(await CreateClient(http).SendAsync("+989123456789", "123456", CancellationToken.None).ConfigureAwait(true));
    }

    private static SmsIrClient CreateClient(HttpClient http) => new(http, Options.Create(new SmsOptions
    {
        ApiKey = "test-key",
        TemplateId = 136721,
        BaseUrl = "https://sms.test"
    }));

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string content) =>
        new(status) { Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
