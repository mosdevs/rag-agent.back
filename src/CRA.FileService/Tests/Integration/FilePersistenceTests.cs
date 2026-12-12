using CRA.Shared.Messaging.Contracts.Files;
using System.Text;
using System.Text.Json;
using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Domain.Entities;
using CRA.FileService.Infrastructure.Extraction;
using CRA.FileService.Infrastructure.Messaging;
using CRA.FileService.Infrastructure.Persistence;
using CRA.FileService.Infrastructure.Processing;
using CRA.FileService.Infrastructure.Storage;
using CRA.Shared.Kernel.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace CRA.FileService.Tests.Integration;

[Collection(FileCollection.Name)]
public sealed class FilePersistenceTests(FileFixture fixture)
{
    [Fact]
    public async Task Migration_matches_model_and_metadata_is_owned_and_notifications_are_transactional()
    {
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        Assert.False(db.Database.HasPendingModelChanges());
        var repository = new FileRepository(db);
        var file = NewFile();
        await repository.CreateAsync(file, default).ConfigureAwait(true);
        Assert.Null(await repository.FindOwnedAsync(file.Id, Guid.NewGuid(), default).ConfigureAwait(true));
        Assert.False(await repository.CompleteUploadAsync(file.Id, Guid.NewGuid(), 5, file.CreatedAt, default).ConfigureAwait(true));
        Assert.Empty(await db.Outbox.Where(x => x.FileId == file.Id).ToListAsync().ConfigureAwait(true));
        Assert.True(await repository.CompleteUploadAsync(file.Id, file.UserId, 5, file.CreatedAt, default).ConfigureAwait(true));
        Assert.False(await repository.CompleteUploadAsync(file.Id, file.UserId, 5, file.CreatedAt, default).ConfigureAwait(true));
        var row = Assert.Single(await db.Outbox.Where(x => x.FileId == file.Id).ToListAsync().ConfigureAwait(true));
        var payload = JsonSerializer.Deserialize<DocumentUploadedV1>(row.Payload)!;
        Assert.Equal(file.Id, payload.FileId);
        Assert.Equal(file.UserId, payload.UserId);
        Assert.Equal(row.Id, payload.MessageId);
        Assert.DoesNotContain(file.OriginalName, row.Payload, StringComparison.Ordinal);
        Assert.Equal("file.document.uploaded", row.Kind);
    }

    [Fact]
    public async Task Concurrent_claims_have_one_winner_and_expired_lease_recovers_after_worker_crash()
    {
        var file = await CreateProcessingAsync().ConfigureAwait(true);
        var now = file.CreatedAt;
        var leases = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var results = await Task.WhenAll(leases.Select(async lease =>
        {
            var context = fixture.CreateDb();
            await using var contextScope = context.ConfigureAwait(true);
            return await new FileRepository(context).TryClaimProcessingAsync(file.Id, file.UserId, lease,
                now, now.AddMinutes(5), default).ConfigureAwait(true);
        })).ConfigureAwait(true);
        Assert.Single(results.Where(x => x is not null));
        var winningLease = leases[Array.FindIndex(results, x => x is not null)];
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        Assert.Null(await repository.TryClaimProcessingAsync(file.Id, file.UserId, Guid.NewGuid(), now.AddMinutes(1), now.AddMinutes(6), default).ConfigureAwait(true));
        var recovered = Guid.NewGuid();
        Assert.NotNull(await repository.TryClaimProcessingAsync(file.Id, file.UserId, recovered, now.AddMinutes(6), now.AddMinutes(11), default).ConfigureAwait(true));
        Assert.False(await repository.CompleteProcessingAsync(file.Id, file.UserId, winningLease, file.ExtractedTextId,
            Hash, now.AddMinutes(6), default).ConfigureAwait(true));
        Assert.True(await repository.CompleteProcessingAsync(file.Id, file.UserId, recovered, file.ExtractedTextId,
            Hash, now.AddMinutes(6), default).ConfigureAwait(true));
        Assert.Equal(2, (await db.Work.SingleAsync(x => x.FileId == file.Id).ConfigureAwait(true)).Attempts);
    }

