using System.Runtime.CompilerServices;
using System.Text.Json;
using CRA.ChatService.Application.Commands;
using CRA.ChatService.Application.Contracts;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Application.Queries;
using CRA.ChatService.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CRA.ChatService.Tests.Unit;

public sealed class ChatHandlerTests
{
    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);
    private static readonly string[] SuccessfulRoles = ["user", "assistant"];
    private static readonly string[] SuccessfulNotifications = ["save:user", "complete:user", "token:", "token:پاسخ ", "token:فارسی", "save:assistant", "complete:assistant"];
    [Fact]
    public async Task CreateSessionCommitsOwnerAndReturnsCreatedRepresentation()
    {
        var repository = new Mock<ISessionRepository>(MockBehavior.Strict);
        Session? stored = null;
        using var cancellation = new CancellationTokenSource();
        repository.Setup(value => value.CreateAsync(It.IsAny<Session>(), cancellation.Token))
            .Callback<Session, CancellationToken>((session, _) => stored = session).Returns(Task.CompletedTask);
        var owner = Guid.NewGuid();

        var result = await new CreateSessionCommandHandler(repository.Object, TimeProvider.System)
            .Handle(new CreateSessionCommand(owner, "  New session  "), cancellation.Token).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.NotNull(stored);
        Assert.Equal(owner, stored.UserId);
        Assert.Equal(SessionResponse.FromSession(stored), result.Value);
        Assert.Equal("New session", result.Value.Title);
        repository.VerifyAll();
    }

    [Fact]
    public async Task RenameAndDeleteMissingSessionsReturnTheSameNotFoundContract()
    {
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var repository = new Mock<ISessionRepository>(MockBehavior.Strict);
        repository.Setup(value => value.RenameOwnedAsync(id, owner, "Renamed", It.IsAny<DateTimeOffset>(), CancellationToken.None)).ReturnsAsync(false);
        repository.Setup(value => value.DeleteOwnedAsync(id, owner, It.IsAny<DateTimeOffset>(), CancellationToken.None)).ReturnsAsync(false);
        var renamed = await new RenameSessionCommandHandler(repository.Object, TimeProvider.System)
            .Handle(new RenameSessionCommand(owner, id, "Renamed"), CancellationToken.None).ConfigureAwait(true);
        var deleted = await new DeleteSessionCommandHandler(repository.Object, TimeProvider.System)
            .Handle(new DeleteSessionCommand(owner, id), CancellationToken.None).ConfigureAwait(true);
        Assert.Equal("NOT_FOUND", Assert.Single(renamed.Errors).Metadata["ErrorCode"]);
        Assert.Equal("NOT_FOUND", Assert.Single(deleted.Errors).Metadata["ErrorCode"]);
        repository.VerifyAll();
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SearchAlwaysPassesTheAuthenticatedOwnerAndBoundedPageToRepository()
    {
        var owner = Guid.NewGuid();
        var repository = new Mock<IMessageRepository>(MockBehavior.Strict);
        repository.Setup(value => value.SearchOwnedAsync(owner, "فارسی", 20, 10, CancellationToken.None)).ReturnsAsync([]);
        var result = await new SearchMessagesQueryHandler(repository.Object)
            .Handle(new SearchMessagesQuery(owner, " فارسی ", 20, 10), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value.Items);
        Assert.Equal(20, result.Value.Offset);
        Assert.Equal(10, result.Value.Limit);
        repository.VerifyAll();
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ForeignSessionCannotStartGenerationOrWriteMessages()
    {
        var fixture = new Fixture();
        fixture.Sessions.Setup(value => value.FindOwnedAsync(fixture.Session.Id, fixture.Owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Session?)null);

        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);

        Assert.Equal("NOT_FOUND", Assert.Single(result.Errors).Metadata["ErrorCode"]);
        Assert.Empty(fixture.Written);
        Assert.Empty(fixture.Notifications);
        Assert.Equal(0, fixture.Rag.Calls);
        fixture.Sessions.Verify(value => value.TryAcquireGenerationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task BusyOrRepeatedRequestCannotCallRagOrAppend()
    {
        var fixture = new Fixture { Acquire = false };
        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);

        Assert.Equal("CONFLICT", Assert.Single(result.Errors).Metadata["ErrorCode"]);
        Assert.Empty(fixture.Written);
        Assert.Equal(0, fixture.Rag.Calls);
        Assert.Null(fixture.ReleasedStatus);
    }

    [Fact]
    public async Task PythonCorpusRejectsPrivateAttachmentsBeforeSavingOrAcquiringGeneration()
    {
        var fixture = new Fixture();
        fixture.Rag.SupportsAttachments = false;
        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsFailed);
        Assert.Equal("BAD_REQUEST", Assert.Single(result.Errors).Metadata["ErrorCode"]);
        Assert.Empty(fixture.Written);
        Assert.Equal(0, fixture.Rag.Calls);
        Assert.Null(fixture.ReleasedStatus);
        fixture.Sessions.Verify(value => value.TryAcquireGenerationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PythonQuestionLimitRejectsBeforeSaving()
    {
        var fixture = new Fixture();
        fixture.Rag.MaxQuestionLength = 4000;
        var result = await fixture.Handler().Handle(fixture.Command() with { Content = new string('x', 4001) }, CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsFailed);
        Assert.Empty(fixture.Written);
        Assert.Equal(0, fixture.Rag.Calls);
    }

    [Fact]
    public async Task ConversationHistoryAndPendingClarificationAreReadFromOwnedMessagesAndSavedWithAssistant()
    {
        var fixture = new Fixture();
        fixture.Rag.UsesConversationState = true;
        var saved = new RagPending("پرسش اولیه", [], "کدام بخش؟");
        fixture.AddPrevious("user", "پرسش اولیه");
        fixture.AddPrevious("assistant", "کدام بخش؟", JsonSerializer.Serialize(new { ragPending = saved }, StateJson));
        var next = new RagPending("پرسش اولیه", [new RagClarification("کدام بخش؟", "بخش اول")], "کدام سال؟");
        fixture.Rag.CompletionPending = next;
        fixture.Rag.Tokens = [next.ClarificationQuestion];
        var result = await fixture.Handler().Handle(fixture.Command() with { Content = "بخش اول", AttachedFileIds = [] }, CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        var request = Assert.IsType<RagRequest>(fixture.Rag.Request);
        Assert.Equal(saved.UserQuery, request.Pending?.UserQuery);
        Assert.Equal(saved.ClarificationQuestion, request.Pending?.ClarificationQuestion);
        Assert.Equal(new[] { new RagMessage("user", "پرسش اولیه"), new RagMessage("assistant", "کدام بخش؟") }, request.Messages);
        using var metadata = JsonDocument.Parse(result.Value.MetadataJson!);
        var persisted = metadata.RootElement.GetProperty("ragPending");
        Assert.Equal(next.UserQuery, persisted.GetProperty("userQuery").GetString());
        Assert.Equal(next.ClarificationQuestion, persisted.GetProperty("clarificationQuestion").GetString());
        Assert.Equal("بخش اول", persisted.GetProperty("clarificationHistory")[0].GetProperty("answer").GetString());
        fixture.Messages.Verify(value => value.ListOwnedAsync(fixture.Session.Id, fixture.Owner, 0, 20, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LatestCompletedAssistantClearsEarlierClarificationWhileFailedUserTurnsDoNotReplaceIt()
    {
        var fixture = new Fixture();
        fixture.Rag.UsesConversationState = true;
        var pending = new RagPending("original", [], "clarify");
        fixture.AddPrevious("assistant", "clarify", JsonSerializer.Serialize(new { ragPending = pending }, StateJson));
        fixture.AddPrevious("user", "failed attempt");
        await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);
        Assert.NotNull(fixture.Rag.Request?.Pending);
        fixture.AddPrevious("assistant", "complete", "{\"ragPending\":null}");
        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        Assert.Null(fixture.Rag.Request?.Pending);
        using var metadata = JsonDocument.Parse(result.Value.MetadataJson!);
        Assert.Equal(JsonValueKind.Null, metadata.RootElement.GetProperty("ragPending").ValueKind);
    }

    [Fact]
    public async Task HistoryWindowRetainsNewestMessagesWithinTheTotalContentBudget()
    {
        var fixture = new Fixture();
        fixture.Rag.UsesConversationState = true;
        for (var index = 0; index < 24; index++) fixture.AddPrevious(index % 2 == 0 ? "user" : "assistant", new string((char)('a' + index), 2000));
        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        var request = Assert.IsType<RagRequest>(fixture.Rag.Request);
        Assert.Equal(16, request.Messages.Count);
        Assert.Equal(new string('i', 2000), request.Messages[0].Content);
        Assert.Equal(new string('x', 2000), request.Messages[^1].Content);
        fixture.Messages.Verify(value => value.ListOwnedAsync(fixture.Session.Id, fixture.Owner, 4, 20, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UncommittedClarificationStateIsNotSavedAfterStreamFailure()
    {
        var fixture = new Fixture();
        fixture.Rag.UsesConversationState = true;
        fixture.Rag.CompletionPending = new RagPending("question", [], "clarify");
        fixture.Rag.Failure = new IOException("broken process");
        Assert.True((await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true)).IsFailed);
        Assert.Equal("user", Assert.Single(fixture.Written).Role);
    }

    [Fact]
    public async Task PendingClarificationSurvivesMoreFailedUserTurnsThanTheHistoryWindow()
    {
        var fixture = new Fixture();
        fixture.Rag.UsesConversationState = true;
        var pending = new RagPending("original", [], "clarify");
        fixture.AddPrevious("assistant", "clarify", JsonSerializer.Serialize(new { ragPending = pending }, StateJson));
        for (var index = 0; index < 24; index++) fixture.AddPrevious("user", "failed");
        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        Assert.Equal(pending.UserQuery, fixture.Rag.Request?.Pending?.UserQuery);
        Assert.Equal(20, fixture.Rag.Request?.Messages.Count);
        Assert.All(fixture.Rag.Request!.Messages, message => Assert.Equal("user", message.Role));
        fixture.Messages.Verify(value => value.FindLastAssistantOwnedAsync(fixture.Session.Id, fixture.Owner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SuccessfulStreamPersistsUserBeforeTokensAndCommitsCompleteAssistant()
    {
        var fixture = new Fixture();
        fixture.Rag.Tokens = ["پاسخ ", "فارسی"];
        var command = fixture.Command();

        var result = await fixture.Handler().Handle(command, CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal("پاسخ فارسی", result.Value.Content);
        Assert.Equal(2, result.Value.Sequence);
        Assert.Equal(SuccessfulRoles, fixture.Written.Select(value => value.Role));
        Assert.Equal(SuccessfulNotifications, fixture.Notifications);
        Assert.Equal("completed", fixture.ReleasedStatus);
        Assert.Equal(command.Content, fixture.Rag.Request?.Question);
        Assert.Equal(command.UserId, fixture.Rag.Request?.UserId);
        Assert.Equal(command.AttachedFileIds, fixture.Rag.Request?.AttachedFileIds);
        Assert.True(fixture.CleanupTokenWasUsable);
    }

    [Fact]
    public async Task UpstreamFailureRetainsUserButNeverCommitsPartialAssistant()
    {
        var fixture = new Fixture();
        fixture.Rag.Tokens = ["partial"];
        fixture.Rag.Failure = new HttpRequestException("private upstream failure");

        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsFailed);
        Assert.Equal("user", Assert.Single(fixture.Written).Role);
        Assert.Equal("failed", fixture.ReleasedStatus);
        Assert.Contains("error:The response could not be completed. Your message was saved.", fixture.Notifications);
        Assert.DoesNotContain(fixture.Notifications, value => value.Contains("private", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompletionDeliveryFailureCannotUndoCommittedAssistant()
    {
        var fixture = new Fixture();
        fixture.Hub.Setup(value => value.CompleteAsync(fixture.Session.Id,
            It.Is<MessageResponse>(message => message.Role == "assistant"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("connection closed"));
        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        Assert.Equal(2, fixture.Written.Count);
        Assert.Equal("assistant", result.Value.Role);
        Assert.Equal("completed", fixture.ReleasedStatus);
        Assert.DoesNotContain(fixture.Notifications, value => value.StartsWith("error:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisconnectPropagatesCancellationAndReleasesLeaseWithIndependentToken()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture();
        fixture.Rag.AfterToken = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Handler().Handle(fixture.Command(), cancellation.Token)).ConfigureAwait(true);

        Assert.Single(fixture.Written);
        Assert.Equal("cancelled", fixture.ReleasedStatus);
        Assert.True(fixture.CleanupTokenWasUsable);
    }

    [Fact]
    public async Task GenerationDeadlineProducesFailureAndCannotCommitPartialAssistant()
    {
        var fixture = new Fixture();
        using var clock = new DeadlineClock();
        fixture.Rag.AfterToken = clock.Expire;

        var result = await fixture.Handler(clock).Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsFailed);
        Assert.Single(fixture.Written);
        Assert.Equal("failed", fixture.ReleasedStatus);
        Assert.Equal(TimeSpan.FromMinutes(2), clock.ScheduledDeadline);
    }

    [Fact]
    public async Task OversizedAssistantIsRejectedBeforeOversizedTokenIsBroadcast()
    {
        var fixture = new Fixture();
        fixture.Rag.Tokens = [new string('x', Message.MaxContentLength + 1)];

        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsFailed);
        Assert.Single(fixture.Written);
        Assert.DoesNotContain(fixture.Notifications, value => value.Length > 100);
    }

    [Fact]
    public async Task EmptyUpstreamResponseCannotProduceCommittedAssistant()
    {
        var fixture = new Fixture();
        fixture.Rag.Tokens = [];
        Assert.True((await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true)).IsFailed);
        Assert.Single(fixture.Written);
    }

    [Fact]
    public async Task DeletionDuringGenerationCannotResurrectAssistant()
    {
        var fixture = new Fixture { RejectAssistant = true };
        var result = await fixture.Handler().Handle(fixture.Command(), CancellationToken.None).ConfigureAwait(true);
        Assert.Equal("NOT_FOUND", Assert.Single(result.Errors).Metadata["ErrorCode"]);
        Assert.Single(fixture.Written);
        Assert.DoesNotContain("complete:assistant", fixture.Notifications);
    }

    [Fact]
    public async Task ForeignSessionCannotListMessagesOrEmitTyping()
    {
        var fixture = new Fixture();
        fixture.Sessions.Setup(value => value.FindOwnedAsync(fixture.Session.Id, fixture.Owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Session?)null);
        var query = new GetMessagesQueryHandler(fixture.Sessions.Object, fixture.Messages.Object);
        Assert.True((await query.Handle(new GetMessagesQuery(fixture.Owner, fixture.Session.Id), CancellationToken.None).ConfigureAwait(true)).IsFailed);
        var typing = new SetTypingCommandHandler(fixture.Sessions.Object, fixture.Hub.Object);
        Assert.True((await typing.Handle(new SetTypingCommand(fixture.Owner, fixture.Session.Id, true), CancellationToken.None).ConfigureAwait(true)).IsFailed);
        fixture.Messages.VerifyNoOtherCalls();
        fixture.Hub.VerifyNoOtherCalls();
    }

    private sealed class Fixture
    {
        public Guid Owner { get; } = Guid.NewGuid();
        public Session Session { get; }
        public Mock<ISessionRepository> Sessions { get; } = new(MockBehavior.Strict);
        public Mock<IMessageRepository> Messages { get; } = new(MockBehavior.Strict);
        public Mock<IChatHubContext> Hub { get; } = new(MockBehavior.Strict);
        public StubRag Rag { get; } = new();
        public List<Message> Written { get; } = [];
        public List<Message> Previous { get; } = [];
        public List<string> Notifications { get; } = [];
        public bool Acquire { get; init; } = true;
        public bool RejectAssistant { get; init; }
        public string? ReleasedStatus { get; private set; }
        public bool CleanupTokenWasUsable { get; private set; }

        public Fixture()
        {
            Session = CRA.ChatService.Domain.Entities.Session.Create(Guid.NewGuid(), Owner, "Private", DateTimeOffset.UtcNow);
            Sessions.Setup(value => value.FindOwnedAsync(Session.Id, Owner, It.IsAny<CancellationToken>())).ReturnsAsync(Session);
            Messages.Setup(value => value.ListOwnedAsync(Session.Id, Owner, It.IsAny<long>(), 20, It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid _, long after, int limit, CancellationToken _) => Previous.Where(message => message.Sequence > after).Take(limit).ToArray());
            Messages.Setup(value => value.FindLastAssistantOwnedAsync(Session.Id, Owner, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Previous.LastOrDefault(message => message.Role == "assistant"));
            Sessions.Setup(value => value.TryAcquireGenerationAsync(Session.Id, Owner, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Acquire);
            Sessions.Setup(value => value.ReleaseGenerationAsync(Session.Id, Owner, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, Guid, Guid, string, CancellationToken>((_, _, _, status, ct) =>
                {
                    ReleasedStatus = status;
                    CleanupTokenWasUsable = !ct.IsCancellationRequested;
                }).Returns(Task.CompletedTask);
            Messages.Setup(value => value.AppendAsync(Session.Id, Owner, It.IsAny<Guid>(), It.IsAny<MessageDraft>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid sessionId, Guid owner, Guid _, MessageDraft draft, DateTimeOffset now, CancellationToken ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (draft.Role == "assistant" && RejectAssistant) return null;
                    var message = Message.Create(Guid.NewGuid(), sessionId, owner, draft.Role, draft.Content, Written.Count + 1,
                        draft.TokenCount, draft.MetadataJson, now);
                    Written.Add(message);
                    Notifications.Add("save:" + draft.Role);
                    return message;
                });
            Hub.Setup(value => value.CompleteAsync(Session.Id, It.IsAny<MessageResponse>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, MessageResponse, CancellationToken>((_, message, _) => Notifications.Add("complete:" + message.Role)).Returns(Task.CompletedTask);
            Hub.Setup(value => value.TokenAsync(Session.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, CancellationToken>((_, token, _) => Notifications.Add("token:" + token)).Returns(Task.CompletedTask);
            Hub.Setup(value => value.ErrorAsync(Session.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, CancellationToken>((_, error, _) => Notifications.Add("error:" + error)).Returns(Task.CompletedTask);
        }

        public SendMessageCommand Command() => new(Owner, Session.Id, "پرسش", [Guid.NewGuid()], Guid.NewGuid());
        public void AddPrevious(string role, string content, string? metadata = null)
        {
            var message = Message.Create(Guid.NewGuid(), Session.Id, Owner, role, content, Previous.Count + 1, 0, metadata, DateTimeOffset.UtcNow);
            Session.RecordMessage(Owner, message);
            Previous.Add(message);
        }
        public SendMessageCommandHandler Handler(TimeProvider? clock = null) => new(Sessions.Object, Messages.Object, Rag, Hub.Object, clock ?? TimeProvider.System,
            NullLogger<SendMessageCommandHandler>.Instance);
    }

    private sealed class DeadlineClock : TimeProvider, IDisposable
    {
        private DeadlineTimer? timer;
        public TimeSpan ScheduledDeadline { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ScheduledDeadline = dueTime;
            timer = new DeadlineTimer(callback, state);
            return timer;
        }
        public void Expire() => timer?.Fire();
        public void Dispose() => timer?.Dispose();

        private sealed class DeadlineTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public void Fire() { if (!disposed) callback(state); }
        }
    }

    private sealed class StubRag : IRagClient
    {
        public bool SupportsAttachments { get; set; } = true;
        public bool UsesConversationState { get; set; }
        public int MaxQuestionLength { get; set; } = Message.MaxContentLength;
        public RagPending? CompletionPending { get; set; }
        public string[] Tokens { get; set; } = ["response"];
        public Exception? Failure { get; set; }
        public Action? AfterToken { get; set; }
        public RagRequest? Request { get; private set; }
        public int Calls { get; private set; }

        public async IAsyncEnumerable<string> StreamAsync(RagRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Request = request;
            Calls++;
            await Task.CompletedTask.ConfigureAwait(false);
            foreach (var token in Tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return token;
                AfterToken?.Invoke();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
        }
    }
}
