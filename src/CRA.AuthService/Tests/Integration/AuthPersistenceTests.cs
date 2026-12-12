using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.ValueObjects;
using CRA.AuthService.Infrastructure.Authentication;
using CRA.AuthService.Infrastructure.Messaging;
using CRA.AuthService.Infrastructure.Otp;
using CRA.AuthService.Infrastructure.Persistence;
using CRA.Shared.Kernel.Messaging;
using FluentResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace CRA.AuthService.Tests.Integration;

public sealed class AuthPersistenceFixture : IAsyncLifetime
{
    private PostgreSqlContainer? container;
    private string connectionString = string.Empty;

    public AuthDbContext CreateDb() => new(new DbContextOptionsBuilder<AuthDbContext>()
        .UseNpgsql(connectionString, options => options.MigrationsHistoryTable("__EFMigrationsHistory", "auth")).Options);

    public async Task InitializeAsync()
    {
        var configured = Environment.GetEnvironmentVariable("AUTH_TEST_DATABASE");
        if (string.IsNullOrWhiteSpace(configured))
        {
            container = new PostgreSqlBuilder().WithImage("postgres:17.4-alpine").Build();
            await container.StartAsync().ConfigureAwait(true);
            configured = container.GetConnectionString();
        }

        var builder = new NpgsqlConnectionStringBuilder(configured);
        var databaseName = "auth_storage_" + Guid.NewGuid().ToString("N");
        builder.Database = "postgres";
        var admin = new NpgsqlConnection(builder.ConnectionString);
        await using var adminScope = admin.ConfigureAwait(true);
        await admin.OpenAsync().ConfigureAwait(true);
        var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin);
        await using var createScope = create.ConfigureAwait(true);
        await create.ExecuteNonQueryAsync().ConfigureAwait(true);
        builder.Database = databaseName;
        builder.Pooling = false;
        connectionString = builder.ConnectionString;
        var db = CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        await db.Database.MigrateAsync().ConfigureAwait(true);
    }

    public async Task DisposeAsync()
    {
        if (connectionString.Length > 0)
        {
            var db = CreateDb();
            await using var dbScope = db.ConfigureAwait(true);
            await db.Database.EnsureDeletedAsync().ConfigureAwait(true);
        }

        if (container is not null)
        {
            await container.DisposeAsync().ConfigureAwait(true);
        }
    }
}