    [Fact]
    public async Task Deletion_blocks_late_processing_and_ingestion_acknowledgments()
    {
        var file = await CreateProcessingAsync().ConfigureAwait(true);
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        var lease = Guid.NewGuid();
        var now = file.CreatedAt;
        Assert.NotNull(await repository.TryClaimProcessingAsync(file.Id, file.UserId, lease, now, now.AddMinutes(5), default).ConfigureAwait(true));
        Assert.True(await repository.MarkDeletedOwnedAsync(file.Id, file.UserId, now.AddSeconds(1), default).ConfigureAwait(true));
        Assert.False(await repository.CompleteProcessingAsync(file.Id, file.UserId, lease, file.ExtractedTextId, Hash, now.AddSeconds(2), default).ConfigureAwait(true));
        await repository.ApplyIngestedAsync(Ack(file, 3), now.AddSeconds(3), default).ConfigureAwait(true);
        Assert.Null(await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true));
        var tombstone = await db.Files.AsNoTracking().SingleAsync(x => x.Id == file.Id).ConfigureAwait(true);
        Assert.Equal(FileStatus.Deleted, tombstone.Status);
        var notifications = await db.Outbox.Where(x => x.FileId == file.Id).Select(x => x.Kind).ToListAsync().ConfigureAwait(true);
        Assert.Contains("file.document.deleted", notifications);
        Assert.DoesNotContain("rag.document.ready", notifications);
        Assert.True((await db.Work.SingleAsync(x => x.FileId == file.Id).ConfigureAwait(true)).CleanupAfter >= now.AddMinutes(6));
    }

    [Fact]
    public async Task Matching_ingestion_ack_marks_ready_once_while_wrong_owner_hash_and_version_are_ignored()
    {
        var file = await CreateExtractedAsync().ConfigureAwait(true);
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        await repository.ApplyIngestedAsync(Ack(file, file.ExtractionVersion!.Value) with { UserId = Guid.NewGuid() }, file.CreatedAt, default).ConfigureAwait(true);
        await repository.ApplyIngestedAsync(Ack(file, file.ExtractionVersion.Value + 1), file.CreatedAt, default).ConfigureAwait(true);
        await repository.ApplyIngestedAsync(Ack(file, file.ExtractionVersion.Value) with { ExtractedTextHash = new string('b', 64) }, file.CreatedAt, default).ConfigureAwait(true);
        Assert.Equal(FileStatus.Extracted, (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!.Status);
        var notification = Ack(file, file.ExtractionVersion.Value);
        await repository.ApplyIngestedAsync(notification, file.CreatedAt, default).ConfigureAwait(true);
        await repository.ApplyIngestedAsync(notification, file.CreatedAt, default).ConfigureAwait(true);
        var ready = (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!;
        Assert.Equal(FileStatus.Ready, ready.Status);
        Assert.Equal(7, ready.ChunkCount);
        Assert.Equal(file.Version + 1, ready.Version);
        Assert.Equal(file.ExtractionVersion, ready.ExtractionVersion);
        Assert.Equal(1, await db.Inbox.CountAsync(x => x.Id == notification.MessageId).ConfigureAwait(true));
    }

    [Fact]
    public async Task Transient_failure_retries_then_quarantines_after_bounded_attempts()
    {
        var file = await CreateProcessingAsync().ConfigureAwait(true);
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        var now = file.CreatedAt;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var lease = Guid.NewGuid();
            Assert.NotNull(await repository.TryClaimProcessingAsync(file.Id, file.UserId, lease, now, now.AddMinutes(5), default).ConfigureAwait(true));
            Assert.True(await repository.FailProcessingAsync(file.Id, file.UserId, lease, "SCANNER_UNAVAILABLE", true,
                now, now.AddSeconds(30), default).ConfigureAwait(true));
            now = now.AddMinutes(1);
        }
        var failed = (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!;
        Assert.Equal(FileStatus.Failed, failed.Status);
        Assert.False(failed.CanDownload);
        Assert.Null(await repository.TryClaimProcessingAsync(file.Id, file.UserId, Guid.NewGuid(), now, now.AddMinutes(5), default).ConfigureAwait(true));
        Assert.Single(await db.Outbox.Where(x => x.FileId == file.Id && x.Kind == "file.document.failed").ToListAsync().ConfigureAwait(true));
    }

    [Fact]
    public async Task Gridfs_roundtrip_is_streamed_immutable_and_cleanup_is_idempotent()
    {
        var storage = Storage();
        var id = Guid.NewGuid().ToString("N");
        var bytes = Encoding.UTF8.GetBytes("مستند فارسی\nDocument");
        using var input = new MemoryStream(bytes);
        await storage.WriteAsync(id, input, "text/plain", default).ConfigureAwait(true);
        using var retry = new MemoryStream(bytes);
        await storage.WriteAsync(id, retry, "text/plain", default).ConfigureAwait(true);
        using var replacement = new MemoryStream("replacement"u8.ToArray());
        await Assert.ThrowsAsync<FileContentException>(() => storage.WriteAsync(id, replacement, "text/plain", default)).ConfigureAwait(true);
        var read = await storage.OpenReadAsync(id, default).ConfigureAwait(true);
        await using (read.ConfigureAwait(true))
        {
            using var buffer = new MemoryStream();
            await read.CopyToAsync(buffer).ConfigureAwait(true);
            Assert.Equal(bytes, buffer.ToArray());
        }
        await storage.DeleteAsync(id, default).ConfigureAwait(true);
        await storage.DeleteAsync(id, default).ConfigureAwait(true);
        var chunks = fixture.CreateMongo().GetCollection<BsonDocument>("file_blobs.chunks");
        Assert.Equal(0, await chunks.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("files_id", id)).ConfigureAwait(true));
    }

    [Fact]
    public async Task Mongo_progress_ignores_reordered_updates_and_preserves_tombstone()
    {
        var file = await CreateProcessingAsync().ConfigureAwait(true);
        var options = Options.Create(new FileStorageOptions { ConnectionString = fixture.MongoConnection, DatabaseName = fixture.MongoDatabaseName });
        var mirror = new FileProgressMirror(options);
        await mirror.ApplyAsync(file, default).ConfigureAwait(true);
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        await repository.MarkDeletedOwnedAsync(file.Id, file.UserId, file.CreatedAt.AddSeconds(1), default).ConfigureAwait(true);
        var deleted = await db.Files.AsNoTracking().SingleAsync(x => x.Id == file.Id).ConfigureAwait(true);
        await mirror.ApplyAsync(deleted, default).ConfigureAwait(true);
        await mirror.ApplyAsync(file, default).ConfigureAwait(true);
        var stored = await fixture.CreateMongo().GetCollection<BsonDocument>("uploaded_files")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", file.Id.ToString("N"))).SingleAsync().ConfigureAwait(true);
        Assert.Equal("deleted", stored["status"].AsString);
        Assert.Equal(deleted.Version, stored["version"].AsInt64);
        Assert.Equal(file.UserId.ToString(), stored["userId"].AsString);
    }

    private static readonly string Hash = new('a', 64);
    private static UploadedFile NewFile() => UploadedFile.Create(Guid.NewGuid(), Guid.NewGuid(), "document.txt", "text/plain", 0,
        Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
    private static DocumentIngestedV1 Ack(UploadedFile file, long version) => new(Guid.NewGuid(), file.Id, file.UserId, version,
        Hash, 7, file.CreatedAt, file.Id, null);
    private GridFsFileStorage Storage() => new(Options.Create(new FileStorageOptions
    { ConnectionString = fixture.MongoConnection, DatabaseName = fixture.MongoDatabaseName }));

    private async Task<UploadedFile> CreateProcessingAsync()
    {
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        var file = NewFile();
        await repository.CreateAsync(file, default).ConfigureAwait(true);
        await repository.CompleteUploadAsync(file.Id, file.UserId, 5, file.CreatedAt, default).ConfigureAwait(true);
        return (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!;
    }

    private async Task<UploadedFile> CreateExtractedAsync()
    {
        var file = await CreateProcessingAsync().ConfigureAwait(true);
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        var lease = Guid.NewGuid();
        await repository.TryClaimProcessingAsync(file.Id, file.UserId, lease, file.CreatedAt, file.CreatedAt.AddMinutes(5), default).ConfigureAwait(true);
        await repository.CompleteProcessingAsync(file.Id, file.UserId, lease, file.ExtractedTextId, Hash, file.CreatedAt, default).ConfigureAwait(true);
        return (await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true))!;
    }
}
