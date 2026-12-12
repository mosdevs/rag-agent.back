using CRA.FileService.Infrastructure.Storage;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace CRA.FileService.Tests.Integration;

[Collection(FileCollection.Name)]
public sealed class GridFsFailureTests(FileFixture fixture)
{
    [Fact]
    public async Task Interrupted_upload_aborts_partial_chunks_and_tombstone_cleanup_removes_orphans()
    {
        var bucket = "failure_" + Guid.NewGuid().ToString("N");
        var storage = new GridFsFileStorage(Options.Create(new FileStorageOptions
        {
            ConnectionString = fixture.MongoConnection,
            DatabaseName = fixture.MongoDatabaseName,
            BucketName = bucket
        }));
        var id = Guid.NewGuid().ToString("N");
        using var content = new FailingStream();
        await Assert.ThrowsAsync<IOException>(() => storage.WriteAsync(id, content, "text/plain", default)).ConfigureAwait(true);
        var chunks = fixture.CreateMongo().GetCollection<BsonDocument>(bucket + ".chunks");
        Assert.Equal(0, await chunks.CountDocumentsAsync(new BsonDocument("files_id", id)).ConfigureAwait(true));
        var files = fixture.CreateMongo().GetCollection<BsonDocument>(bucket + ".files");
        Assert.Equal(0, await files.CountDocumentsAsync(new BsonDocument("_id", id)).ConfigureAwait(true));
        await chunks.InsertOneAsync(new BsonDocument
        {
            ["files_id"] = id,
            ["n"] = 0,
            ["data"] = new BsonBinaryData(new byte[32])
        }).ConfigureAwait(true);
        await storage.DeleteAsync(id, default).ConfigureAwait(true);
        await storage.DeleteAsync(id, default).ConfigureAwait(true);
        Assert.Equal(0, await chunks.CountDocumentsAsync(new BsonDocument("files_id", id)).ConfigureAwait(true));
    }

    private sealed class FailingStream : Stream
    {
        private int _remaining = 300_000;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_remaining == 0) throw new IOException("interrupted upstream stream");
            var size = Math.Min(buffer.Length, _remaining);
            buffer.Span[..size].Fill((byte)'x');
            _remaining -= size;
            return ValueTask.FromResult(size);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