public sealed class AuthPersistenceTests(AuthPersistenceFixture fixture) : IClassFixture<AuthPersistenceFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
    private static readonly IOptions<SecretOptions> Secrets = Options.Create(new SecretOptions
    {
        PhoneHashKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        OtpHashKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
    });
    private static readonly PhoneHasher Hasher = new(Secrets);

    [Fact]
    public async Task Initial_migration_matches_runtime_model_and_enforces_unique_identity()
    {
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(db.Database.GetMigrations(),
            await db.Database.GetAppliedMigrationsAsync().ConfigureAwait(true));
        var phone = PhoneNumber.Create("09120000001");
        var user = await new RefreshTokenRepository(db).CreateSessionAsync(phone, Hasher.Hash(phone), Hash("migration"),
            Start, Start.AddDays(30), default).ConfigureAwait(true);
        Assert.Equal("+989120000001", user.PhoneNumber);
        Assert.Equal("fa", user.Settings.Locale);
        Assert.Equal("dark", user.Settings.Theme);
        Assert.Equal(Start, user.CreatedAt);
        db.Users.Add(CRA.AuthService.Domain.Entities.User.Register(phone, Hasher.Hash(phone), Start));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()).ConfigureAwait(true);
    }

    [Fact]
    public async Task Concurrent_registration_creates_one_user_and_one_durable_event()
    {
        var phone = PhoneNumber.Create("09120000002");
        async Task<Guid> Login(string token)
        {
            var db = fixture.CreateDb();
            await using var dbScope = db.ConfigureAwait(true);
            return (await new RefreshTokenRepository(db).CreateSessionAsync(phone, Hasher.Hash(phone), Hash(token),
                Start, Start.AddDays(30), default).ConfigureAwait(true)).Id;
        }

        var users = await Task.WhenAll(Login("register-a"), Login("register-b")).ConfigureAwait(true);
        Assert.Equal(users[0], users[1]);
        var check = fixture.CreateDb();
        await using var checkScope = check.ConfigureAwait(true);
        Assert.Equal(1, await check.Users.CountAsync(x => x.PhoneHash == Hasher.Hash(phone)).ConfigureAwait(true));
        Assert.Equal(2, await check.RefreshTokens.CountAsync(x => x.UserId == users[0]).ConfigureAwait(true));
        var events = (await check.OutboxMessages.ToListAsync().ConfigureAwait(true))
            .Select(x => JsonSerializer.Deserialize<UserRegisteredV1>(x.Payload)!).Where(x => x.UserId == users[0]).ToList();
        var notification = Assert.Single(events);
        Assert.Equal(1, notification.Version);
        Assert.NotEqual(Guid.Empty, notification.MessageId);
        Assert.NotEqual(Guid.Empty, notification.CorrelationId);
        Assert.Equal(Start, notification.OccurredAt);
        Assert.DoesNotContain(phone.Value, JsonSerializer.Serialize(notification), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_refresh_reuse_revokes_the_winning_replacement_but_keeps_other_login_family()
    {
        var phone = PhoneNumber.Create("09120000003");
        Guid userId;
        {
            var db = fixture.CreateDb();
            await using var dbScope = db.ConfigureAwait(true);
            var repository = new RefreshTokenRepository(db);
            userId = (await repository.CreateSessionAsync(phone, Hasher.Hash(phone), Hash("race-old"),
                Start, Start.AddDays(30), default).ConfigureAwait(true)).Id;
            await repository.CreateSessionAsync(phone, Hasher.Hash(phone), Hash("other-family"),
                Start, Start.AddDays(30), default).ConfigureAwait(true);
        }

        async Task<Guid?> Rotate(string newHash)
        {
            var db = fixture.CreateDb();
            await using var dbScope = db.ConfigureAwait(true);
            return (await new RefreshTokenRepository(db).RotateAsync(Hash("race-old"), Hash(newHash),
                Start.AddMinutes(1), Start.AddDays(30), default).ConfigureAwait(true))?.Id;
        }

        var outcomes = await Task.WhenAll(Rotate("race-a"), Rotate("race-b")).ConfigureAwait(true);
        Assert.Single(outcomes.Where(x => x == userId));
        Assert.Single(outcomes.Where(x => x is null));
        var check = fixture.CreateDb();
        await using var checkScope = check.ConfigureAwait(true);
        var tokens = await check.RefreshTokens.Where(x => x.UserId == userId).ToListAsync().ConfigureAwait(true);
        Assert.Equal(3, tokens.Count);
        Assert.All(tokens.Where(x => x.TokenHash != Hash("other-family")), token => Assert.NotNull(token.RevokedAt));
        Assert.Null(Assert.Single(tokens.Where(x => x.TokenHash == Hash("other-family"))).RevokedAt);
        var winnerHash = outcomes[0] is not null ? Hash("race-a") : Hash("race-b");
        Assert.Null(await new RefreshTokenRepository(check).RotateAsync(winnerHash, Hash("after-reuse"),
            Start.AddMinutes(2), Start.AddDays(30), default).ConfigureAwait(true));
    }

    [Fact]
    public async Task Expired_or_unknown_refresh_credentials_are_rejected()
    {
        var phone = PhoneNumber.Create("09120000004");
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        var repository = new RefreshTokenRepository(db);
        await repository.CreateSessionAsync(phone, Hasher.Hash(phone), Hash("expired"), Start, Start.AddMinutes(1), default).ConfigureAwait(true);
        Assert.Null(await repository.RotateAsync(Hash("expired"), Hash("new-expired"), Start.AddMinutes(1), Start.AddDays(30), default).ConfigureAwait(true));
        Assert.Null(await repository.RotateAsync(Hash("missing"), Hash("new-missing"), Start, Start.AddDays(30), default).ConfigureAwait(true));
    }

    [Fact]
    public async Task Otp_is_single_use_even_with_concurrent_verification()
    {
        var phone = PhoneNumber.Create("09120000005");
        var clock = new TestClock(Start);
        using var sms = new CapturingSmsHandler();
        Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsSuccess);
        var outcomes = await Task.WhenAll(Verify(phone, sms.Codes[phone.Value], clock, sms),
            Verify(phone, sms.Codes[phone.Value], clock, sms)).ConfigureAwait(true);
        Assert.Single(outcomes.Where(x => x.IsSuccess));
        Assert.Single(outcomes.Where(x => x.IsFailed));
        var check = fixture.CreateDb();
        await using var checkScope = check.ConfigureAwait(true);
        var challenge = await check.OtpChallenges.SingleAsync(x => x.PhoneHash == Hasher.Hash(phone)).ConfigureAwait(true);
        Assert.True(challenge.Consumed);
        Assert.NotEqual(sms.Codes[phone.Value], challenge.CodeHash);
        Assert.Equal(64, challenge.CodeHash.Length);
    }

    [Fact]
    public async Task Otp_expires_and_five_wrong_attempts_lock_the_challenge()
    {
        var phone = PhoneNumber.Create("09120000006");
        var clock = new TestClock(Start);
        using var sms = new CapturingSmsHandler();
        Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsSuccess);
        var correct = sms.Codes[phone.Value];
        var wrong = correct == "000000" ? "111111" : "000000";
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.True((await Verify(phone, wrong, clock, sms).ConfigureAwait(true)).IsFailed);
        }

        Assert.True((await Verify(phone, correct, clock, sms).ConfigureAwait(true)).IsFailed);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsSuccess);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True((await Verify(phone, sms.Codes[phone.Value], clock, sms).ConfigureAwait(true)).IsFailed);
    }

    [Fact]
    public async Task Failed_sms_does_not_activate_challenge_and_still_counts_toward_send_limit()
    {
        var phone = PhoneNumber.Create("09120000007");
        var clock = new TestClock(Start);
        using var sms = new CapturingSmsHandler { Succeeds = false };
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsFailed);
        }

        Assert.True((await Verify(phone, sms.Codes[phone.Value], clock, sms).ConfigureAwait(true)).IsFailed);
        var limited = await Send(phone, clock, sms).ConfigureAwait(true);
        Assert.Equal("RATE_LIMITED", Assert.Single(limited.Errors).Metadata["ErrorCode"]);
        Assert.Equal(3, sms.CallCount);
    }

    [Fact]
    public async Task Send_limits_are_shared_across_contexts_and_normalized_phone_variants()
    {
        var phone = PhoneNumber.Create("09120000008");
        var canonical = PhoneNumber.Create("+989120000008");
        var clock = new TestClock(Start);
        using var sms = new CapturingSmsHandler();
        for (var batch = 0; batch < 3; batch++)
        {
            for (var send = 0; send < 3; send++)
            {
                Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsSuccess);
            }

            Assert.True((await Send(canonical, clock, sms).ConfigureAwait(true)).IsFailed);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsSuccess);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsFailed);
        Assert.Equal(10, sms.CallCount);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True((await Send(phone, clock, sms).ConfigureAwait(true)).IsSuccess);
    }

    [Fact]
    public async Task Outbox_retries_failed_delivery_with_stable_identity_then_marks_dispatched()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CRA.RagChatbot",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        ActivityTraceId originalTrace;
        string? originalParent;
        {
            using var request = new Activity("registration-request").SetIdFormat(ActivityIdFormat.W3C).Start();
            originalTrace = request.TraceId;
            originalParent = request.Id;
            var db = fixture.CreateDb();
            await using var dbScope = db.ConfigureAwait(true);
            await db.OutboxMessages.ExecuteDeleteAsync().ConfigureAwait(true);
            var phone = PhoneNumber.Create("09120000009");
            await new RefreshTokenRepository(db).CreateSessionAsync(phone, Hasher.Hash(phone), Hash("outbox"),
                Start, Start.AddDays(30), default).ConfigureAwait(true);
            Assert.Equal(originalParent, (await db.OutboxMessages.SingleAsync().ConfigureAwait(true)).TraceParent);
        }

        var publisher = new RecordingPublisher();
        var services = new ServiceCollection();
        services.AddScoped(_ => fixture.CreateDb());
        services.AddSingleton<IMessagePublisher>(publisher);
        var provider = services.BuildServiceProvider();
        await using var providerScope = provider.ConfigureAwait(true);
        using var dispatcher = new OutboxDispatcher(provider.GetRequiredService<IServiceScopeFactory>(),
            new TestClock(Start), NullLogger<OutboxDispatcher>.Instance);
        await Assert.ThrowsAsync<HttpRequestException>(() => dispatcher.DispatchBatchAsync(default)).ConfigureAwait(true);
        {
            var db = fixture.CreateDb();
            await using var dbScope = db.ConfigureAwait(true);
            Assert.Null((await db.OutboxMessages.SingleAsync().ConfigureAwait(true)).DispatchedAt);
        }

        publisher.Fail = false;
        Assert.Equal(1, await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true));
        Assert.Equal(0, await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true));
        Assert.Equal(2, publisher.Messages.Count);
        Assert.All(publisher.TraceIds, traceId => Assert.Equal(originalTrace, traceId));
        Assert.Equal(2, publisher.TraceIds.Count);
        Assert.Equal(publisher.Messages[0], publisher.Messages[1]);
        Assert.Equal("auth.user.registered", publisher.RoutingKey);
        var check = fixture.CreateDb();
        await using var checkScope = check.ConfigureAwait(true);
        Assert.Equal(Start, (await check.OutboxMessages.SingleAsync().ConfigureAwait(true)).DispatchedAt);
    }

    private Task<Result> Send(PhoneNumber phone, TestClock clock, CapturingSmsHandler sms) =>
        WithOtp(provider => provider.SendAsync(phone, default), clock, sms);

    private Task<Result> Verify(PhoneNumber phone, string code, TestClock clock, CapturingSmsHandler sms) =>
        WithOtp(provider => provider.VerifyAsync(phone, code, default), clock, sms);

    private async Task<Result> WithOtp(Func<OtpProvider, Task<Result>> action, TestClock clock, CapturingSmsHandler sms)
    {
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        using var client = new HttpClient(sms, disposeHandler: false);
        var smsClient = new SmsIrClient(client, Options.Create(new SmsOptions
        {
            ApiKey = "test-only",
            TemplateId = 123,
            BaseUrl = "https://sms.invalid"
        }));
        return await action(new OtpProvider(db, smsClient, Hasher, Secrets, clock)).ConfigureAwait(true);
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now += amount;
    }

    private sealed class CapturingSmsHandler : HttpMessageHandler
    {
        public bool Succeeds { get; init; } = true;
        public int CallCount { get; private set; }
        public ConcurrentDictionary<string, string> Codes { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(true));
            Codes["+98" + body.RootElement.GetProperty("mobile").GetString()![1..]] =
                body.RootElement.GetProperty("parameters")[0].GetProperty("value").GetString()!;
            CallCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Succeeds ? "{\"status\":1}" : "{\"status\":0}")
            };
        }
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public bool Fail { get; set; } = true;
        public List<UserRegisteredV1> Messages { get; } = [];
        public List<ActivityTraceId> TraceIds { get; } = [];
        public string? RoutingKey { get; private set; }
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : class =>
            throw new InvalidOperationException("The routing key must be explicit.");

        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default) where TEvent : class
        {
            Messages.Add(Assert.IsType<UserRegisteredV1>(@event));
            TraceIds.Add(Activity.Current?.TraceId ?? default);
            RoutingKey = routingKey;
            return Fail ? Task.FromException(new HttpRequestException("simulated broker outage")) : Task.CompletedTask;
        }
    }
}
