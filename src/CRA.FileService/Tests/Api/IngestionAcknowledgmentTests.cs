using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Domain.Entities;
using CRA.FileService.Infrastructure.Persistence;
using CRA.FileService.Tests.Integration;
using CRA.Shared.Messaging.Contracts.Files;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CRA.FileService.Tests.Api;

[Collection(FileCollection.Name)]
public sealed class IngestionAcknowledgmentTests(FileFixture fixture)
{
    [Theory]
    [InlineData("anonymous", HttpStatusCode.Unauthorized)]
    [InlineData("user", HttpStatusCode.Unauthorized)]
    [InlineData("audience", HttpStatusCode.Unauthorized)]
    [InlineData("subject", HttpStatusCode.Unauthorized)]
    [InlineData("read-only", HttpStatusCode.Forbidden)]
    public async Task CallbackRequiresExplicitServiceAcknowledgmentScope(string scenario, HttpStatusCode expected)
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        if (scenario != "anonymous")
            client.DefaultRequestHeaders.Authorization = new("Bearer", scenario == "user" ? fixture.CreateToken(Guid.NewGuid()) :
                fixture.CreateIngestionToken(scenario, scenario == "read-only" ? "files.extract.read" : "files.ingestion.ack"));
        var message = NewAcknowledgment();
        using var response = await client.PostAsJsonAsync($"/api/files/internal/{message.FileId}/ingested", message).ConfigureAwait(true);
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task CallbackAppliesMatchingVersionOnceAndCannotResurrectDeletion()
    {
        var now = DateTimeOffset.UtcNow;
        var db = fixture.CreateDb();
        await using var dbLifetime = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        var file = UploadedFile.Create(Guid.NewGuid(), Guid.NewGuid(), "private.txt", "text/plain", 4, Guid.NewGuid().ToString("N"), now);
        await repository.CreateAsync(file, default).ConfigureAwait(true);
        Assert.True(await repository.CompleteUploadAsync(file.Id, file.UserId, 4, now, default).ConfigureAwait(true));
        var lease = Guid.NewGuid();
        Assert.NotNull(await repository.TryClaimProcessingAsync(file.Id, file.UserId, lease, now, now.AddMinutes(5), default).ConfigureAwait(true));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("text")));
        Assert.True(await repository.CompleteProcessingAsync(file.Id, file.UserId, lease, file.ExtractedTextId, hash, now, default).ConfigureAwait(true));
        var extracted = (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!;
        var message = new FileIngestionAcknowledgment(Guid.NewGuid(), file.Id, file.UserId, extracted.ExtractionVersion!.Value,
            hash, 3, Guid.NewGuid(), Guid.NewGuid());
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", fixture.CreateIngestionToken(scope: "files.ingestion.ack"));
        foreach (var rejected in new[]
        {
            message with { MessageId = Guid.NewGuid(), UserId = Guid.NewGuid() },
            message with { MessageId = Guid.NewGuid(), Version = message.Version + 1 },
            message with { MessageId = Guid.NewGuid(), ExtractedTextHash = new string('a', 64) }
        })
        {
            using var response = await client.PostAsJsonAsync($"/api/files/internal/{file.Id}/ingested", rejected).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal(FileStatus.Extracted, (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!.Status);
        }
        for (var repeat = 0; repeat < 2; repeat++)
        {
            using var response = await client.PostAsJsonAsync($"/api/files/internal/{file.Id}/ingested", message).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        await repository.ApplyIngestedAsync(new DocumentIngestedV1(message.MessageId, message.FileId, message.UserId,
            message.Version, message.ExtractedTextHash, 99, now, message.CorrelationId, message.CausationId), now, default).ConfigureAwait(true);
        var ready = (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!;
        Assert.Equal(FileStatus.Ready, ready.Status);
        Assert.Equal(3, ready.ChunkCount);
        Assert.Equal(1, await db.Inbox.CountAsync(row => row.Id == message.MessageId).ConfigureAwait(true));
        Assert.True(await repository.MarkDeletedOwnedAsync(file.Id, file.UserId, now.AddSeconds(1), default).ConfigureAwait(true));
        using var late = await client.PostAsJsonAsync($"/api/files/internal/{file.Id}/ingested", message with { MessageId = Guid.NewGuid() }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, late.StatusCode);
        Assert.Null(await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true));
    }

    [Theory]
    [InlineData("route")]
    [InlineData("hash")]
    [InlineData("version")]
    [InlineData("contract")]
    public async Task CallbackRejectsInvalidPayloadBeforePersistence(string scenario)
    {
        var factory = new FileApiFactory(fixture);
        await using var factoryLifetime = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", fixture.CreateIngestionToken(scope: "files.ingestion.ack"));
        var message = NewAcknowledgment();
        message = scenario switch
        {
            "hash" => message with { ExtractedTextHash = new string('x', 64) },
            "version" => message with { Version = 0 },
            "contract" => message with { ContractVersion = 2 },
            _ => message
        };
        var routeId = scenario == "route" ? Guid.NewGuid() : message.FileId;
        using var response = await client.PostAsJsonAsync($"/api/files/internal/{routeId}/ingested", message).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private static FileIngestionAcknowledgment NewAcknowledgment() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        1, new string('a', 64), 3, Guid.NewGuid(), null);
}
