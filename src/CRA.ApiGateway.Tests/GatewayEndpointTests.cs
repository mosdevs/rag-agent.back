using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace CRA.ApiGateway.Tests;

[Collection(GatewayCollection.Name)]
public sealed class GatewayEndpointTests(GatewayFixture fixture)
{
    [Theory]
    [InlineData("/api/auth/otp/send")]
    [InlineData("/api/auth/otp/verify")]
    [InlineData("/api/auth/refresh")]
    public async Task Anonymous_authentication_posts_reach_auth_without_access_token(string path)
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var response = await client.PostAsJsonAsync(path, new { }).ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"Unexpected {response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}");
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal("auth", forwarded.Service);
        Assert.Equal("POST", forwarded.Method);
        Assert.Equal(path, forwarded.Path);
        Assert.Empty(forwarded.Authorization);
    }

    [Theory]
    [InlineData("/api/auth/profile", "auth")]
    [InlineData("/api/chat/sessions", "chat")]
    [InlineData("/api/files", "files")]
    [InlineData("/api/files/123/download", "files")]
    [InlineData("/hubs/chat/negotiate", "chat")]
    [InlineData("/hubs/chat", "chat")]
    [InlineData("/hubs/chat/transport-subpath", "chat")]
    public async Task Protected_routes_validate_bearer_and_proxy_to_the_owned_service(string path, string service)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var anonymous = await client.PostAsync(path, null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var token = fixture.CreateToken();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = path.EndsWith("/ask", StringComparison.Ordinal) || path.EndsWith("/negotiate", StringComparison.Ordinal)
            ? await client.PostAsync(path, null).ConfigureAwait(true)
            : await client.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal(service, forwarded.Service);
        Assert.Equal(path, forwarded.Path);
        Assert.Equal("Bearer " + token, forwarded.Authorization);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("signature")]
    [InlineData("algorithm")]
    [InlineData("subject")]
    [InlineData("missing-subject")]
    public async Task Invalid_jwt_credentials_cannot_reach_the_proxy(string scenario)
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(scenario));
        using var response = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/files/internal/11111111-1111-1111-1111-111111111111/extracted")]
    [InlineData("/api/files/internal/11111111-1111-1111-1111-111111111111/ingested")]
    [InlineData("/api/rag/ingest")]
    [InlineData("/api/rag/ask")]
    [InlineData("/api/rag/reindex")]
    [InlineData("/api/rag/search")]
    [InlineData("/internal/status")]
    public async Task Internal_and_unpublished_operations_have_no_public_route(string path)
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        using var response = await client.PostAsync(path, null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Anonymous_auth_exemptions_do_not_include_other_methods_or_children()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var get = await client.GetAsync("/api/auth/otp/send").ConfigureAwait(true);
        using var child = await client.PostAsync("/api/auth/refresh/child", null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, child.StatusCode);
    }

    [Fact]
    public async Task Refresh_with_an_expired_access_token_still_reaches_authentication_service()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken("expired"));
        using var response = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = "opaque-refresh-credential" })
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal("auth", forwarded.Service);
        Assert.Equal("/api/auth/refresh", forwarded.Path);
    }

    [Fact]
    public async Task A_previous_signing_key_can_validate_tokens_during_rotation()
    {
        using var replacement = RSA.Create(2048);
        using var factory = new GatewayApiFactory(fixture, new Dictionary<string, string?>
        {
            ["Gateway:Jwt:KeyId"] = "replacement-key",
            ["Gateway:Jwt:PublicKeyPem"] = replacement.ExportSubjectPublicKeyInfoPem(),
            ["Gateway:Jwt:PreviousPublicKeys:gateway-test-key"] = fixture.PublicKeyPem
        });
        using var client = factory.CreateHttpsClient();
        var token = fixture.CreateToken();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal("Bearer " + token, forwarded.Authorization);
    }

    [Fact]
    public async Task Unsupported_query_credentials_are_removed_while_business_query_is_preserved()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        var token = fixture.CreateToken();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.GetAsync("/api/chat/sessions?access_token=unused-secret&limit=20").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal("?limit=20", forwarded.Query);
        Assert.Equal("Bearer " + token, forwarded.Authorization);
    }

    [Fact]
    public async Task Query_credentials_are_limited_to_secure_hub_transports()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        var query = "?access_token=" + Uri.EscapeDataString(fixture.CreateToken());
        using var rest = await client.GetAsync("/api/chat/sessions" + query).ConfigureAwait(true);
        using var negotiate = await client.PostAsync("/hubs/chat/negotiate" + query, null).ConfigureAwait(true);
        using var arbitraryHubGet = await client.GetAsync("/hubs/chat" + query).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, rest.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, arbitraryHubGet.StatusCode);

        using var insecure = new HttpRequestMessage(HttpMethod.Get, "http://localhost/hubs/chat" + query);
        insecure.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var insecureResponse = await client.SendAsync(insecure).ConfigureAwait(true);
        Assert.NotEqual(HttpStatusCode.OK, insecureResponse.StatusCode);

        using var secure = new HttpRequestMessage(HttpMethod.Get, "/hubs/chat" + query);
        secure.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var secureResponse = await client.SendAsync(secure).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, secureResponse.StatusCode);
        var forwarded = await secureResponse.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal("chat", forwarded.Service);
        Assert.Equal("/hubs/chat", forwarded.Path);
        Assert.Empty(forwarded.Query);
        Assert.StartsWith("Bearer ", forwarded.Authorization);
    }

    [Fact]
    public async Task Websocket_upgrade_and_frames_pass_through_to_chat()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var gateway = await KestrelGateway.StartAsync(fixture, timeout.Token).ConfigureAwait(true);
        await using var lifetime = gateway.ConfigureAwait(true);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("X-Forwarded-Proto", "https");
        socket.Options.SetRequestHeader("Origin", "https://frontend.test");
        var token = fixture.CreateToken();
        var requestUri = new UriBuilder(gateway.Address)
        {
            Scheme = "ws",
            Path = "/hubs/chat",
            Query = "id=transport-session&access_token=" + Uri.EscapeDataString(token)
        }.Uri;
        await socket.ConnectAsync(requestUri, timeout.Token).ConfigureAwait(true);
        var payload = Encoding.UTF8.GetBytes("سلام از مرورگر");
        await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(true);
        var buffer = new byte[1024];
        var received = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(true);
        Assert.Equal(WebSocketMessageType.Text, received.MessageType);
        Assert.True(received.EndOfMessage);
        Assert.Equal(payload, buffer[..received.Count]);
        var forwarded = Assert.Single(fixture.Requests.Where(request => request.Query == "?id=transport-session"));
        Assert.Equal("/hubs/chat", forwarded.Path);
        Assert.Equal("Bearer " + token, forwarded.Authorization);
    }

    [Fact]
    public async Task Streaming_tokens_flush_before_completion_and_disconnect_cancels_upstream()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var id = Guid.NewGuid().ToString("N");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream?stream=" + id);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token)
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token).ConfigureAwait(true));
        Assert.Equal("event: token", await reader.ReadLineAsync(timeout.Token).ConfigureAwait(true));
        Assert.Equal("data: سلام", await reader.ReadLineAsync(timeout.Token).ConfigureAwait(true));
        Assert.Equal(string.Empty, await reader.ReadLineAsync(timeout.Token).ConfigureAwait(true));
        cancellation.Cancel();
        response.Dispose();
        await fixture.WaitForStreamCancellationAsync(id, timeout.Token).ConfigureAwait(true);
    }

    [Fact]
    public async Task Cors_preflight_allows_only_configured_frontend_origin()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var permitted = Preflight("https://frontend.test");
        using var permittedResponse = await client.SendAsync(permitted).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, permittedResponse.StatusCode);
        Assert.Equal("https://frontend.test", Assert.Single(permittedResponse.Headers.GetValues("Access-Control-Allow-Origin")));
        using var rejected = Preflight("https://foreign.test");
        using var rejectedResponse = await client.SendAsync(rejected).ConfigureAwait(true);
        Assert.False(rejectedResponse.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Browser_signalr_negotiation_preflight_allows_client_headers()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/hubs/chat/negotiate");
        request.Headers.Add("Origin", "https://frontend.test");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type,x-signalr-user-agent,x-requested-with");
        using var response = await client.SendAsync(request).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("https://frontend.test", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Credentials")));
        var headers = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers"))
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var header in new[] { "authorization", "content-type", "x-signalr-user-agent", "x-requested-with" })
            Assert.Contains(headers, value => string.Equals(value, header, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Browser_signalr_preflight_rejects_unlisted_origins()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/hubs/chat/negotiate");
        request.Headers.Add("Origin", "https://foreign.test");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,x-requested-with");
        using var response = await client.SendAsync(request).ConfigureAwait(true);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Browser_signalr_preflight_does_not_allow_unlisted_headers()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/hubs/chat/negotiate");
        request.Headers.Add("Origin", "https://frontend.test");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,x-unapproved-header");
        using var response = await client.SendAsync(request).ConfigureAwait(true);
        var allowed = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers"))
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.DoesNotContain(allowed, value => string.Equals(value, "x-unapproved-header", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Browser_hub_transport_from_an_unlisted_origin_is_rejected()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        client.DefaultRequestHeaders.Add("Origin", "https://foreign.test");
        using var rejected = await client.GetAsync("/hubs/chat").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "https://frontend.test");
        using var permitted = await client.GetAsync("/hubs/chat").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, permitted.StatusCode);
        Assert.Equal("https://frontend.test", Assert.Single(permitted.Headers.GetValues("Access-Control-Allow-Origin")));
    }

    [Fact]
    public async Task Valid_correlation_and_w3c_trace_context_reach_upstream_without_duplicate_headers()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "browser-request_123.4");
        client.DefaultRequestHeaders.Add("traceparent", "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");
        using var response = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("browser-request_123.4", Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal("browser-request_123.4", forwarded.CorrelationId);
        Assert.StartsWith("00-0123456789abcdef0123456789abcdef-", forwarded.TraceParent);
    }

    [Fact]
    public async Task Httpclient_factory_propagates_correlation_and_w3c_context_between_services()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "browser-through-chat");
        client.DefaultRequestHeaders.Add("traceparent", "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");
        using var response = await client.GetAsync("/api/chat/outbound").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal("files", forwarded.Service);
        Assert.Equal("browser-through-chat", forwarded.CorrelationId);
        Assert.StartsWith("00-0123456789abcdef0123456789abcdef-", forwarded.TraceParent);
        Assert.Empty(forwarded.Authorization);
    }

    [Fact]
    public async Task Unhandled_service_errors_use_sanitized_problem_details_and_correlation()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "fault-request");
        using var response = await client.GetAsync("/api/chat/fault").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(500, body.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Unable to complete the request", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("fault-request", body.RootElement.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("private-diagnostic-secret", body.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.False(body.RootElement.TryGetProperty("exception", out _));
    }

    [Theory]
    [InlineData("invalid/value")]
    [InlineData("too long too long too long too long too long too long too long too long")]
    [InlineData("first,second")]
    public async Task Untrusted_correlation_values_are_replaced_before_forwarding(string incoming)
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Correlation-ID", incoming);
        using var response = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var correlation = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        Assert.True(Guid.TryParseExact(correlation, "N", out _));
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal(correlation, forwarded.CorrelationId);
    }

    [Fact]
    public async Task Security_headers_are_present_on_proxy_and_auth_failure_responses()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var anonymous = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        using var authenticated = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        foreach (var response in new[] { anonymous, authenticated })
        {
            Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
            Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
            Assert.Contains("default-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
            Assert.True(response.Headers.Contains("Strict-Transport-Security"));
        }
    }

    [Fact]
    public async Task User_rate_limits_return_retry_after_and_do_not_block_a_different_user()
    {
        using var factory = new GatewayApiFactory(fixture, new Dictionary<string, string?>
        {
            ["Gateway:RateLimiting:PermitLimit"] = "2"
        });
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        using var first = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        using var second = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        using var limited = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        using var anotherRoute = await client.GetAsync("/api/files").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, anotherRoute.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        using var other = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Anonymous_auth_requests_are_rate_limited_without_trusting_forwarded_identity()
    {
        using var factory = new GatewayApiFactory(fixture, new Dictionary<string, string?>
        {
            ["Gateway:RateLimiting:AnonymousPermitLimit"] = "1"
        });
        using var client = factory.CreateHttpsClient();
        using var first = await client.PostAsJsonAsync("/api/auth/otp/send", new { }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.99");
        using var limited = await client.PostAsJsonAsync("/api/auth/otp/send", new { }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
    }

    [Fact]
    public async Task Changing_valid_jwt_subjects_cannot_bypass_anonymous_route_peer_limit()
    {
        using var factory = new GatewayApiFactory(fixture, new Dictionary<string, string?>
        {
            ["Gateway:RateLimiting:AnonymousPermitLimit"] = "1"
        });
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        using var first = await client.PostAsJsonAsync("/api/auth/otp/send", new { }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken());
        using var limited = await client.PostAsJsonAsync("/api/auth/otp/send", new { }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
    }

    [Fact]
    public async Task The_same_access_token_on_distinct_peers_has_separate_anonymous_route_limits()
    {
        using var factory = new GatewayApiFactory(fixture, new Dictionary<string, string?>
        {
            ["Gateway:RateLimiting:AnonymousPermitLimit"] = "1"
        });
        var token = fixture.CreateToken();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var peer in new[] { "198.51.100.1", "198.51.100.2" })
        {
            var response = await factory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                context.Request.Scheme = "https";
                context.Request.Host = new HostString("gateway.test");
                context.Request.Method = "POST";
                context.Request.Path = "/api/auth/otp/send";
                context.Request.Headers.Authorization = "Bearer " + token;
            }, timeout.Token).ConfigureAwait(true);
            Assert.Equal(StatusCodes.Status200OK, response.Response.StatusCode);
        }
    }

    [Fact]
    public async Task Liveness_stays_healthy_while_readiness_aggregates_downstream_failures()
    {
        using var factory = new GatewayApiFactory(fixture);
        using var client = factory.CreateHttpsClient();
        using var ready = await client.GetAsync("/ready").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        fixture.UnreadyService = "files";
        try
        {
            using var unready = await client.GetAsync("/ready").ConfigureAwait(true);
            using var live = await client.GetAsync("/live").ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unready.StatusCode);
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            Assert.DoesNotContain(fixture.Addresses["files"], await unready.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
        }
        finally
        {
            fixture.UnreadyService = null;
        }
    }

    private static HttpRequestMessage Preflight(string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/chat/sessions");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type,x-correlation-id");
        return request;
    }
}
