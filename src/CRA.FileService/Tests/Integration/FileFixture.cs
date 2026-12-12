using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using CRA.FileService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Driver;
using MongoDB.Bson;
using Npgsql;
using Testcontainers.MongoDb;
using Testcontainers.PostgreSql;
using Xunit;

namespace CRA.FileService.Tests.Integration;

[CollectionDefinition(Name)]
public sealed class FileCollection : ICollectionFixture<FileFixture>
{
    public const string Name = "File persistence and transport";
}

public sealed class FileFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _postgres;
    private MongoDbContainer? _mongo;
    private readonly RSAParameters _privateKey;

    public FileFixture()
    {
        using var rsa = RSA.Create(2048);
        PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem();
        _privateKey = rsa.ExportParameters(true);
    }

    public string MongoConnection { get; private set; } = string.Empty;
    public string MongoDatabaseName { get; } = "files_tests_" + Guid.NewGuid().ToString("N");
    public string PostgresConnection { get; private set; } = string.Empty;
    public string PublicKeyPem { get; }
    public const string Issuer = "files-test-issuer";
    public const string Audience = "files-test-audience";
    public const string KeyId = "files-test-key";

    public IMongoDatabase CreateMongo() => new MongoClient(MongoConnection).GetDatabase(MongoDatabaseName);
    public FileDbContext CreateDb() => new(new DbContextOptionsBuilder<FileDbContext>().UseNpgsql(PostgresConnection,
        options => options.MigrationsHistoryTable("__EFMigrationsHistory", "files")).Options);

    public async Task InitializeAsync()
    {
        MongoConnection = Environment.GetEnvironmentVariable("FILE_TEST_MONGO") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(MongoConnection))
        {
            _mongo = new MongoDbBuilder().WithImage("mongo:7.0.16").Build();
            await _mongo.StartAsync().ConfigureAwait(true);
            MongoConnection = _mongo.GetConnectionString();
        }
        var admin = new MongoClient(MongoConnection).GetDatabase("admin");
        using var readiness = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!(await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1),
                   cancellationToken: readiness.Token).ConfigureAwait(true)).GetValue("isWritablePrimary", false).AsBoolean)
            await Task.Delay(100, readiness.Token).ConfigureAwait(true);

        var postgres = Environment.GetEnvironmentVariable("FILE_TEST_DATABASE");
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
            await using var commandLifetime = command.ConfigureAwait(true);
            await command.ExecuteNonQueryAsync().ConfigureAwait(true);
        }
        connection.Database = MongoDatabaseName;
        connection.Pooling = false;
        PostgresConnection = connection.ConnectionString;
        var db = CreateDb();
        await using var dbLifetime = db.ConfigureAwait(true);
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
            scenario == "expired" ? now.AddMinutes(-5) : now.AddMinutes(15), new SigningCredentials(key, algorithm));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public string CreateIngestionToken(string scenario = "valid", string scope = "files.extract.read")
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(Issuer, scenario == "audience" ? Audience : "file-ingestion",
            [new Claim("sub", scenario == "subject" ? "other-service" : "rag-service"),
             new Claim("scope", scenario == "scope" ? "other.scope" : scope)],
            now.AddSeconds(-1), now.AddMinutes(5),
            new SigningCredentials(new RsaSecurityKey(_privateKey) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(MongoConnection))
            await new MongoClient(MongoConnection).DropDatabaseAsync(MongoDatabaseName).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(PostgresConnection))
        {
            var db = CreateDb();
            await using var dbLifetime = db.ConfigureAwait(true);
            await db.Database.EnsureDeletedAsync().ConfigureAwait(true);
        }
        if (_mongo is not null) await _mongo.DisposeAsync().ConfigureAwait(true);
        if (_postgres is not null) await _postgres.DisposeAsync().ConfigureAwait(true);
    }
}
