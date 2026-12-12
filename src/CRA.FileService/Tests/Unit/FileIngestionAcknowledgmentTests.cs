using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Contracts;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Application.Validators;
using Moq;
using Xunit;

namespace CRA.FileService.Tests.Unit;

public sealed class FileIngestionAcknowledgmentTests
{
    [Fact]
    public async Task HandlerPreservesGenerationProvenanceAndCancellationForCanonicalRepository()
    {
        var repository = new Mock<IFileRepository>(MockBehavior.Strict);
        var now = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource();
        var acknowledgment = ValidAcknowledgment();
        repository.Setup(x => x.AcknowledgeIngestionAsync(acknowledgment, now, cancellation.Token)).Returns(Task.CompletedTask);
        var handler = new AcknowledgeDocumentIngestionCommandHandler(repository.Object, new FixedClock(now));

        var result = await handler.Handle(new AcknowledgeDocumentIngestionCommand(acknowledgment), cancellation.Token).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        repository.Verify(x => x.AcknowledgeIngestionAsync(acknowledgment, now, cancellation.Token), Times.Once);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PersistenceFailureIsPropagatedWithoutClaimingAcknowledgmentSuccess()
    {
        var repository = new Mock<IFileRepository>();
        repository.Setup(x => x.AcknowledgeIngestionAsync(It.IsAny<FileIngestionAcknowledgment>(), It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Database unavailable."));
        var handler = new AcknowledgeDocumentIngestionCommandHandler(repository.Object, TimeProvider.System);

        await Assert.ThrowsAsync<IOException>(() => handler.Handle(new AcknowledgeDocumentIngestionCommand(ValidAcknowledgment()),
            CancellationToken.None)).ConfigureAwait(true);
    }

    [Theory]
    [InlineData("message-id")]
    [InlineData("file-id")]
    [InlineData("owner-id")]
    [InlineData("correlation-id")]
    [InlineData("causation-id")]
    [InlineData("hash-null")]
    [InlineData("hash-length")]
    [InlineData("hash-hex")]
    [InlineData("version-zero")]
    [InlineData("version-overflow")]
    [InlineData("count-zero")]
    [InlineData("count-overflow")]
    [InlineData("contract-version")]
    public void MalformedAcknowledgmentsAreRejected(string scenario)
    {
        var acknowledgment = ValidAcknowledgment();
        acknowledgment = scenario switch
        {
            "message-id" => acknowledgment with { MessageId = Guid.Empty },
            "file-id" => acknowledgment with { FileId = Guid.Empty },
            "owner-id" => acknowledgment with { UserId = Guid.Empty },
            "correlation-id" => acknowledgment with { CorrelationId = Guid.Empty },
            "causation-id" => acknowledgment with { CausationId = Guid.Empty },
            "hash-null" => acknowledgment with { ExtractedTextHash = null! },
            "hash-length" => acknowledgment with { ExtractedTextHash = new string('a', 63) },
            "hash-hex" => acknowledgment with { ExtractedTextHash = new string('g', 64) },
            "version-zero" => acknowledgment with { Version = 0 },
            "version-overflow" => acknowledgment with { Version = long.MaxValue },
            "count-zero" => acknowledgment with { ChunkCount = 0 },
            "count-overflow" => acknowledgment with { ChunkCount = 1_000_001 },
            "contract-version" => acknowledgment with { ContractVersion = 2 },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var result = new AcknowledgeDocumentIngestionCommandValidator().Validate(new AcknowledgeDocumentIngestionCommand(acknowledgment));

        Assert.False(result.IsValid);
        Assert.Single(result.Errors);
    }

    [Fact]
    public void BoundsAllowVersionedAcknowledgmentsAndOptionalCausation()
    {
        var validator = new FileIngestionAcknowledgmentValidator();
        var acknowledgment = ValidAcknowledgment() with
        {
            Version = long.MaxValue - 1,
            ChunkCount = 1_000_000,
            CausationId = null,
            ExtractedTextHash = new string('A', 64)
        };
        Assert.True(validator.Validate(acknowledgment).IsValid);
        Assert.True(validator.Validate(acknowledgment with { Version = 1, ChunkCount = 1, CausationId = Guid.NewGuid() }).IsValid);
        Assert.False(new AcknowledgeDocumentIngestionCommandValidator().Validate(new AcknowledgeDocumentIngestionCommand(null!)).IsValid);
    }

    private static FileIngestionAcknowledgment ValidAcknowledgment() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 3,
        new string('a', 64), 7, Guid.NewGuid(), Guid.NewGuid());

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
