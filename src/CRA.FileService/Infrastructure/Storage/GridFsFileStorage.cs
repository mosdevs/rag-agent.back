using System.Security.Cryptography;
using CRA.FileService.Application.Interfaces;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.GridFS;

namespace CRA.FileService.Infrastructure.Storage;

public sealed class FileStorageOptions
{
    public const string SectionName = "FileStorage";
    public string ConnectionString { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = "cra_files";
    public string BucketName { get; set; } = "file_blobs";
}

public sealed class GridFsFileStorage : IFileStorage
{
    private const long MaxBlobBytes = 50L * 1024 * 1024;
    private readonly IGridFSBucket<string> _bucket;
    private readonly IMongoCollection<BsonDocument> _chunks;

    public GridFsFileStorage(IOptions<FileStorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value;
        var client = new MongoClient(settings.ConnectionString);
        var database = client.GetDatabase(settings.DatabaseName);
        _chunks = database.GetCollection<BsonDocument>(settings.BucketName + ".chunks");
        _bucket = new GridFSBucket<string>(database,
            new GridFSBucketOptions
            {
                BucketName = settings.BucketName,
                ChunkSizeBytes = 255 * 1024,
                // Explicit concern also avoids the driver's null concern on an interrupted upload abort.
                WriteConcern = WriteConcern.WMajority
            });
    }

    public async Task WriteAsync(string storageId, Stream content, string mimeType, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageId);
        ArgumentNullException.ThrowIfNull(content);
        using var existing = await _bucket.FindAsync(Builders<GridFSFileInfo<string>>.Filter.Eq(file => file.Id, storageId),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        // A retry must prove it has identical bytes: otherwise an extraction hash could describe a different stored text.
        var stored = await existing.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (stored is not null)
        {
            var storedMime = stored.Metadata?.GetValue("mimeType", BsonNull.Value);
            if (storedMime is null || !storedMime.IsString || storedMime.AsString != mimeType)
                throw new FileContentException("The storage identity already contains a different document.");
            var candidate = await HashAsync(content, cancellationToken).ConfigureAwait(false);
            var original = await _bucket.OpenDownloadStreamAsync(storageId, cancellationToken: cancellationToken).ConfigureAwait(false);
            await using var originalScope = original.ConfigureAwait(false);
            var committed = await HashAsync(original, cancellationToken).ConfigureAwait(false);
            if (candidate.Size != committed.Size || !CryptographicOperations.FixedTimeEquals(candidate.Hash, committed.Hash))
                throw new FileContentException("The storage identity already contains a different document.");
            return;
        }
        var upload = await _bucket.OpenUploadStreamAsync(storageId, storageId,
            new GridFSUploadOptions { Metadata = new BsonDocument("mimeType", mimeType) }, cancellationToken).ConfigureAwait(false);
        await using var uploadScope = upload.ConfigureAwait(false);
        try
        {
            var buffer = new byte[64 * 1024];
            long size = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                size += read;
                if (size > MaxBlobBytes)
                    throw new FileContentException("File exceeds the maximum allowed size.");
                await upload.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            await upload.CloseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A partial upload has no files row and cannot be downloaded. Abort removes its chunks.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await upload.AbortAsync(cleanup.Token).ConfigureAwait(false); }
            catch (Exception exception) when (exception is MongoException or TimeoutException or OperationCanceledException or InvalidOperationException)
            {
                // PostgreSQL retains the reserved ID for the reconciliation worker to delete.
            }
            throw;
        }
    }

    public async Task<Stream> OpenReadAsync(string storageId, CancellationToken cancellationToken) =>
        await _bucket.OpenDownloadStreamAsync(storageId, cancellationToken: cancellationToken).ConfigureAwait(false);

    public async Task DeleteAsync(string storageId, CancellationToken cancellationToken)
    {
        try { await _bucket.DeleteAsync(storageId, cancellationToken).ConfigureAwait(false); }
        catch (GridFSFileNotFoundException) { /* Reconciliation is idempotent, including partial uploads. */ }
        await _chunks.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("files_id", storageId), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(long Size, byte[] Hash)> HashAsync(Stream content, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long size = 0;
        int read;
        while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            size += read;
            if (size > MaxBlobBytes) throw new FileContentException("File exceeds the maximum allowed size.");
            hash.AppendData(buffer, 0, read);
        }
        return (size, hash.GetHashAndReset());
    }
}
