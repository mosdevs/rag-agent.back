using System.Diagnostics;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Domain.Entities;
using CRA.ChatService.Infrastructure.Messaging;
using CRA.ChatService.Infrastructure.Persistence;
using CRA.Shared.Kernel.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace CRA.ChatService.Tests.Integration;

[Collection(ChatCollection.Name)]
public sealed class ChatPersistenceTests(ChatFixture fixture)
{
    [Fact]
    public async Task Session_and_notification_commit_together_with_standard_uuid_representation()
    {
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var store = isolated.Store;
        var repository = new MongoChatRepository(store);
        var now = DateTimeOffset.UtcNow;
        var session = Session.Create(Guid.NewGuid(), Guid.NewGuid(), "private title", now);
        await repository.CreateAsync(session, default).ConfigureAwait(true);
        await Assert.ThrowsAnyAsync<MongoException>(() => repository.CreateAsync(session, default)).ConfigureAwait(true);
        Assert.Equal(1, await store.Sessions.CountDocumentsAsync(FilterDefinition<SessionDocument>.Empty).ConfigureAwait(true));
        var notification = Assert.Single(await store.Outbox.Find(FilterDefinition<ChatOutboxDocument>.Empty).ToListAsync().ConfigureAwait(true));
        Assert.Equal(session.Id, notification.SessionId);
        Assert.Equal(session.UserId, notification.UserId);
        Assert.Equal("session.created", notification.Kind);
        Assert.Equal(1, notification.Version);
        var raw = await store.Database.GetCollection<BsonDocument>("chat_sessions").Find(FilterDefinition<BsonDocument>.Empty).SingleAsync().ConfigureAwait(true);
        Assert.Equal(BsonBinarySubType.UuidStandard, raw["_id"].AsBsonBinaryData.SubType);
        var wire = System.Text.Json.JsonSerializer.Serialize(ChatChangedV1.FromOutbox(notification));
        Assert.DoesNotContain("private title", wire, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Latest_assistant_state_is_owned_and_survives_history_window_until_session_deletion()
    {
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var repository = new MongoChatRepository(isolated.Store);
        var now = DateTimeOffset.UtcNow;
        var session = Session.Create(Guid.NewGuid(), Guid.NewGuid(), "clarification", now);
        await repository.CreateAsync(session, default).ConfigureAwait(true);
        Assert.Null(await repository.FindLastAssistantOwnedAsync(session.Id, session.UserId, default).ConfigureAwait(true));
        var generation = Guid.NewGuid();
        Assert.True(await repository.TryAcquireGenerationAsync(session.Id, session.UserId, generation, now, now.AddMinutes(2), default).ConfigureAwait(true));
        await repository.AppendAsync(session.Id, session.UserId, generation, new MessageDraft("user", "question", 0, null), now, default).ConfigureAwait(true);
        var answer = await repository.AppendAsync(session.Id, session.UserId, generation,
            new MessageDraft("assistant", "clarify", 0, "{\"ragPending\":{\"userQuery\":\"question\",\"clarificationHistory\":[],\"clarificationQuestion\":\"clarify\"}}"), now, default).ConfigureAwait(true);
        Assert.NotNull(answer);
        await repository.ReleaseGenerationAsync(session.Id, session.UserId, generation, "completed", default).ConfigureAwait(true);
        for (var index = 0; index < 21; index++)
        {
            var failed = Guid.NewGuid();
            Assert.True(await repository.TryAcquireGenerationAsync(session.Id, session.UserId, failed, now, now.AddMinutes(2), default).ConfigureAwait(true));
            await repository.AppendAsync(session.Id, session.UserId, failed, new MessageDraft("user", "interrupted", 0, null), now, default).ConfigureAwait(true);
            await repository.ReleaseGenerationAsync(session.Id, session.UserId, failed, "failed", default).ConfigureAwait(true);
        }
        Assert.Equal(answer.Id, (await repository.FindLastAssistantOwnedAsync(session.Id, session.UserId, default).ConfigureAwait(true))?.Id);
        Assert.Null(await repository.FindLastAssistantOwnedAsync(session.Id, Guid.NewGuid(), default).ConfigureAwait(true));
        Assert.True(await repository.DeleteOwnedAsync(session.Id, session.UserId, now, default).ConfigureAwait(true));
        Assert.Null(await repository.FindLastAssistantOwnedAsync(session.Id, session.UserId, default).ConfigureAwait(true));
    }

    [Fact]
    public async Task Concurrent_generations_are_serialized_per_user_and_replayed_requests_cannot_duplicate_messages()
    {
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var repository = new MongoChatRepository(isolated.Store);
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        var sessions = new[] { Session.Create(Guid.NewGuid(), owner, "first", now), Session.Create(Guid.NewGuid(), owner, "second", now) };
        foreach (var session in sessions) await repository.CreateAsync(session, default).ConfigureAwait(true);
        var requests = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var acquired = await Task.WhenAll(sessions.Select((session, index) => repository.TryAcquireGenerationAsync(
            session.Id, owner, requests[index], now, now.AddMinutes(2), default))).ConfigureAwait(true);
        Assert.Single(acquired.Where(value => value));
        var winner = Array.IndexOf(acquired, true);
        var sessionId = sessions[winner].Id;
        var requestId = requests[winner];
        Assert.Null(await repository.AppendAsync(sessionId, Guid.NewGuid(), requestId, new MessageDraft("user", "foreign", 0, null), now, default).ConfigureAwait(true));
        Assert.Null(await repository.AppendAsync(sessionId, owner, requestId, new MessageDraft("assistant", "out of order", 0, null), now, default).ConfigureAwait(true));
        var first = await repository.AppendAsync(sessionId, owner, requestId, new MessageDraft("user", "پرسش", 0, null), now, default).ConfigureAwait(true);
        var duplicate = await repository.AppendAsync(sessionId, owner, requestId, new MessageDraft("user", "changed retry", 0, null), now, default).ConfigureAwait(true);
        Assert.NotNull(first);
        Assert.Equal(first.Id, duplicate?.Id);
        Assert.Equal("پرسش", duplicate?.Content);
        var assistant = await repository.AppendAsync(sessionId, owner, requestId, new MessageDraft("assistant", "پاسخ", 0, "{}"), now.AddSeconds(1), default).ConfigureAwait(true);
        Assert.Equal(2, assistant?.Sequence);
        Assert.Equal("completed", (await isolated.Store.Generations.Find(item => item.Id == requestId).SingleAsync().ConfigureAwait(true)).Status);
        await repository.ReleaseGenerationAsync(sessionId, owner, requestId, "completed", default).ConfigureAwait(true);
        Assert.False(await repository.TryAcquireGenerationAsync(sessionId, owner, requestId, now.AddSeconds(2), now.AddMinutes(2), default).ConfigureAwait(true));
        Assert.Equal(2, (await repository.FindOwnedAsync(sessionId, owner, default).ConfigureAwait(true))!.MessageCount);
        var page = await ((IMessageRepository)repository).ListOwnedAsync(sessionId, owner, 1, 1, default).ConfigureAwait(true);
        Assert.Equal(assistant!.Id, Assert.Single(page).Id);
    }

    [Fact]
    public async Task Expired_generation_cannot_append_and_new_request_recovers_after_crash()
    {
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var repository = new MongoChatRepository(isolated.Store);
        var now = DateTimeOffset.UtcNow;
        var session = Session.Create(Guid.NewGuid(), Guid.NewGuid(), "lease", now);
        await repository.CreateAsync(session, default).ConfigureAwait(true);
        var request = Guid.NewGuid();
        Assert.True(await repository.TryAcquireGenerationAsync(session.Id, session.UserId, request, now, now.AddSeconds(1), default).ConfigureAwait(true));
        Assert.Null(await repository.AppendAsync(session.Id, session.UserId, request, new MessageDraft("user", "late", 0, null), now.AddSeconds(2), default).ConfigureAwait(true));
        var replacement = Guid.NewGuid();
        Assert.True(await repository.TryAcquireGenerationAsync(session.Id, session.UserId, replacement, now.AddSeconds(2), now.AddMinutes(2), default).ConfigureAwait(true));
        Assert.Null(await repository.AppendAsync(session.Id, session.UserId, request, new MessageDraft("user", "stale", 0, null), now.AddSeconds(3), default).ConfigureAwait(true));
        Assert.NotNull(await repository.AppendAsync(session.Id, session.UserId, replacement, new MessageDraft("user", "recovered", 0, null), now.AddSeconds(3), default).ConfigureAwait(true));
    }

    [Fact]
    public async Task Deletion_purges_history_search_and_active_lease_and_rejects_late_assistant()
    {
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var repository = new MongoChatRepository(isolated.Store);
        var now = DateTimeOffset.UtcNow;
        var session = Session.Create(Guid.NewGuid(), Guid.NewGuid(), "delete", now);
        await repository.CreateAsync(session, default).ConfigureAwait(true);
        var request = Guid.NewGuid();
        Assert.True(await repository.TryAcquireGenerationAsync(session.Id, session.UserId, request, now, now.AddMinutes(2), default).ConfigureAwait(true));
        await repository.AppendAsync(session.Id, session.UserId, request, new MessageDraft("user", "private history", 0, null), now, default).ConfigureAwait(true);
        Assert.False(await repository.DeleteOwnedAsync(session.Id, Guid.NewGuid(), now, default).ConfigureAwait(true));
        Assert.True(await repository.DeleteOwnedAsync(session.Id, session.UserId, now.AddSeconds(1), default).ConfigureAwait(true));
        Assert.Null(await repository.AppendAsync(session.Id, session.UserId, request, new MessageDraft("assistant", "late output", 0, null), now.AddSeconds(2), default).ConfigureAwait(true));
        Assert.Null(await repository.FindOwnedAsync(session.Id, session.UserId, default).ConfigureAwait(true));
        Assert.Empty(await repository.SearchOwnedAsync(session.UserId, "private", 0, 20, default).ConfigureAwait(true));
        Assert.Empty(await ((IMessageRepository)repository).ListOwnedAsync(session.Id, session.UserId, 0, 20, default).ConfigureAwait(true));
        var tombstone = await isolated.Store.Sessions.Find(item => item.Id == session.Id).SingleAsync().ConfigureAwait(true);
        Assert.True(tombstone.IsDeleted);
        Assert.Null(tombstone.GenerationId);
    }

    [Fact]
    public async Task Search_uses_literal_text_and_owner_predicate_before_pagination()
    {
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var repository = new MongoChatRepository(isolated.Store);
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        foreach (var (user, content) in new[] { (owner, "literal . فارسی"), (Guid.NewGuid(), "foreign . فارسی") })
        {
            var session = Session.Create(Guid.NewGuid(), user, "search", now);
            await repository.CreateAsync(session, default).ConfigureAwait(true);
            var request = Guid.NewGuid();
            await repository.TryAcquireGenerationAsync(session.Id, user, request, now, now.AddMinutes(2), default).ConfigureAwait(true);
            await repository.AppendAsync(session.Id, user, request, new MessageDraft("user", content, 0, null), now, default).ConfigureAwait(true);
            await repository.ReleaseGenerationAsync(session.Id, user, request, "completed", default).ConfigureAwait(true);
        }
        var result = Assert.Single(await repository.SearchOwnedAsync(owner, ". فارسی", 0, 1, default).ConfigureAwait(true));
        Assert.Equal("literal . فارسی", result.Content);
        Assert.Equal(owner, result.UserId);
        Assert.Empty(await repository.SearchOwnedAsync(owner, ".*", 0, 20, default).ConfigureAwait(true));
    }

    [Fact]
    public async Task PostgreSql_migration_matches_model_and_projection_redelivery_never_resurrects_deleted_history()
    {
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var store = isolated.Store;
        var repository = new MongoChatRepository(store);
        var now = DateTimeOffset.UtcNow;
        var session = Session.Create(Guid.NewGuid(), Guid.NewGuid(), "projection", now);
        await repository.CreateAsync(session, default).ConfigureAwait(true);
        var request = Guid.NewGuid();
        await repository.TryAcquireGenerationAsync(session.Id, session.UserId, request, now, now.AddMinutes(2), default).ConfigureAwait(true);
        var message = await repository.AppendAsync(session.Id, session.UserId, request, new MessageDraft("user", "projected history", 0, null), now, default).ConfigureAwait(true);
        var notifications = (await store.Outbox.Find(item => item.SessionId == session.Id).SortByDescending(item => item.Version).ToListAsync().ConfigureAwait(true))
            .Select(ChatChangedV1.FromOutbox).ToArray();
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Single(await db.Database.GetAppliedMigrationsAsync().ConfigureAwait(true));
        var updater = new ChatProjectionUpdater(store, db, TimeProvider.System);
        foreach (var notification in notifications) await updater.ApplyAsync(notification, default).ConfigureAwait(true);
        await updater.ApplyAsync(notifications[0], default).ConfigureAwait(true);
        Assert.Equal(1, await db.Messages.CountAsync(item => item.SessionId == session.Id).ConfigureAwait(true));
        Assert.Equal(message!.Id, (await db.Messages.SingleAsync(item => item.SessionId == session.Id).ConfigureAwait(true)).Id);
        Assert.Equal(2, await db.Inbox.CountAsync(item => notifications.Select(notification => notification.MessageId).Contains(item.Id)).ConfigureAwait(true));

        await repository.DeleteOwnedAsync(session.Id, session.UserId, now.AddSeconds(1), default).ConfigureAwait(true);
        var deletion = await store.Outbox.Find(item => item.SessionId == session.Id && item.Kind == "session.deleted").SingleAsync().ConfigureAwait(true);
        await updater.ApplyAsync(ChatChangedV1.FromOutbox(deletion), default).ConfigureAwait(true);
        var oldWithNewDeliveryId = notifications[0] with { MessageId = Guid.NewGuid() };
        await updater.ApplyAsync(oldWithNewDeliveryId, default).ConfigureAwait(true);
        Assert.True((await db.Sessions.AsNoTracking().SingleAsync(item => item.Id == session.Id).ConfigureAwait(true)).IsDeleted);
        Assert.Empty(await db.Messages.Where(item => item.SessionId == session.Id).ToListAsync().ConfigureAwait(true));
        Assert.Equal(1, await updater.RebuildAsync(default).ConfigureAwait(true));
        Assert.Empty(await db.Messages.Where(item => item.SessionId == session.Id).ToListAsync().ConfigureAwait(true));
    }

    [Fact]
    public async Task Outbox_retries_broker_failure_with_stable_identity_and_commits_projection_once()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CRA.RagChatbot",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        var isolated = await IsolatedStore.CreateAsync(fixture).ConfigureAwait(true);
        await using var isolatedScope = isolated.ConfigureAwait(true);
        var store = isolated.Store;
        var now = DateTimeOffset.UtcNow;
        var session = Session.Create(Guid.NewGuid(), Guid.NewGuid(), "outbox", now);
        ActivityTraceId originalTrace;
        using (var request = new Activity("create-session-request").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            originalTrace = request.TraceId;
            await new MongoChatRepository(store).CreateAsync(session, default).ConfigureAwait(true);
            var stored = await store.Outbox.Find(item => item.SessionId == session.Id).SingleAsync().ConfigureAwait(true);
            Assert.Equal(request.Id, stored.TraceParent);
        }
        var clock = new MutableTimeProvider(now.AddSeconds(1));
        var publisher = new RecordingPublisher { Fail = true };
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IMessagePublisher>(publisher);
        services.AddScoped(_ => fixture.CreateDb());
        services.AddScoped<ChatProjectionUpdater>();
        var provider = services.BuildServiceProvider();
        await using var providerScope = provider.ConfigureAwait(true);
        using var dispatcher = new ChatOutboxDispatcher(provider.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<ChatOutboxDispatcher>.Instance);
        Assert.Equal(0, await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true));
        var failed = await store.Outbox.Find(item => item.SessionId == session.Id).SingleAsync().ConfigureAwait(true);
        Assert.Equal(1, failed.Attempts);
        Assert.Null(failed.DispatchedAt);
        Assert.False(failed.Quarantined);
        for (var attempt = 2; attempt <= 10; attempt++)
        {
            clock.Now = clock.Now.AddMinutes(6);
            Assert.Equal(0, await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true));
        }
        var quarantined = await store.Outbox.Find(item => item.Id == failed.Id).SingleAsync().ConfigureAwait(true);
        Assert.Equal(10, quarantined.Attempts);
        Assert.True(quarantined.Quarantined);
        Assert.Null(quarantined.DispatchedAt);
        publisher.Fail = false;
        clock.Now = clock.Now.AddMinutes(6);
        Assert.Equal(0, await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true));
        Assert.Equal(10, publisher.Messages.Count);
        // Operator repair requeues the retained row without changing its message identity.
        await store.Outbox.UpdateOneAsync(item => item.Id == failed.Id, Builders<ChatOutboxDocument>.Update
            .Set(item => item.Quarantined, false).Set(item => item.Attempts, 0).Set(item => item.NextAttemptAt, clock.Now.UtcDateTime))
            .ConfigureAwait(true);
        Assert.Equal(1, await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true));
        Assert.Equal(11, publisher.Messages.Count);
        Assert.Equal(11, publisher.TraceIds.Count);
        Assert.All(publisher.TraceIds, traceId => Assert.Equal(originalTrace, traceId));
        Assert.All(publisher.Messages, message => Assert.Equal(publisher.Messages[0], message));
        Assert.Equal("chat.session.created", publisher.RoutingKeys[^1]);
        Assert.NotNull((await store.Outbox.Find(item => item.Id == failed.Id).SingleAsync().ConfigureAwait(true)).DispatchedAt);
        var db = fixture.CreateDb();
        await using var dbScope = db.ConfigureAwait(true);
        Assert.Equal(1, await db.Inbox.CountAsync(item => item.Id == failed.Id).ConfigureAwait(true));
        Assert.Equal(0, await dispatcher.DispatchBatchAsync(default).ConfigureAwait(true));
    }

    private sealed class IsolatedStore(ChatMongoStore store) : IAsyncDisposable
    {
        internal ChatMongoStore Store { get; } = store;
        internal static async Task<IsolatedStore> CreateAsync(ChatFixture fixture)
        {
            var store = new ChatMongoStore(Options.Create(new ChatMongoOptions
            {
                ConnectionString = fixture.MongoConnection,
                DatabaseName = "chat_case_" + Guid.NewGuid().ToString("N")
            }));
            await store.InitializeAsync(default).ConfigureAwait(true);
            return new IsolatedStore(store);
        }
        public ValueTask DisposeAsync() => new(Store.Client.DropDatabaseAsync(Store.Database.DatabaseNamespace.DatabaseName));
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        internal bool Fail { get; set; }
        internal List<ChatChangedV1> Messages { get; } = [];
        internal List<ActivityTraceId> TraceIds { get; } = [];
        internal List<string> RoutingKeys { get; } = [];
        public Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : class =>
            PublishAsync(@event, string.Empty, cancellationToken);
        public Task PublishAsync<TEvent>(TEvent @event, string routingKey, CancellationToken cancellationToken = default) where TEvent : class
        {
            Messages.Add(Assert.IsType<ChatChangedV1>(@event));
            TraceIds.Add(Activity.Current?.TraceId ?? default);
            RoutingKeys.Add(routingKey);
            return Fail ? Task.FromException(new IOException("Broker unavailable.")) : Task.CompletedTask;
        }
    }
}
