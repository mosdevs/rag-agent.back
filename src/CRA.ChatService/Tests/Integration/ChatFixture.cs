using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using CRA.ChatService.Infrastructure.Persistence;
using Microsoft.Extensions.Options;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace CRA.ChatService.Tests.Integration;

[CollectionDefinition(Name)]
public sealed class ChatCollection : ICollectionFixture<ChatFixture>
{
    public const string Name = "Chat storage and transport";
}

public sealed class ChatFixture : IAsyncLifetime
{
    private IContainer? _mongo;
    private PostgreSqlContainer? _postgres;
    private readonly RSAParameters _privateKey;

    public ChatFixture()
    {
        using var rsa = RSA.Create(2048);
        PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem();
        _privateKey = rsa.ExportParameters(true);
    }

    public string MongoConnection { get; private set; } = string.Empty;
    public string MongoDatabaseName { get; } = "chat_tests_" + Guid.NewGuid().ToString("N");
    public string PostgresConnection { get; private set; } = string.Empty;
    public string PublicKeyPem { get; }
    public ChatMongoStore Store { get; private set; } = null!;
    public const string Issuer = "chat-test-issuer";
    public const string Audience = "chat-test-audience";
    public const string KeyId = "chat-test-key";

    public IMongoDatabase CreateMongo() => new MongoClient(MongoConnection).GetDatabase(MongoDatabaseName);

    public ChatDbContext CreateDb() => new(new DbContextOptionsBuilder<ChatDbContext>()
        .UseNpgsql(PostgresConnection, options => options.MigrationsHistoryTable("__EFMigrationsHistory", "chat")).Options);

    public async Task InitializeAsync()
    {
        MongoConnection = Environment.GetEnvironmentVariable("CHAT_TEST_MONGO") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(MongoConnection))
        {
            // A single disposable replica-set member exercises actual MongoDB transactions.
            _mongo = new ContainerBuilder().WithImage("mongo:7.0.16")
                .WithPortBinding(27017, true)
                .WithCommand("mongod", "--replSet", "rs0", "--bind_ip_all")
                .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(27017)).Build();
            await _mongo.StartAsync().ConfigureAwait(true);
            var initialized = await _mongo.ExecAsync(["mongosh", "--quiet", "--eval",
                "rs.initiate({_id:'rs0',members:[{_id:0,host:'localhost:27017'}]})"]).ConfigureAwait(true);
            if (initialized.ExitCode != 0)
                throw new InvalidOperationException("Unable to initialize the disposable MongoDB replica set.");
            MongoConnection = $"mongodb://{_mongo.Hostname}:{_mongo.GetMappedPublicPort(27017)}/?directConnection=true&replicaSet=rs0";
        }

        var admin = new MongoClient(MongoConnection).GetDatabase("admin");
        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!(await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1),
                   cancellationToken: startupTimeout.Token).ConfigureAwait(true)).GetValue("isWritablePrimary", false).AsBoolean)
            await Task.Delay(100, startupTimeout.Token).ConfigureAwait(true);

        Store = new ChatMongoStore(Options.Create(new ChatMongoOptions
        {
            ConnectionString = MongoConnection,
            DatabaseName = MongoDatabaseName
        }));
        await Store.InitializeAsync(startupTimeout.Token).ConfigureAwait(true);

        var postgres = Environment.GetEnvironmentVariable("CHAT_TEST_DATABASE");
        if (string.IsNullOrWhiteSpace(postgres))
        {
            _postgres = new PostgreSqlBuilder().WithImage("postgres:17.4-alpine").Build();
            await _postgres.StartAsync().ConfigureAwait(true);
            postgres = _postgres.GetConnectionString();
        }

        var connection = new NpgsqlConnectionStringBuilder(postgres) { Database = "postgres" };
        var sql = new NpgsqlConnection(connection.ConnectionString);
        await using (sql.ConfigureAwait(true))
        {
            await sql.OpenAsync().ConfigureAwait(true);
            var command = new NpgsqlCommand($"CREATE DATABASE \"{MongoDatabaseName}\"", sql);
            await using var commandScope = command.ConfigureAwait(true);
            await command.ExecuteNonQueryAsync().ConfigureAwait(true);
        }

        connection.Database = MongoDatabaseName;
        connection.Pooling = false;
        PostgresConnection = connection.ConnectionString;
        var db = CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        await db.Database.MigrateAsync().ConfigureAwait(true);
    }

    public string CreateToken(Guid userId, string scenario = "valid")
    {
        var now = DateTime.UtcNow;
        SecurityKey key = new RsaSecurityKey(_privateKey) { KeyId = KeyId };
        var algorithm = SecurityAlgorithms.RsaSha256;
        if (scenario == "signature")
        {
            using var other = RSA.Create(2048);
            key = new RsaSecurityKey(other.ExportParameters(true)) { KeyId = KeyId };
        }
        if (scenario == "algorithm")
        {
            key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId = KeyId };
            algorithm = SecurityAlgorithms.HmacSha256;
        }
        var token = new JwtSecurityToken(scenario == "issuer" ? "wrong" : Issuer,
            scenario == "audience" ? "wrong" : Audience,
            [new Claim("sub", scenario == "subject" ? "invalid" : userId.ToString())],
            scenario == "expired" ? now.AddMinutes(-20) : now.AddSeconds(-1),
            scenario == "expired" ? now.AddMinutes(-5) : now.AddMinutes(15),
            new SigningCredentials(key, algorithm));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task DisposeAsync()
    {
        if (!string.IsNullOrEmpty(MongoConnection))
            await new MongoClient(MongoConnection).DropDatabaseAsync(MongoDatabaseName).ConfigureAwait(true);
        if (!string.IsNullOrEmpty(PostgresConnection))
        {
            var db = CreateDb();
            await using var dbScope = db.ConfigureAwait(true);
            await db.Database.EnsureDeletedAsync().ConfigureAwait(true);
        }
        if (_mongo is not null) await _mongo.DisposeAsync().ConfigureAwait(true);
        if (_postgres is not null) await _postgres.DisposeAsync().ConfigureAwait(true);
    }
}
