using CRA.ChatService.Application.Commands;
using CRA.ChatService.Application.Queries;
using CRA.ChatService.Application.Validators;
using Xunit;

namespace CRA.ChatService.Tests.Unit;

public sealed class ChatValidatorTests
{
    [Fact]
    public void SendMessageRequiresTrustedIdentitiesAndDurableRequestIdentity()
    {
        var validator = new SendMessageCommandValidator();
        var valid = new SendMessageCommand(Guid.NewGuid(), Guid.NewGuid(), "پرسش", [], Guid.NewGuid());
        Assert.True(validator.Validate(valid).IsValid);
        Assert.False(validator.Validate(valid with { UserId = Guid.Empty }).IsValid);
        Assert.False(validator.Validate(valid with { SessionId = Guid.Empty }).IsValid);
        Assert.False(validator.Validate(valid with { RequestId = Guid.Empty }).IsValid);
    }

    [Fact]
    public void SendMessageBoundsContentAndDistinctAttachments()
    {
        var validator = new SendMessageCommandValidator();
        var valid = new SendMessageCommand(Guid.NewGuid(), Guid.NewGuid(), new string('x', 32_000), [], Guid.NewGuid());
        Assert.True(validator.Validate(valid).IsValid);
        Assert.False(validator.Validate(valid with { Content = new string('x', 32_001) }).IsValid);
        Assert.False(validator.Validate(valid with { Content = "  " }).IsValid);
        Assert.False(validator.Validate(valid with { Content = "text\0text" }).IsValid);
        var fileId = Guid.NewGuid();
        Assert.False(validator.Validate(valid with { AttachedFileIds = [fileId, fileId] }).IsValid);
        Assert.False(validator.Validate(valid with { AttachedFileIds = [Guid.Empty] }).IsValid);
        Assert.True(validator.Validate(valid with { AttachedFileIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray() }).IsValid);
        Assert.False(validator.Validate(valid with { AttachedFileIds = Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToArray() }).IsValid);
    }

    [Theory]
    [InlineData(-1, 20, false)]
    [InlineData(0, 0, false)]
    [InlineData(0, 1, true)]
    [InlineData(10_000, 100, true)]
    [InlineData(10_001, 100, false)]
    [InlineData(0, 101, false)]
    public void OffsetAndPageSizeBoundariesAreEnforced(int offset, int limit, bool expected)
    {
        Assert.Equal(expected, new GetSessionsQueryValidator().Validate(new GetSessionsQuery(Guid.NewGuid(), offset, limit)).IsValid);
        Assert.Equal(expected, new SearchMessagesQueryValidator().Validate(new SearchMessagesQuery(Guid.NewGuid(), "test", offset, limit)).IsValid);
    }

    [Fact]
    public void MessageCursorCannotBeNegativeAndSearchMustBeBounded()
    {
        Assert.False(new GetMessagesQueryValidator().Validate(new GetMessagesQuery(Guid.NewGuid(), Guid.NewGuid(), -1)).IsValid);
        var validator = new SearchMessagesQueryValidator();
        Assert.False(validator.Validate(new SearchMessagesQuery(Guid.NewGuid(), " ")).IsValid);
        Assert.True(validator.Validate(new SearchMessagesQuery(Guid.NewGuid(), new string('x', 200))).IsValid);
        Assert.False(validator.Validate(new SearchMessagesQuery(Guid.NewGuid(), new string('x', 201))).IsValid);
    }
}
