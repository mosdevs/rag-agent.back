using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Tests.Integration;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CRA.FileService.Tests.Api;

[Collection(FileCollection.Name)]
public sealed class FileEndpointTests(FileFixture fixture)
{
    private static readonly string[] PublicRoutes = ["/api/files", "/api/files/upload", "/api/files/{id}", "/api/files/{id}/download"];

    private static MultipartFormDataContent Upload(string content, string name = "گزارش.txt", string mimeType = "text/plain")
    {
        var body = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        body.Add(file, "file", name);
        return body;
    }

    private HttpClient Client(FileApiFactory factory, Guid userId)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(userId));
        return client;
    }

    [Theory]
    [InlineData("valid", HttpStatusCode.OK)]
    [InlineData("issuer", HttpStatusCode.Unauthorized)]
    [InlineData("audience", HttpStatusCode.Unauthorized)]
    [InlineData("signature", HttpStatusCode.Unauthorized)]
    [InlineData("algorithm", HttpStatusCode.Unauthorized)]
    [InlineData("expired", HttpStatusCode.Unauthorized)]
    [InlineData("subject", HttpStatusCode.Unauthorized)]
    public async Task List_ValidatesBearerIdentity(string scenario, HttpStatusCode expected)
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(Guid.NewGuid(), scenario));
        using var response = await client.GetAsync("/api/files").ConfigureAwait(true);
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Chat_attachment_uses_validated_owner_and_only_releases_scanned_extraction()
    {
        var factory = new FileApiFactory(fixture);
        await using var lifetime = factory.ConfigureAwait(true);
        var owner = Guid.NewGuid();
        using var client = Client(factory, owner);
        using var body = Upload("\uFEFFمتن خصوصی");
        using var uploaded = await client.PostAsync("/api/files/upload", body).ConfigureAwait(true);
        var file = (await uploaded.Content.ReadFromJsonAsync<FileResponse>().ConfigureAwait(true))!;
        var path = $"/api/files/internal/{file.Id}/attachment";
        using var anonymous = factory.CreateHttpsClient();
        using var denied = await anonymous.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var pending = await client.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        using (var scope = factory.Services.CreateScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<ISender>().Send(new ProcessFileCommand(owner, file.Id)).ConfigureAwait(true)).IsSuccess);
        using var foreign = Client(factory, Guid.NewGuid());
        using var forbidden = await foreign.GetAsync($"{path}?userId={owner}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        using var text = await client.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, text.StatusCode);
        Assert.True(text.Headers.CacheControl?.NoStore);
        Assert.Equal(file.OriginalName, text.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal("متن خصوصی", await text.Content.ReadAsStringAsync().ConfigureAwait(true));
        using var deleted = await client.DeleteAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await client.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Upload_Process_Download_Delete_EnforcesOwnershipAndQuarantine()
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        var owner = Guid.NewGuid();
        using var client = Client(factory, owner);
        using var body = Upload("سلام دنیا\nThis is a private document.");
        using var uploaded = await client.PostAsync("/api/files/upload", body).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var file = (await uploaded.Content.ReadFromJsonAsync<FileResponse>().ConfigureAwait(true))!;
        Assert.Equal("processing", file.Status);
        Assert.EndsWith(file.Id.ToString(), uploaded.Headers.Location!.ToString(), StringComparison.Ordinal);
        using var quarantine = await client.GetAsync($"/api/files/{file.Id}/download").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, quarantine.StatusCode);
        using var foreign = Client(factory, Guid.NewGuid());
        foreach (var suffix in new[] { "", "/download" })
        {
            using var denied = await foreign.GetAsync($"/api/files/{file.Id}{suffix}").ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        using var forbiddenDelete = await foreign.DeleteAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, forbiddenDelete.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new ProcessFileCommand(owner, file.Id)).ConfigureAwait(true);
            Assert.True(result.IsSuccess);
        }
        using var processed = await client.GetAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        var extracted = (await processed.Content.ReadFromJsonAsync<FileResponse>().ConfigureAwait(true))!;
        Assert.Equal("extracted", extracted.Status);
        Assert.Equal(0, extracted.ChunkCount);
        using var download = await client.GetAsync($"/api/files/{file.Id}/download").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("سلام دنیا\nThis is a private document.", await download.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        using var delete = await client.DeleteAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        using var hidden = await client.GetAsync($"/api/files/{file.Id}/download").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Theory]
    [InlineData("danger.exe", "application/octet-stream", "executable")]
    [InlineData("fake.pdf", "application/pdf", "not a PDF")]
    [InlineData("wrong.txt", "application/pdf", "text")]
    public async Task Upload_RejectsSpoofedOrUnsupportedFiles(string name, string mimeType, string content)
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = Client(factory, Guid.NewGuid());
        using var body = Upload(content, name, mimeType);
        using var response = await client.PostAsync("/api/files/upload", body).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upload_EnforcesStreamedSizeLimit()
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = Client(factory, Guid.NewGuid());
        using var body = new MultipartFormDataContent();
        using var payload = new StreamContent(new RepeatedReadStream(50L * 1024 * 1024 + 1));
        payload.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        body.Add(payload, "file", "large.txt");
        using var response = await client.PostAsync("/api/files/upload", body).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private sealed class RepeatedReadStream(long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, length - _position);
            buffer.AsSpan(offset, read).Fill((byte)'a');
            _position += read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, length - _position);
            buffer.Span[..read].Fill((byte)'a');
            _position += read;
            return ValueTask.FromResult(read);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Multipart_ExtraPartIsRejectedBeforeCreatingMetadata()
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = Client(factory, Guid.NewGuid());
        using var body = Upload("safe text");
        body.Add(new StringContent("forged"), "userId");
        using var response = await client.PostAsync("/api/files/upload", body).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var list = await client.GetAsync("/api/files").ConfigureAwait(true);
        var page = (await list.Content.ReadFromJsonAsync<FilePageResponse>().ConfigureAwait(true))!;
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task InternalExtraction_RejectsUserTokenAndAnonymousRequests()
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var anonymous = factory.CreateHttpsClient();
        var path = $"/api/files/internal/{Guid.NewGuid()}/extracted?userId={Guid.NewGuid()}&version=1";
        using var unauthenticated = await anonymous.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        using var client = Client(factory, Guid.NewGuid());
        using var user = await client.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, user.StatusCode);
    }

    [Theory]
    [InlineData("valid", HttpStatusCode.OK)]
    [InlineData("audience", HttpStatusCode.Unauthorized)]
    [InlineData("subject", HttpStatusCode.Unauthorized)]
    [InlineData("scope", HttpStatusCode.Forbidden)]
    public async Task InternalExtraction_ValidatesServiceIdentityOwnerAndVersion(string scenario, HttpStatusCode expected)
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        var owner = Guid.NewGuid();
        using var client = Client(factory, owner);
        using var body = Upload("متن خصوصی");
        using var uploaded = await client.PostAsync("/api/files/upload", body).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var file = (await uploaded.Content.ReadFromJsonAsync<FileResponse>().ConfigureAwait(true))!;
        using (var scope = factory.Services.CreateScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<ISender>().Send(new ProcessFileCommand(owner, file.Id)).ConfigureAwait(true)).IsSuccess);
        using var processed = await client.GetAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        var extracted = (await processed.Content.ReadFromJsonAsync<FileResponse>().ConfigureAwait(true))!;
        using var service = factory.CreateHttpsClient();
        service.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateIngestionToken(scenario));
        var path = $"/api/files/internal/{file.Id}/extracted?userId={owner}&version={extracted.Version}";
        using var response = await service.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.OK) return;
        Assert.Equal("متن خصوصی", await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        using var foreign = await service.GetAsync($"/api/files/internal/{file.Id}/extracted?userId={Guid.NewGuid()}&version={extracted.Version}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var wrongVersion = await service.GetAsync($"/api/files/internal/{file.Id}/extracted?userId={owner}&version={extracted.Version + 1}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Conflict, wrongVersion.StatusCode);
        using var deleted = await client.DeleteAsync($"/api/files/{file.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var hidden = await service.GetAsync(path).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task Public_openapi_excludes_internal_service_operations()
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/swagger/public-v1/swagger.json").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        var paths = document.RootElement.GetProperty("paths").EnumerateObject().Select(path => path.Name).Order().ToArray();
        Assert.Equal(PublicRoutes.Order(), paths);
    }

    [Fact]
    public async Task OpenApi_DescribesEveryFileRoute()
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/swagger/v1/swagger.json").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        var paths = json.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/files/internal/{id}/attachment", out _));
        foreach (var route in new[] { "/api/files", "/api/files/upload", "/api/files/{id}", "/api/files/{id}/download", "/api/files/internal/{id}/extracted", "/api/files/internal/{id}/ingested" })
            Assert.True(paths.TryGetProperty(route, out _), route);
    }
}
