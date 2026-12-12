using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

namespace CRA.ChatService.Infrastructure.Persistence;

public sealed class ChatMongoOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = "cra_chat";
}

/// <summary>MongoDB is authoritative. Transactions require a replica set or sharded cluster.</summary>
public sealed class ChatMongoStore
{
    static ChatMongoStore()
    {
        // Driver 2.30 defaults to legacy V2 filter serialization. V3 is required so both
        // document serializers and expression filters honor the explicit standard UUID mapping.
#pragma warning disable CS0618 // This is the supported migration switch for the pinned 2.x driver.
        BsonDefaults.GuidRepresentationMode = GuidRepresentationMode.V3;
#pragma warning restore CS0618
        BsonSerializer.RegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
        // Driver 2.x's GUID attribute does not unwrap NullableSerializer; map optional UUIDs explicitly.
        BsonClassMap.RegisterClassMap<SessionDocument>(map =>
        {
            map.AutoMap();
            map.MapMember(document => document.GenerationId)
                .SetSerializer(new NullableSerializer<Guid>(new GuidSerializer(GuidRepresentation.Standard)));
        });
        BsonClassMap.RegisterClassMap<ChatOutboxDocument>(map =>
        {
            map.AutoMap();
            map.MapMember(document => document.ResourceMessageId)
                .SetSerializer(new NullableSerializer<Guid>(new GuidSerializer(GuidRepresentation.Standard)));
            map.MapMember(document => document.CausationId)
                .SetSerializer(new NullableSerializer<Guid>(new GuidSerializer(GuidRepresentation.Standard)));
        });
    }

    public ChatMongoStore(IOptions<ChatMongoOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = MongoClientSettings.FromConnectionString(options.Value.ConnectionString);
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(5);
        settings.ConnectTimeout = TimeSpan.FromSeconds(5);
        settings.SocketTimeout = TimeSpan.FromSeconds(10);
        settings.RetryWrites = true;
        Client = new MongoClient(settings);
        Database = Client.GetDatabase(options.Value.DatabaseName);
    }

    public IMongoClient Client { get; }
    public IMongoDatabase Database { get; }
    public IMongoCollection<SessionDocument> Sessions => Database.GetCollection<SessionDocument>("chat_sessions");
    public IMongoCollection<MessageDocument> Messages => Database.GetCollection<MessageDocument>("chat_messages");
    public IMongoCollection<GenerationDocument> Generations => Database.GetCollection<GenerationDocument>("chat_generations");
    public IMongoCollection<UserStreamDocument> UserStreams => Database.GetCollection<UserStreamDocument>("chat_user_streams");
    public IMongoCollection<ChatOutboxDocument> Outbox => Database.GetCollection<ChatOutboxDocument>("chat_outbox");

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var hello = await Database.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!hello.Contains("setName") && hello.GetValue("msg", "").AsString != "isdbgrid")
        {
            throw new InvalidOperationException("Chat requires MongoDB replica-set transactions.");
        }

        await Sessions.Indexes.CreateOneAsync(new CreateIndexModel<SessionDocument>(
            Builders<SessionDocument>.IndexKeys.Ascending(x => x.UserId).Ascending(x => x.IsDeleted).Descending(x => x.CreatedAt).Descending(x => x.Id)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await Messages.Indexes.CreateManyAsync([
            new CreateIndexModel<MessageDocument>(Builders<MessageDocument>.IndexKeys.Ascending(x => x.GenerationId).Ascending(x => x.Role), new CreateIndexOptions { Unique = true }),
            new CreateIndexModel<MessageDocument>(Builders<MessageDocument>.IndexKeys.Ascending(x => x.SessionId).Ascending(x => x.Sequence), new CreateIndexOptions { Unique = true }),
            new CreateIndexModel<MessageDocument>(Builders<MessageDocument>.IndexKeys.Ascending(x => x.UserId).Descending(x => x.CreatedAt).Descending(x => x.Id))
        ], cancellationToken).ConfigureAwait(false);
        await Outbox.Indexes.CreateOneAsync(new CreateIndexModel<ChatOutboxDocument>(
            Builders<ChatOutboxDocument>.IndexKeys.Ascending(x => x.DispatchedAt).Ascending(x => x.NextAttemptAt).Ascending(x => x.OccurredAt)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await Generations.Indexes.CreateOneAsync(new CreateIndexModel<GenerationDocument>(
            Builders<GenerationDocument>.IndexKeys.Ascending(x => x.SessionId).Ascending(x => x.UserId)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

public sealed class SessionDocument
{
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid Id { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid UserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public long MessageCount { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public long Version { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? GenerationId { get; set; }
    public DateTime? LeaseUntil { get; set; }
}

public sealed class MessageDocument
{
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid Id { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid SessionId { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid UserId { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid GenerationId { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public long Sequence { get; set; }
    public int TokenCount { get; set; }
    public string? MetadataJson { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class GenerationDocument
{
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid Id { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid SessionId { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid UserId { get; set; }
    public string Status { get; set; } = "started";
    public DateTime CreatedAt { get; set; }
    public DateTime LeaseUntil { get; set; }
}

public sealed class UserStreamDocument
{
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid Id { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid GenerationId { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid SessionId { get; set; }
    public DateTime LeaseUntil { get; set; }
}

public sealed class ChatOutboxDocument
{
    public string? TraceParent { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid Id { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid SessionId { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid UserId { get; set; }
    public Guid? ResourceMessageId { get; set; }
    [BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid CorrelationId { get; set; }
    public Guid? CausationId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public long Version { get; set; }
    public DateTime OccurredAt { get; set; }
    public DateTime? DispatchedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public bool Quarantined { get; set; }
}
