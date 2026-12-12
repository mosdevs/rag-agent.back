using CRA.FileService.Domain.Entities;
using CRA.FileService.Infrastructure.Storage;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CRA.FileService.Infrastructure.Persistence;

/// <summary>Rebuildable progress projection. PostgreSQL remains the authorization and state authority.</summary>
public sealed class FileProgressMirror(IOptions<FileStorageOptions> options)
{
    private readonly IMongoCollection<BsonDocument> _collection = new MongoClient(options.Value.ConnectionString)
        .GetDatabase(options.Value.DatabaseName).GetCollection<BsonDocument>("uploaded_files");

    public async Task ApplyAsync(UploadedFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        var id = file.Id.ToString("N");
        var filter = Builders<BsonDocument>.Filter.Eq("_id", id) &
            (Builders<BsonDocument>.Filter.Lte("version", file.Version) | Builders<BsonDocument>.Filter.Exists("version", false));
        var update = Builders<BsonDocument>.Update.Set("fileId", file.Id.ToString())
            .Set("userId", file.UserId.ToString()).Set("gridFsId", file.GridFsId)
            .Set("status", file.Status.ToString().ToLowerInvariant()).Set("progress", file.Progress)
            .Set("version", file.Version).Set("errorCode", file.ErrorCode is null ? (BsonValue)BsonNull.Value : new BsonString(file.ErrorCode))
            .Set("createdAt", file.CreatedAt.UtcDateTime).Set("updatedAt", file.UpdatedAt.UtcDateTime);
        try { await _collection.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false); }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // A newer revision already exists: an older delivery cannot rewind progress or resurrect deletion.
        }
    }
}
