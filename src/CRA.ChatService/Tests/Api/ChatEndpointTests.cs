using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Tests.Integration;
using Xunit;

namespace CRA.ChatService.Tests.Api;

[Collection(ChatCollection.Name)]
public sealed class ChatEndpointTests(ChatFixture fixture)
{
    [Fact]
    public async Task Session_lifecycle_uses_validated_subject_and_enforces_owner_on_every_route()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(owner));
        using var created = await client.PostAsJsonAsync("/api/chat/sessions", new { title = "گفتگو", userId = other }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var session = await created.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true);
        Assert.NotNull(session);
        Assert.Equal("گفتگو", session.Title);
        Assert.Equal(0, session.MessageCount);
        Assert.EndsWith($"/api/chat/sessions/{session.Id}", created.Headers.Location?.ToString());

        using var detail = await client.GetAsync($"/api/chat/sessions/{session.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(session, await detail.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true));
        using var list = await client.GetAsync("/api/chat/sessions?offset=0&limit=20").ConfigureAwait(true);
        var page = await list.Content.ReadFromJsonAsync<PageResponse<SessionResponse>>().ConfigureAwait(true);
        Assert.Equal(session.Id, Assert.Single(page!.Items).Id);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(other));
        using var hidden = await client.GetAsync($"/api/chat/sessions/{session.Id}").ConfigureAwait(true);
        using var renamed = await client.PutAsJsonAsync($"/api/chat/sessions/{session.Id}", new { title = "attacker" }).ConfigureAwait(true);
        using var removed = await client.DeleteAsync($"/api/chat/sessions/{session.Id}").ConfigureAwait(true);
        using var messages = await client.GetAsync($"/api/chat/sessions/{session.Id}/messages").ConfigureAwait(true);
        Assert.All(new[] { hidden, renamed, removed, messages }, response => Assert.Equal(HttpStatusCode.NotFound, response.StatusCode));
        Assert.Equal("application/problem+json", hidden.Content.Headers.ContentType?.MediaType);
        using var foreignList = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        Assert.Empty((await foreignList.Content.ReadFromJsonAsync<PageResponse<SessionResponse>>().ConfigureAwait(true))!.Items);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(owner));
        using var rename = await client.PutAsJsonAsync($"/api/chat/sessions/{session.Id}", new { title = "عنوان جدید" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        using var renamedDetail = await client.GetAsync($"/api/chat/sessions/{session.Id}").ConfigureAwait(true);
        Assert.Equal("عنوان جدید", (await renamedDetail.Content.ReadFromJsonAsync<SessionResponse>().ConfigureAwait(true))!.Title);
        using var deletion = await client.DeleteAsync($"/api/chat/sessions/{session.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
        using var deletedDetail = await client.GetAsync($"/api/chat/sessions/{session.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, deletedDetail.StatusCode);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("signature")]
    [InlineData("algorithm")]
    [InlineData("subject")]
    public async Task Rest_and_hub_negotiate_reject_invalid_bearer_credentials(string scenario)
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        if (scenario != "missing")
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(Guid.NewGuid(), scenario));
        using var rest = await client.GetAsync("/api/chat/sessions").ConfigureAwait(true);
        using var hub = await client.PostAsync("/hubs/chat/negotiate?negotiateVersion=1", null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, rest.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, hub.StatusCode);
    }

    [Fact]
    public async Task Query_tokens_are_accepted_only_for_https_hub_paths()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var query = "access_token=" + Uri.EscapeDataString(fixture.CreateToken(Guid.NewGuid()));
        using var rest = await client.GetAsync("/api/chat/sessions?" + query).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, rest.StatusCode);
        using var hub = await client.PostAsync("/hubs/chat/negotiate?negotiateVersion=1&" + query, null).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, hub.StatusCode);
        // Browser WebSocket/SSE transports are the only paths that need query credentials.
        var socket = await HubConnection.ConnectAsync(factory.Server, fixture.CreateToken(Guid.NewGuid())).ConfigureAwait(true);
        await using var socketScope = socket.ConfigureAwait(true);
        using var insecure = await client.PostAsync("http://localhost/hubs/chat/negotiate?negotiateVersion=1&" + query, null).ConfigureAwait(true);
        Assert.NotEqual(HttpStatusCode.OK, insecure.StatusCode);
    }

    [Theory]
    [InlineData("/api/chat/sessions?offset=-1&limit=20")]
    [InlineData("/api/chat/sessions?offset=0&limit=101")]
    [InlineData("/api/chat/messages/search?search=&limit=20")]
    public async Task Invalid_pagination_and_search_are_rejected(string route)
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(Guid.NewGuid()));
        using var response = await client.GetAsync(route).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Invalid_titles_are_rejected_and_swagger_describes_chat_routes()
    {
        var factory = new ChatApiFactory(fixture);
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(Guid.NewGuid()));
        using var empty = await client.PostAsJsonAsync("/api/chat/sessions", new { title = " " }).ConfigureAwait(true);
        using var oversized = await client.PostAsJsonAsync("/api/chat/sessions", new { title = new string('x', 201) }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        using var swagger = await client.GetAsync("/swagger/v1/swagger.json").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, swagger.StatusCode);
        using var document = JsonDocument.Parse(await swagger.Content.ReadAsStringAsync().ConfigureAwait(true));
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/chat/sessions", out var sessions));
        Assert.True(sessions.TryGetProperty("post", out _));
        Assert.True(paths.TryGetProperty("/api/chat/sessions/{id}/messages", out _));
        Assert.True(paths.TryGetProperty("/api/chat/messages/search", out _));
    }
}
