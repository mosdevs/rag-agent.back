using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace CRA.ApiGateway.Tests;

[Collection(GatewayCollection.Name)]
public sealed class GatewayDocumentationTests(GatewayFixture fixture)
{
    [Fact]
    public async Task Development_swagger_ui_lists_only_the_three_public_backend_documents()
    {
        using var factory = new GatewayApiFactory(fixture) { EnvironmentName = "Development" };
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/swagger/index.html").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        foreach (var service in new[] { "auth", "chat", "files" })
            Assert.Contains($"/docs/{service}/openapi.json", html, StringComparison.Ordinal);
        Assert.DoesNotContain("/docs/rag/", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("auth", "/swagger/v1/swagger.json")]
    [InlineData("chat", "/swagger/v1/swagger.json")]
    [InlineData("files", "/swagger/public-v1/swagger.json")]
    public async Task Development_document_gets_proxy_to_exact_public_specs(string service, string expectedPath)
    {
        using var factory = new GatewayApiFactory(fixture) { EnvironmentName = "Development" };
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync($"/docs/{service}/openapi.json").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = await response.Content.ReadFromJsonAsync<ForwardedRequest>().ConfigureAwait(true);
        Assert.NotNull(forwarded);
        Assert.Equal(service, forwarded.Service);
        Assert.Equal(expectedPath, forwarded.Path);
        Assert.Empty(forwarded.Authorization);
    }

    [Theory]
    [InlineData("Production", "GET", "/swagger/index.html")]
    [InlineData("Production", "GET", "/docs/auth/openapi.json")]
    [InlineData("Development", "POST", "/docs/chat/openapi.json")]
    [InlineData("Development", "GET", "/docs/rag/openapi.json")]
    [InlineData("Development", "GET", "/docs/files/internal")]
    [InlineData("Development", "GET", "/docs/auth/openapi.json/extra")]
    public async Task Documentation_is_disabled_in_production_and_does_not_publish_wildcard_routes(
        string environment, string method, string path)
    {
        using var factory = new GatewayApiFactory(fixture) { EnvironmentName = environment };
        using var client = factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request).ConfigureAwait(true);
        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }
}
