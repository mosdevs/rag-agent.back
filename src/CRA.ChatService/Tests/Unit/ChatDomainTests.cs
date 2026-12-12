using CRA.ChatService.Domain.Entities;
using CRA.ChatService.Domain.Events;
using Xunit;

namespace CRA.ChatService.Tests.Unit;

public sealed class ChatDomainTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SessionCreationNormalizesDisplayTitleAndRaisesIdentityOnlyEvent()
    {
        var id = Guid.NewGuid();
        var session = Session.Create(id, Owner, "  گفت‌وگو  ", Now);

        Assert.Equal("گفت‌وگو", session.Title);
        Assert.Equal(0, session.MessageCount);
        Assert.Null(session.LastMessageAt);
        Assert.Equal(1, session.Version);
        var created = Assert.IsType<SessionCreated>(Assert.Single(session.DomainEvents));
        Assert.Equal(id, created.SessionId);
        Assert.Equal(Owner, created.UserId);
        Assert.Equal(Now, created.OccurredOn);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void InvalidTitlesAreRejected(string title)
    {
        Assert.False(Session.IsValidTitle(title));
        Assert.Throws<ArgumentException>(() => Session.Create(Guid.NewGuid(), Owner, title, Now));
    }

    [Fact]
    public void ControlCharactersAreRejectedInTitles()
    {
        Assert.False(Session.IsValidTitle("line\nbreak"));
        Assert.Throws<ArgumentException>(() => Session.Create(Guid.NewGuid(), Owner, "line\nbreak", Now));
    }

    [Fact]
    public void TitleLengthBoundaryIsEnforcedAfterTrimming()
    {
        Assert.True(Session.IsValidTitle(" " + new string('x', 200) + " "));
        Assert.False(Session.IsValidTitle(new string('x', 201)));
    }

    [Fact]
    public void CanonicalDatePrecisionMakesImmediateAndReloadedRepresentationsAgree()
    {
        var now = Now.AddTicks(12_345);
        var session = Session.Create(Guid.NewGuid(), Owner, "Precise", now);
        var message = CRA.ChatService.Domain.Entities.Message.Create(Guid.NewGuid(), session.Id, Owner, "user", "text", 1, 0, null, now);
        session.RecordMessage(Owner, message);
        Assert.Equal(Now.AddMilliseconds(1), session.CreatedAt);
        Assert.Equal(session.CreatedAt, message.CreatedAt);
        Assert.Equal(message.CreatedAt, session.LastMessageAt);
    }

    [Fact]
    public void CrossOwnerMutationsCannotChangeState()
    {
        var session = Session.Create(Guid.NewGuid(), Owner, "Private", Now);
        var foreign = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => session.Rename(foreign, "Changed", Now));
        Assert.Throws<InvalidOperationException>(() => session.Delete(foreign, Now));
        Assert.Throws<InvalidOperationException>(() => session.RecordMessage(foreign, Message(session, 1)));
        Assert.Equal("Private", session.Title);
        Assert.False(session.IsDeleted);
        Assert.Equal(0, session.MessageCount);
    }

    [Fact]
    public void MessagesMustFollowMonotonicSequenceAndBelongToTheSession()
    {
        var session = Session.Create(Guid.NewGuid(), Owner, "Ordered", Now);
        var first = Message(session, 1);
        session.RecordMessage(Owner, first);
        Assert.Equal(1, session.MessageCount);
        Assert.Equal(Now, session.LastMessageAt);
        Assert.Throws<InvalidOperationException>(() => session.RecordMessage(Owner, first));
        Assert.Throws<InvalidOperationException>(() => session.RecordMessage(Owner, Message(session, 3)));
        var otherSession = Session.Create(Guid.NewGuid(), Owner, "Other", Now);
        Assert.Throws<InvalidOperationException>(() => session.RecordMessage(Owner, Message(otherSession, 2)));
        session.RecordMessage(Owner, Message(session, 2));
        Assert.Equal(2, session.MessageCount);
        Assert.Equal(3, session.Version);
    }

    [Fact]
    public void TombstonedSessionsRejectLateMessagesAndRenames()
    {
        var session = Session.Create(Guid.NewGuid(), Owner, "Deleted", Now);
        session.Delete(Owner, Now);
        Assert.False(session.IsOwnedBy(Owner));
        Assert.Throws<InvalidOperationException>(() => session.RecordMessage(Owner, Message(session, 1)));
        Assert.Throws<InvalidOperationException>(() => session.Rename(Owner, "Resurrected", Now));
        Assert.IsType<SessionDeleted>(session.DomainEvents.Last());
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("User")]
    public void UnsupportedMessageRolesAreRejected(string role)
    {
        Assert.Throws<ArgumentException>(() => CRA.ChatService.Domain.Entities.Message.Create(Guid.NewGuid(), Guid.NewGuid(), Owner,
            role, "content", 1, 0, null, Now));
    }

    [Fact]
    public void MessageContentAndMetadataHaveIndependentBounds()
    {
        Assert.True(CRA.ChatService.Domain.Entities.Message.IsValidContent(new string('x', 32_000)));
        Assert.False(CRA.ChatService.Domain.Entities.Message.IsValidContent(new string('x', 32_001)));
        Assert.False(CRA.ChatService.Domain.Entities.Message.IsValidContent("  "));
        Assert.Throws<ArgumentException>(() => CRA.ChatService.Domain.Entities.Message.Create(Guid.NewGuid(), Guid.NewGuid(), Owner,
            "user", "content", 1, 0, "[]", Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => CRA.ChatService.Domain.Entities.Message.Create(Guid.NewGuid(), Guid.NewGuid(), Owner,
            "user", "content", 0, 0, null, Now));
    }

    [Fact]
    public void MessageContentRejectsNulButPreservesNewlinesTabsAndPersianText()
    {
        Assert.False(CRA.ChatService.Domain.Entities.Message.IsValidContent("text\0text"));
        Assert.Throws<ArgumentException>(() => CRA.ChatService.Domain.Entities.Message.Create(Guid.NewGuid(), Guid.NewGuid(), Owner,
            "user", "text\0text", 1, 0, null, Now));
        Assert.True(CRA.ChatService.Domain.Entities.Message.IsValidContent("گفت‌وگو\n\ttext"));
    }

    private static Message Message(Session session, long sequence) => CRA.ChatService.Domain.Entities.Message.Create(Guid.NewGuid(),
        session.Id, Owner, "user", "پیام", sequence, 0, null, Now);
}
