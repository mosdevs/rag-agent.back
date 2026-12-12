using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using CRA.Shared.Observability;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CRA.Shared.Observability.Tests;

public sealed class ApiTransportTests
{
    [Fact]
    public async Task Correlation_is_preserved_in_response_and_outbound_factory_client()
    {
        using var outbound = new RecordingHandler();
        var app = await CreateHostAsync(async context =>
        {
            using var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("downstream");
            using var response = await client.GetAsync("https://downstream.test/resource", context.RequestAborted).ConfigureAwait(true);
            await context.Response.WriteAsync("done", context.RequestAborted).ConfigureAwait(true);
        }, configureServices: services => services.AddHttpClient("downstream").ConfigurePrimaryHttpMessageHandler(() => outbound)).ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/resource");
        request.Headers.Add("X-Correlation-ID", "browser.request_123-4");
        using var response = await client.SendAsync(request).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("browser.request_123-4", Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        Assert.Equal("browser.request_123-4", outbound.CorrelationId);
    }

    [Fact]
    public async Task Missing_oversized_unsafe_or_multiple_correlation_values_are_replaced()
    {
        var app = await CreateHostAsync().ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        string?[] invalid = [null, "", new('a', 65), "unsafe value", "نام", "unsafe\nvalue"];
        foreach (var value in invalid)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/resource");
            if (value is not null) request.Headers.TryAddWithoutValidation("X-Correlation-ID", value);
            using var response = await client.SendAsync(request).ConfigureAwait(true);
            var generated = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
            Assert.Matches("^[a-f0-9]{32}$", generated);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
            Assert.Equal(generated, body.RootElement.GetProperty("correlationId").GetString());
        }
        using var multiple = new HttpRequestMessage(HttpMethod.Get, "/resource");
        multiple.Headers.Add("X-Correlation-ID", ["first", "second"]);
        using var multipleResponse = await client.SendAsync(multiple).ConfigureAwait(true);
        Assert.Matches("^[a-f0-9]{32}$", Assert.Single(multipleResponse.Headers.GetValues("X-Correlation-ID")));
    }

    [Fact]
    public async Task Maximum_valid_correlation_is_accepted()
    {
        var app = await CreateHostAsync().ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        var correlation = new string('a', 64);
        client.DefaultRequestHeaders.Add("X-Correlation-ID", correlation);
        using var response = await client.GetAsync("/resource").ConfigureAwait(true);
        Assert.Equal(correlation, Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
    }

    [Fact]
    public async Task Unhandled_fault_returns_sanitized_problem_and_logs_without_sensitive_values()
    {
        var logs = new RecordingLogs();
        var app = await CreateHostAsync(_ => Task.FromException(new InvalidOperationException("private-provider-response")), logs: logs).ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "fault-identity");
        using var response = await client.GetAsync("/failure?access_token=private-query-token").ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        using var body = JsonDocument.Parse(text);
        Assert.Equal(500, body.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Unable to complete the request", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("fault-identity", body.RootElement.GetProperty("traceId").GetString());
        Assert.Equal("fault-identity", body.RootElement.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("private", text, StringComparison.Ordinal);
        Assert.Contains(logs.Messages, line => line.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, line => line.Contains("private", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ErrorKind.Validation, 400)]
    [InlineData(ErrorKind.InvalidData, 400)]
    [InlineData(ErrorKind.OversizedBody, 413)]
    public async Task Expected_transport_faults_keep_their_status_without_details(ErrorKind kind, int expected)
    {
        var app = await CreateHostAsync(_ => Task.FromException(kind switch
        {
            ErrorKind.Validation => new ValidationException("private-validation"),
            ErrorKind.InvalidData => new InvalidDataException("private-parser"),
            _ => new BadHttpRequestException("private-request", StatusCodes.Status413PayloadTooLarge)
        })).ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/failure").ConfigureAwait(true);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal(expected, body.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Invalid request", body.RootElement.GetProperty("title").GetString());
        Assert.False(body.RootElement.TryGetProperty("detail", out _));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(429)]
    public async Task Empty_error_responses_use_problem_details_with_correlation(int status)
    {
        var app = await CreateHostAsync(context =>
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }).ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        using var response = await client.GetAsync("/resource").ConfigureAwait(true);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(status, body.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Correlation-ID")), body.RootElement.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Api_security_headers_forbid_active_content_and_framing()
    {
        var app = await CreateHostAsync().ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/resource").ConfigureAwait(true);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("default-src 'none'; frame-ancestors 'none'; base-uri 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        using var swagger = await client.GetAsync("/swagger/index.html").ConfigureAwait(true);
        Assert.False(swagger.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData(false, "http", "203.0.113.10")]
    [InlineData(true, "https", "198.51.100.20")]
    public async Task Forwarded_identity_and_scheme_require_an_explicit_trusted_proxy(bool trusted, string scheme, string remoteIp)
    {
        var app = await CreateHostAsync(trustedProxies: trusted ? ["203.0.113.10"] : []).ConfigureAwait(true);
        await using var appScope = app.ConfigureAwait(true);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/resource");
        request.Headers.Add("X-Forwarded-For", "198.51.100.20");
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await client.SendAsync(request).ConfigureAwait(true);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(scheme, body.RootElement.GetProperty("scheme").GetString());
        Assert.Equal(remoteIp, body.RootElement.GetProperty("remoteIp").GetString());
    }

    [Fact]
    public async Task Malformed_proxy_configuration_fails_startup()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() => CreateHostAsync(trustedProxies: ["https://proxy.invalid"])).ConfigureAwait(true);
    }

    private static async Task<WebApplication> CreateHostAsync(RequestDelegate? handler = null, string[]? trustedProxies = null,
        Action<IServiceCollection>? configureServices = null, RecordingLogs? logs = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection((trustedProxies ?? []).Select((ip, index) =>
            new KeyValuePair<string, string?>($"Api:TrustedProxies:{index}", ip)));
        builder.Logging.ClearProviders();
        if (logs is not null) builder.Logging.AddProvider(logs);
        builder.Services.AddSharedApi();
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
            return next(context);
        });
        app.UseSharedApi();
        app.Run(handler ?? (context => context.Response.WriteAsJsonAsync(new
        {
            correlationId = context.TraceIdentifier,
            scheme = context.Request.Scheme,
            remoteIp = context.Connection.RemoteIpAddress?.ToString()
        }, context.RequestAborted)));
        try
        {
            await app.StartAsync().ConfigureAwait(true);
            return app;
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(true);
            throw;
        }
    }

    public enum ErrorKind { Validation, InvalidData, OversizedBody }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        internal string? CorrelationId { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CorrelationId = request.Headers.GetValues("X-Correlation-ID").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class RecordingLogs : ILoggerProvider
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Messages);
        public void Dispose() { }

        private sealed class RecordingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception) + exception?.ToString());
        }
    }
}
