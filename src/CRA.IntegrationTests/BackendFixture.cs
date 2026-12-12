using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using CRA.AuthService.Infrastructure.Authentication;
using CRA.AuthService.Infrastructure.Persistence;
using CRA.ChatService.Infrastructure.Persistence;
using CRA.FileService.Infrastructure.Persistence;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace CRA.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class BackendCollection : ICollectionFixture<BackendFixture>
{
    public const string Name = "Cross-service acceptance";
}

/// <summary>Disposable real stores; external endpoints are optional alternatives to Testcontainers.</summary>
public sealed class BackendFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _postgres;
    private IContainer? _mongo;
    private readonly List<string> _databases = [];
    private string _adminConnection = string.Empty;

    public BackendFixture()
    {
        using var rsa = RSA.Create(2048);
        Jwt = new JwtOptions
        {
            Issuer = "cra-acceptance",
            Audience = "cra-acceptance-clients",
            KeyId = "acceptance-key",
            PrivateKeyPem = rsa.ExportRSAPrivateKeyPem(),
            PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem()
        };
    }

    public JwtOptions Jwt { get; }
    public string AuthConnection { get; private set; } = string.Empty;
    public string ChatConnection { get; private set; } = string.Empty;
    public string FileConnection { get; private set; } = string.Empty;
    public string MongoConnection { get; private set; } = string.Empty;
    public string ChatDatabase { get; } = "acceptance_chat_" + Guid.NewGuid().ToString("N");
    public string FileDatabase { get; } = "acceptance_files_" + Guid.NewGuid().ToString("N");

    public async Task InitializeAsync()
    {
        var postgres = Environment.GetEnvironmentVariable("CRA_TEST_POSTGRES")
            ?? Environment.GetEnvironmentVariable("AUTH_TEST_DATABASE");
        if (string.IsNullOrWhiteSpace(postgres))
        {
            _postgres = new PostgreSqlBuilder().WithImage("postgres:17.4-alpine").Build();
            await _postgres.StartAsync().ConfigureAwait(true);
            postgres = _postgres.GetConnectionString();
        }
        _adminConnection = new NpgsqlConnectionStringBuilder(postgres) { Database = "postgres", Pooling = false }.ConnectionString;
        AuthConnection = await CreateDatabaseAsync("acceptance_auth_" + Guid.NewGuid().ToString("N")).ConfigureAwait(true);
        ChatConnection = await CreateDatabaseAsync(ChatDatabase).ConfigureAwait(true);
        FileConnection = await CreateDatabaseAsync(FileDatabase).ConfigureAwait(true);
        var authDb = new AuthDbContext(new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql(AuthConnection,
            options => options.MigrationsHistoryTable("__EFMigrationsHistory", "auth")).Options);
        await using (authDb.ConfigureAwait(true))
            await authDb.Database.MigrateAsync().ConfigureAwait(true);
        var chatDb = new ChatDbContext(new DbContextOptionsBuilder<ChatDbContext>().UseNpgsql(ChatConnection,
            options => options.MigrationsHistoryTable("__EFMigrationsHistory", "chat")).Options);
        await using (chatDb.ConfigureAwait(true))
            await chatDb.Database.MigrateAsync().ConfigureAwait(true);
        var fileDb = new FileDbContext(new DbContextOptionsBuilder<FileDbContext>().UseNpgsql(FileConnection,
            options => options.MigrationsHistoryTable("__EFMigrationsHistory", "files")).Options);
        await using (fileDb.ConfigureAwait(true))
            await fileDb.Database.MigrateAsync().ConfigureAwait(true);

        MongoConnection = Environment.GetEnvironmentVariable("CRA_TEST_MONGO")
            ?? Environment.GetEnvironmentVariable("CHAT_TEST_MONGO") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(MongoConnection))
        {
            _mongo = new ContainerBuilder().WithImage("mongo:7.0.16").WithPortBinding(27017, true)
                .WithCommand("mongod", "--replSet", "rs0", "--bind_ip_all")
                .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(27017)).Build();
            await _mongo.StartAsync().ConfigureAwait(true);
            var initialized = await _mongo.ExecAsync(["mongosh", "--quiet", "--eval",
                "rs.initiate({_id:'rs0',members:[{_id:0,host:'localhost:27017'}]})"]).ConfigureAwait(true);
            if (initialized.ExitCode != 0) throw new InvalidOperationException("Unable to initialize the acceptance replica set.");
            MongoConnection = $"mongodb://{_mongo.Hostname}:{_mongo.GetMappedPublicPort(27017)}/?directConnection=true&replicaSet=rs0";
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var admin = new MongoClient(MongoConnection).GetDatabase("admin");
        while (!(await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1),
                   cancellationToken: deadline.Token).ConfigureAwait(true)).GetValue("isWritablePrimary", false).AsBoolean)
            await Task.Delay(100, deadline.Token).ConfigureAwait(true);
        var store = new ChatMongoStore(Options.Create(new ChatMongoOptions
        {
            ConnectionString = MongoConnection,
            DatabaseName = ChatDatabase
        }));
        await store.InitializeAsync(deadline.Token).ConfigureAwait(true);
    }

    public string ServiceToken(string audience, string scope)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(Jwt.Issuer, audience,
            [new Claim("sub", "rag-service"), new Claim("scope", scope)], now.AddSeconds(-1), now.AddMinutes(5),
            new SigningCredentials(JwtKeyMaterial.CreateSigningKey(Jwt), SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private async Task<string> CreateDatabaseAsync(string name)
    {
        var connection = new NpgsqlConnection(_adminConnection);
        await using var connectionLifetime = connection.ConfigureAwait(true);
        await connection.OpenAsync().ConfigureAwait(true);
        var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
        await using var commandLifetime = command.ConfigureAwait(true);
        await command.ExecuteNonQueryAsync().ConfigureAwait(true);
        _databases.Add(name);
        return new NpgsqlConnectionStringBuilder(_adminConnection) { Database = name }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(MongoConnection))
        {
            var client = new MongoClient(MongoConnection);
            await client.DropDatabaseAsync(ChatDatabase).ConfigureAwait(true);
            await client.DropDatabaseAsync(FileDatabase).ConfigureAwait(true);
        }
        if (!string.IsNullOrWhiteSpace(_adminConnection))
        {
            var connection = new NpgsqlConnection(_adminConnection);
            await using var connectionLifetime = connection.ConfigureAwait(true);
            await connection.OpenAsync().ConfigureAwait(true);
            foreach (var database in _databases)
            {
                var command = new NpgsqlCommand($"DROP DATABASE \"{database}\" WITH (FORCE)", connection);
                await using var commandLifetime = command.ConfigureAwait(true);
                await command.ExecuteNonQueryAsync().ConfigureAwait(true);
            }
        }
        if (_mongo is not null) await _mongo.DisposeAsync().ConfigureAwait(true);
        if (_postgres is not null) await _postgres.DisposeAsync().ConfigureAwait(true);
    }
}
