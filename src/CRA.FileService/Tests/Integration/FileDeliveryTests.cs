using System.Diagnostics;
using System.Text;
using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Domain.Entities;
using CRA.FileService.Infrastructure.Extraction;
using CRA.FileService.Infrastructure.Messaging;
using CRA.FileService.Infrastructure.Persistence;
using CRA.FileService.Infrastructure.Processing;
using CRA.FileService.Infrastructure.Storage;
using CRA.Shared.Kernel.Messaging;
using CRA.Shared.Messaging.Contracts.Files;
using CRA.Shared.Observability.Tracing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace CRA.FileService.Tests.Integration;

[Collection(FileCollection.Name)]
public sealed class FileDeliveryTests(FileFixture fixture)
{
    [Fact]
    public async Task Upload_scan_extract_and_durable_publish_preserve_message_identity_through_broker_failure()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CRA.RagChatbot",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        var clock = new AdjustableClock(DateTimeOffset.UtcNow);
        var publisher = new ControlledPublisher();
        using var services = Services(clock, publisher);
        var owner = Guid.NewGuid();
        var db = fixture.CreateDb();
        await using var dbLifetime = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        var storage = services.GetRequiredService<IFileStorage>();
        var extractor = new DocumentTextExtractor(Options.Create(new DocumentExtractionOptions()));
        var text = "سند آزمایشی برای پردازش و بازیابی";
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text));
        FluentResults.Result<CRA.FileService.Application.Contracts.FileResponse> result;
        ActivityTraceId originalTrace;
        using (var request = new Activity("upload-request").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            originalTrace = request.TraceId;
            result = await new UploadFileCommandHandler(repository, storage, extractor, clock)
                .Handle(new UploadFileCommand(owner, "private-name.txt", "text/plain", bytes), default).ConfigureAwait(true);
        }
        Assert.True(result.IsSuccess);
        var fileId = result.Value.Id;
        publisher.FailedFileId = fileId;
        var work = await db.Work.AsNoTracking().SingleAsync(x => x.FileId == fileId).ConfigureAwait(true);
        Assert.NotNull(work.TraceParent);
        using (var processing = DurableTraceContext.Start("files.process", work.TraceParent))
        {
            Assert.NotNull(processing);
            Assert.Equal(originalTrace, processing.TraceId);
            await new ProcessFileCommandHandler(repository, storage, extractor, new CleanScanner(), clock)
                .Handle(new ProcessFileCommand(owner, fileId), default).ConfigureAwait(true);
        }
        var extracted = (await repository.FindOwnedAsync(fileId, owner, default).ConfigureAwait(true))!;
        Assert.Equal(FileStatus.Extracted, extracted.Status);
        Assert.Equal(80, extracted.Progress);
        Assert.Equal(0, extracted.ChunkCount);
        var ready = await db.Outbox.AsNoTracking().SingleAsync(x => x.FileId == fileId && x.Kind == "rag.document.ready").ConfigureAwait(true);
        Assert.DoesNotContain(text, ready.Payload, StringComparison.Ordinal);
        Assert.DoesNotContain("private-name.txt", ready.Payload, StringComparison.Ordinal);
        var dispatcher = new FileOutboxDispatcher(services.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<FileOutboxDispatcher>.Instance);
        // The shared fixture may hold other independent test notifications; drain bounded batches to our own message.
        for (var batch = 0; batch < 30 && !publisher.Attempts.Any(x => x.Id == ready.Id); batch++)
            await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true);
        var failed = await db.Outbox.AsNoTracking().SingleAsync(x => x.Id == ready.Id).ConfigureAwait(true);
        Assert.Null(failed.DispatchedAt);
        Assert.Equal(1, failed.Attempts);
        publisher.FailedFileId = null;
        clock.Now = clock.Now.AddMinutes(1);
        for (var batch = 0; batch < 30; batch++)
        {
            await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true);
            if (await db.Outbox.AsNoTracking().AnyAsync(x => x.Id == ready.Id && x.DispatchedAt != null).ConfigureAwait(true)) break;
        }
        var attempts = publisher.Attempts.Where(x => x.Id == ready.Id).ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.Equal(attempts[0].Payload, attempts[1].Payload);
        Assert.All(attempts, attempt => Assert.Equal("rag.document.ready", attempt.Route));
        Assert.All(publisher.TraceIds.Where(attempt => attempt.Id == ready.Id),
            attempt => Assert.Equal(originalTrace, attempt.TraceId));
        Assert.Equal(2, publisher.TraceIds.Count(attempt => attempt.Id == ready.Id));
        var ingested = new DocumentIngestedV1(Guid.NewGuid(), fileId, owner, extracted.ExtractionVersion!.Value,
            extracted.ExtractedTextHash!, 3, clock.Now, fileId, ready.Id);
        await repository.ApplyIngestedAsync(ingested, clock.Now, default).ConfigureAwait(true);
        Assert.Equal(FileStatus.Ready, (await repository.FindOwnedAsync(fileId, owner, default).ConfigureAwait(true))!.Status);
    }

    [Fact]
    public async Task Optional_http_delivery_retries_same_identity_routes_only_rag_events_and_waits_for_ingestion_ack()
    {
        var clock = new AdjustableClock(DateTimeOffset.UtcNow);
        var publisher = new ControlledPublisher();
        var remote = new ControlledRagDelivery();
        using var services = new ServiceCollection().AddScoped(_ => fixture.CreateDb())
            .AddSingleton<TimeProvider>(clock).AddSingleton<IMessagePublisher>(publisher)
            .AddSingleton<IExternalRagDelivery>(remote).BuildServiceProvider();
        var db = fixture.CreateDb();
        await using var dbLifetime = db.ConfigureAwait(true);
        var file = UploadedFile.Create(Guid.NewGuid(), Guid.NewGuid(), "external.txt", "text/plain", 4,
            Guid.NewGuid().ToString("N"), clock.Now);
        file.CompleteUpload(4, clock.Now);
        file.CompleteProcessing(file.ExtractedTextId, new string('a', 64), clock.Now);
        db.Files.Add(file);
        var ready = new DocumentReadyForIngestionV1(Guid.NewGuid(), file.Id, file.UserId, file.ExtractionVersion!.Value,
            "user_upload", $"/api/files/internal/{file.Id}/extracted?userId={file.UserId}&version={file.ExtractionVersion.Value}",
            file.ExtractedTextHash!, "file-extraction-v1", clock.Now, file.Id, null);
        var deleted = new DocumentDeletedV1(Guid.NewGuid(), file.Id, file.UserId, file.Version + 1, clock.Now, file.Id, null);
        var uploaded = new DocumentUploadedV1(Guid.NewGuid(), file.Id, file.UserId, 1, "text/plain", clock.Now, file.Id, null);
        db.Outbox.AddRange(
            new FileOutboxEntry
            {
                Id = ready.MessageId,
                FileId = file.Id,
                Kind = "rag.document.ready",
                Payload = System.Text.Json.JsonSerializer.Serialize(ready),
                OccurredAt = clock.Now,
                NextAttemptAt = clock.Now
            },
            new FileOutboxEntry
            {
                Id = deleted.MessageId,
                FileId = file.Id,
                Kind = "file.document.deleted",
                Payload = System.Text.Json.JsonSerializer.Serialize(deleted),
                OccurredAt = clock.Now,
                NextAttemptAt = clock.Now
            },
            new FileOutboxEntry
            {
                Id = uploaded.MessageId,
                FileId = file.Id,
                Kind = "file.document.uploaded",
                Payload = System.Text.Json.JsonSerializer.Serialize(uploaded),
                OccurredAt = clock.Now,
                NextAttemptAt = clock.Now
            });
        await db.SaveChangesAsync().ConfigureAwait(true);
        var dispatcher = new FileOutboxDispatcher(services.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<FileOutboxDispatcher>.Instance);
        remote.FailedId = ready.MessageId;
        for (var batch = 0; batch < 30 && !remote.Attempts.Any(x => x.MessageId == ready.MessageId); batch++)
            await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true);
        var pending = await db.Outbox.AsNoTracking().SingleAsync(x => x.Id == ready.MessageId).ConfigureAwait(true);
        Assert.Null(pending.DispatchedAt);
        Assert.Equal(1, pending.Attempts);
        remote.FailedId = null;
        clock.Now = clock.Now.AddMinutes(1);
        for (var batch = 0; batch < 30; batch++)
        {
            await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true);
            if (await db.Outbox.AsNoTracking().CountAsync(x =>
                    (x.Id == ready.MessageId || x.Id == deleted.MessageId || x.Id == uploaded.MessageId) && x.DispatchedAt != null)
                .ConfigureAwait(true) == 3) break;
        }
        var attempts = remote.Attempts.Where(x => x.MessageId == ready.MessageId).ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.Equal(attempts[0], attempts[1]);
        Assert.Equal(ExternalRagOperation.Ingest, attempts[0].Operation);
        Assert.Equal(ExternalRagOperation.Delete, Assert.Single(remote.Attempts.Where(x => x.MessageId == deleted.MessageId)).Operation);
        Assert.DoesNotContain(publisher.Attempts, x => x.Id == ready.MessageId || x.Id == deleted.MessageId);
        Assert.Equal("file.document.uploaded", Assert.Single(publisher.Attempts.Where(x => x.Id == uploaded.MessageId)).Route);
        Assert.Equal(3, await db.Outbox.AsNoTracking().CountAsync(x =>
            (x.Id == ready.MessageId || x.Id == deleted.MessageId || x.Id == uploaded.MessageId) && x.DispatchedAt != null).ConfigureAwait(true));
        Assert.Equal(FileStatus.Extracted, (await db.Files.AsNoTracking().SingleAsync(x => x.Id == file.Id).ConfigureAwait(true)).Status);
    }

    [Fact]
    public async Task Deletion_denies_access_immediately_and_reconciliation_cleans_both_blobs_after_inflight_grace()
    {
        var clock = new AdjustableClock(DateTimeOffset.UtcNow);
        using var services = Services(clock, new ControlledPublisher());
        var storage = services.GetRequiredService<IFileStorage>();
        var db = fixture.CreateDb();
        await using var dbLifetime = db.ConfigureAwait(true);
        var repository = new FileRepository(db);
        var id = Guid.NewGuid();
        var file = UploadedFile.Create(id, Guid.NewGuid(), "cleanup.txt", "text/plain", 5, id.ToString("N"), clock.Now);
        await repository.CreateAsync(file, default).ConfigureAwait(true);
        using var original = new MemoryStream("input"u8.ToArray());
        using var text = new MemoryStream("text"u8.ToArray());
        await storage.WriteAsync(file.GridFsId, original, file.MimeType, default).ConfigureAwait(true);
        await storage.WriteAsync(file.ExtractedTextId, text, "text/plain", default).ConfigureAwait(true);
        Assert.True(await repository.MarkDeletedOwnedAsync(file.Id, file.UserId, clock.Now, default).ConfigureAwait(true));
        Assert.Null(await repository.FindOwnedAsync(file.Id, file.UserId, default).ConfigureAwait(true));
        var worker = new FileProcessingWorker(services.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<FileProcessingWorker>.Instance);
        using (var scope = services.CreateScope())
            await worker.ReconcileAsync(scope.ServiceProvider, default).ConfigureAwait(true);
        var bucket = fixture.CreateMongo().GetCollection<BsonDocument>("file_blobs.files");
        var filter = Builders<BsonDocument>.Filter.In("_id", new[] { file.GridFsId, file.ExtractedTextId });
        Assert.Equal(2, await bucket.CountDocumentsAsync(filter).ConfigureAwait(true));
        clock.Now = clock.Now.AddMinutes(7);
        using (var scope = services.CreateScope())
            await worker.ReconcileAsync(scope.ServiceProvider, default).ConfigureAwait(true);
        Assert.Equal(0, await bucket.CountDocumentsAsync(filter).ConfigureAwait(true));
        Assert.NotNull((await db.Work.AsNoTracking().SingleAsync(x => x.FileId == id).ConfigureAwait(true)).CleanupCompletedAt);
    }

    private ServiceProvider Services(TimeProvider clock, IMessagePublisher publisher)
    {
        var storageOptions = Options.Create(new FileStorageOptions
        { ConnectionString = fixture.MongoConnection, DatabaseName = fixture.MongoDatabaseName });
        return new ServiceCollection().AddScoped(_ => fixture.CreateDb()).AddScoped<FileRepository>()
            .AddSingleton(clock).AddSingleton(publisher).AddSingleton<IExternalRagDelivery>(new ControlledRagDelivery { Enabled = false })
            .AddSingleton<IFileStorage>(new GridFsFileStorage(storageOptions))
            .AddSingleton(new FileProgressMirror(storageOptions)).BuildServiceProvider();
    }

    private sealed class AdjustableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CleanScanner : IVirusScanner
    {
        public Task<VirusScanResult> ScanAsync(Stream content, CancellationToken cancellationToken) => Task.FromResult(VirusScanResult.Clean);
    }

    private sealed class ControlledRagDelivery : IExternalRagDelivery
    {
        public bool Enabled { get; set; } = true;
        public Guid? FailedId { get; set; }
        public List<ExternalRagNotification> Attempts { get; } = [];
        public Task DeliverAsync(ExternalRagNotification notification, CancellationToken cancellationToken)
        {
            Attempts.Add(notification);
            if (notification.MessageId == FailedId) throw new IOException("Controlled unavailable external RAG.");
            return Task.CompletedTask;
        }
    }

    private sealed class ControlledPublisher : IMessagePublisher
    {
        public Guid? FailedFileId { get; set; }
        public List<(Guid Id, string Route, string Payload)> Attempts { get; } = [];
        public List<(Guid Id, ActivityTraceId TraceId)> TraceIds { get; } = [];
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : class =>
            PublishAsync(@event, typeof(TEvent).Name, cancellationToken);
        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default) where TEvent : class
        {
            var id = (Guid)typeof(TEvent).GetProperty("MessageId")!.GetValue(@event)!;
            var fileId = (Guid)typeof(TEvent).GetProperty("FileId")!.GetValue(@event)!;
            Attempts.Add((id, routingKey, System.Text.Json.JsonSerializer.Serialize(@event)));
            TraceIds.Add((id, Activity.Current?.TraceId ?? default));
            if (fileId == FailedFileId) throw new IOException("Controlled unavailable broker.");
            return Task.CompletedTask;
        }
    }
}
