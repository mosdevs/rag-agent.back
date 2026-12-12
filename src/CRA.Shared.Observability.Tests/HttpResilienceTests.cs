using System.Net;
using CRA.Shared.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Xunit;

namespace CRA.Shared.Observability.Tests;

public sealed class HttpResilienceTests
{
    [Fact]
    public async Task Idempotent_read_retries_transient_faults_with_a_bounded_attempt_count()
    {
        using var handler = new ScriptedHandler((call, _) => Task.FromResult(new HttpResponseMessage(
            call < 3 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)));
        using var provider = CreateServices(handler);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
        using var response = await client.GetAsync("https://upstream.test/resource").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("CONNECT")]
    [InlineData("OPTIONS")]
    [InlineData("TRACE")]
    public async Task Side_effecting_or_unsupported_methods_are_never_retried(string method)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var provider = CreateServices(handler);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://upstream.test/resource");
        using var response = await client.SendAsync(request).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Side_effecting_network_failures_are_never_retried(string method)
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection failed")));
        using var provider = CreateServices(handler);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://upstream.test/resource");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request)).ConfigureAwait(true);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Client_error_is_returned_without_retry()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)));
        using var provider = CreateServices(handler);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
        using var response = await client.GetAsync("https://upstream.test/resource").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Repeated_failures_open_circuit_and_preserve_the_existing_http_exception_contract()
    {
        using var handler = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var provider = CreateServices(handler);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
        for (var i = 0; i < 5; i++)
        {
            using var response = await client.PostAsync("https://upstream.test/resource", null).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync("https://upstream.test/resource", null)).ConfigureAwait(true);
        Assert.IsAssignableFrom<BrokenCircuitException>(exception.InnerException);
        Assert.Equal(5, handler.Calls);
    }

    [Fact]
    public async Task Caller_cancellation_stops_the_upstream_without_retrying_or_reclassifying_it()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ScriptedHandler(async (_, cancellation) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(true);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var provider = CreateServices(handler);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
        using var cancellation = new CancellationTokenSource();
        var request = client.PostAsync("https://upstream.test/resource", null, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request).ConfigureAwait(true);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Attempt_timeout_stops_hung_upstream_and_returns_an_http_failure()
    {
        using var handler = new ScriptedHandler(async (_, cancellation) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(true);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var provider = CreateServices(handler, shortTimeout: true);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("upstream");
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync("https://upstream.test/resource", null)).ConfigureAwait(true);
        Assert.IsType<TimeoutRejectedException>(exception.InnerException);
        Assert.Equal(1, handler.Calls);
    }

    private static ServiceProvider CreateServices(HttpMessageHandler handler, bool shortTimeout = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSharedApi();
        if (shortTimeout) services.ConfigureAll<HttpStandardResilienceOptions>(options => options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(1));
        services.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private sealed class ScriptedHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(++Calls, cancellationToken);
    }
}
