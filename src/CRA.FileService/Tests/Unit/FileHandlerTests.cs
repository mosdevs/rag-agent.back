using System.Security.Cryptography;
using System.Text;
using CRA.FileService.Application.Commands;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Application.Queries;
using CRA.FileService.Application.Validators;
using CRA.FileService.Domain.Entities;
using Moq;
using Xunit;

namespace CRA.FileService.Tests.Unit;

public sealed class FileHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly TimeProvider Clock = new FixedClock();
    private static readonly string[] UploadOrder = ["validate", "reserve", "write", "commit"];
    private static readonly string[] ProcessingOrder = ["scan", "extract", "write", "extracted"];

    [Fact]
    public async Task UploadReservesStorageThenCommitsMetadataAndLeavesInputOpen()
    {
        var setup = new HandlerFixture();
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("متن پرونده"));
        var result = await setup.Upload.Handle(new UploadFileCommand(Owner, "private.txt", "text/plain", source), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        Assert.True(source.CanRead);
        Assert.Equal("processing", result.Value.Status);
        Assert.Equal(source.Length, result.Value.SizeBytes);
        Assert.Same(source, setup.WrittenContent);
        Assert.Equal(1, setup.Reservations);
        Assert.Single(setup.Blobs);
        Assert.Equal("متن پرونده", Encoding.UTF8.GetString(setup.Blobs.Values.Single()));
        Assert.Equal(UploadOrder, setup.Order);
    }

    [Fact]
    public async Task EmptyAndMalformedContentIsRejectedBeforeDurableReservation()
    {
        var setup = new HandlerFixture();
        using var empty = new MemoryStream();
        var result = await setup.Upload.Handle(new UploadFileCommand(Owner, "file.txt", "text/plain", empty), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsFailed);
        Assert.Equal(0, setup.Reservations);
        setup.Extractor.Setup(x => x.ValidateAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileContentException("invalid"));
        using var invalid = new MemoryStream([0, 1, 2]);
        result = await setup.Upload.Handle(new UploadFileCommand(Owner, "file.txt", "text/plain", invalid), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsFailed);
        Assert.Equal(0, setup.Reservations);
        Assert.Empty(setup.Blobs);
    }

    [Fact]
    public async Task StreamingLimitRejectsFirstByteOverMaximumBeforePersistence()
    {
        var setup = new HandlerFixture();
        using var source = new RepeatedByteStream(UploadedFile.MaxSizeBytes + 1);
        var result = await setup.Upload.Handle(new UploadFileCommand(Owner, "file.txt", "text/plain", source), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsFailed);
        Assert.Equal(0, setup.Reservations);
        Assert.Empty(setup.Blobs);
    }

    [Fact]
    public async Task StorageFailureKeepsDurableReservationForCleanup()
    {
        var setup = new HandlerFixture();
        setup.Storage.Setup(x => x.WriteAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("unavailable"));
        using var source = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<IOException>(() => setup.Upload.Handle(new UploadFileCommand(Owner, "file.txt", "text/plain", source), CancellationToken.None)).ConfigureAwait(true);
        Assert.Equal(FileStatus.Failed, setup.File!.Status);
        setup.Repository.Verify(x => x.AbortUploadAsync(setup.File.Id, Owner, Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(VirusScanResult.Infected, "SCAN_INFECTED", false)]
    [InlineData(VirusScanResult.Unavailable, "SCANNER_UNAVAILABLE", true)]
    public async Task FailedScanningNeverExtractsOrPublishesText(VirusScanResult scan, string code, bool retryable)
    {
        var setup = HandlerFixture.Processing();
        setup.Scanner.Setup(x => x.ScanAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(scan);
        var result = await setup.Process.Handle(new ProcessFileCommand(Owner, setup.File!.Id), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        setup.Extractor.Verify(x => x.ExtractAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        setup.Repository.Verify(x => x.CompleteProcessingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
        setup.Repository.Verify(x => x.FailProcessingAsync(setup.File.Id, Owner, It.IsAny<Guid>(), code, retryable, Now, Now.AddSeconds(30),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(setup.File.CanDownload);
    }

    [Fact]
    public async Task CleanProcessingPublishesOnlyAfterExtractedBlobIsDurable()
    {
        var setup = HandlerFixture.Processing();
        var result = await setup.Process.Handle(new ProcessFileCommand(Owner, setup.File!.Id), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        Assert.Equal(FileStatus.Extracted, setup.File.Status);
        Assert.Equal(0, setup.File.ChunkCount);
        Assert.Equal("متن معتبر", Encoding.UTF8.GetString(setup.Blobs[setup.File.ExtractedTextId]));
        Assert.Equal(ProcessingOrder, setup.Order);
    }

    [Fact]
    public async Task DuplicateOrDeletedProcessingDoesNotReadStorage()
    {
        var setup = new HandlerFixture();
        var result = await setup.Process.Handle(new ProcessFileCommand(Owner, Guid.NewGuid()), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        setup.Storage.Verify(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        setup.Scanner.Verify(x => x.ScanAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeletionDuringExtractionRejectsCommitAndRemovesLateTextBlob()
    {
        var setup = HandlerFixture.Processing();
        setup.Repository.Setup(x => x.CompleteProcessingAsync(It.IsAny<Guid>(), Owner, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => setup.File!.Delete(Now)).ReturnsAsync(false);
        var result = await setup.Process.Handle(new ProcessFileCommand(Owner, setup.File!.Id), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        Assert.Equal(FileStatus.Deleted, setup.File.Status);
        Assert.False(setup.File.CanDownload);
        setup.Storage.Verify(x => x.DeleteAsync(setup.File.ExtractedTextId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessingCancellationRetainsQuarantineAndRecordsRetryBeforePropagating()
    {
        var setup = HandlerFixture.Processing();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        setup.Scanner.Setup(x => x.ScanAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Process.Handle(new ProcessFileCommand(Owner, setup.File!.Id), cancellation.Token)).ConfigureAwait(true);
        setup.Repository.Verify(x => x.FailProcessingAsync(setup.File!.Id, Owner, It.IsAny<Guid>(), "PROCESSING_TIMEOUT", true,
            Now, Now.AddSeconds(30), It.Is<CancellationToken>(token => !token.IsCancellationRequested)), Times.Once);
        Assert.False(setup.File!.CanDownload);
    }

    [Fact]
    public async Task ProviderCancellationRecordsTimeoutRetryWithoutCancellingTheCaller()
    {
        var setup = HandlerFixture.Processing();
        using var caller = new CancellationTokenSource();
        using var providerDeadline = new CancellationTokenSource();
        providerDeadline.Cancel();
        setup.Extractor.Setup(x => x.ExtractAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(providerDeadline.Token));

        var result = await setup.Process.Handle(new ProcessFileCommand(Owner, setup.File!.Id), caller.Token).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.False(caller.IsCancellationRequested);
        Assert.False(setup.File.CanDownload);
        Assert.False(setup.Blobs.ContainsKey(setup.File.ExtractedTextId));
        setup.Repository.Verify(x => x.FailProcessingAsync(setup.File.Id, Owner, It.IsAny<Guid>(), "PROCESSING_TIMEOUT", true,
            Now, Now.AddSeconds(30), It.Is<CancellationToken>(token => !token.IsCancellationRequested)), Times.Once);
        setup.Repository.Verify(x => x.CompleteProcessingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task InvalidExtractedContentFailsWithoutWritingText()
    {
        var setup = HandlerFixture.Processing();
        setup.Extractor.Setup(x => x.ExtractAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FileContentException("invalid"));
        await setup.Process.Handle(new ProcessFileCommand(Owner, setup.File!.Id), CancellationToken.None).ConfigureAwait(true);
        setup.Repository.Verify(x => x.FailProcessingAsync(setup.File.Id, Owner, It.IsAny<Guid>(), "INVALID_CONTENT", false,
            Now, Now.AddSeconds(30), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(setup.Blobs.ContainsKey(setup.File.ExtractedTextId));
    }

    [Fact]
    public async Task CrossOwnerDownloadAndDeleteRevealNoFileOrStorage()
    {
        var setup = HandlerFixture.Processing();
        var foreign = Guid.NewGuid();
        var download = await new DownloadFileQueryHandler(setup.Repository.Object, setup.Storage.Object)
            .Handle(new DownloadFileQuery(foreign, setup.File!.Id), CancellationToken.None).ConfigureAwait(true);
        var deleted = await new DeleteFileCommandHandler(setup.Repository.Object, Clock)
            .Handle(new DeleteFileCommand(foreign, setup.File.Id), CancellationToken.None).ConfigureAwait(true);
        Assert.True(download.IsFailed);
        Assert.True(deleted.IsFailed);
        setup.Storage.Verify(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(FileStatus.Processing, setup.File.Status);
    }

    [Fact]
    public async Task QuarantinedAndFailedFilesCannotBeDownloaded()
    {
        var setup = HandlerFixture.Processing();
        var handler = new DownloadFileQueryHandler(setup.Repository.Object, setup.Storage.Object);
        Assert.True((await handler.Handle(new DownloadFileQuery(Owner, setup.File!.Id), CancellationToken.None).ConfigureAwait(true)).IsFailed);
        setup.File.Fail("SCAN_INFECTED", Now);
        Assert.True((await handler.Handle(new DownloadFileQuery(Owner, setup.File.Id), CancellationToken.None).ConfigureAwait(true)).IsFailed);
        setup.Storage.Verify(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExtractedTextRequiresCurrentGenerationAndRemainsValidAfterIndexAcknowledgment()
    {
        var setup = HandlerFixture.Processing();
        await setup.Process.Handle(new ProcessFileCommand(Owner, setup.File!.Id), CancellationToken.None).ConfigureAwait(true);
        var handler = new GetExtractedTextQueryHandler(setup.Repository.Object, setup.Storage.Object);
        var version = setup.File.ExtractionVersion!.Value;
        Assert.True((await handler.Handle(new GetExtractedTextQuery(Owner, setup.File.Id, version - 1), CancellationToken.None).ConfigureAwait(true)).IsFailed);
        setup.File.MarkReady(4, Now);
        var result = await handler.Handle(new GetExtractedTextQuery(Owner, setup.File.Id, version), CancellationToken.None).ConfigureAwait(true);
        Assert.True(result.IsSuccess);
        using var text = result.Value.Content;
        using var reader = new StreamReader(text);
        Assert.Equal("متن معتبر", await reader.ReadToEndAsync().ConfigureAwait(true));
    }

    [Fact]
    public void ValidationBoundsPaginationAndRejectsArbitraryIdentityOrMime()
    {
        Assert.False(new GetUserFilesQueryValidator().Validate(new GetUserFilesQuery(Guid.Empty)).IsValid);
        Assert.False(new GetUserFilesQueryValidator().Validate(new GetUserFilesQuery(Owner, -1, 101)).IsValid);
        Assert.True(new GetUserFilesQueryValidator().Validate(new GetUserFilesQuery(Owner, 10_000, 100)).IsValid);
        Assert.False(new GetExtractedTextQueryValidator().Validate(new GetExtractedTextQuery(Owner, Guid.NewGuid(), 0)).IsValid);
        using var stream = new MemoryStream([1]);
        Assert.False(new UploadFileCommandValidator().Validate(new UploadFileCommand(Owner, "x.pdf", "text/plain", stream)).IsValid);
    }

    private sealed class HandlerFixture
    {
        public Mock<IFileRepository> Repository { get; } = new();
        public Mock<IFileStorage> Storage { get; } = new();
        public Mock<ITextExtractor> Extractor { get; } = new();
        public Mock<IVirusScanner> Scanner { get; } = new();
        public Dictionary<string, byte[]> Blobs { get; } = [];
        public List<string> Order { get; } = [];
        public UploadedFile? File { get; private set; }
        public Stream? WrittenContent { get; private set; }
        public int Reservations { get; private set; }
        public UploadFileCommandHandler Upload => new(Repository.Object, Storage.Object, Extractor.Object, Clock);
        public ProcessFileCommandHandler Process => new(Repository.Object, Storage.Object, Extractor.Object, Scanner.Object, Clock);

        public HandlerFixture()
        {
            Repository.Setup(x => x.CreateAsync(It.IsAny<UploadedFile>(), It.IsAny<CancellationToken>())).Callback<UploadedFile, CancellationToken>((file, _) =>
            { File = file; Reservations++; Order.Add("reserve"); }).Returns(Task.CompletedTask);
            Repository.Setup(x => x.CompleteUploadAsync(It.IsAny<Guid>(), Owner, It.IsAny<long>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid _, long size, DateTimeOffset now, CancellationToken _) => { File!.CompleteUpload(size, now); Order.Add("commit"); return true; });
            Repository.Setup(x => x.AbortUploadAsync(It.IsAny<Guid>(), Owner, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .Callback(() => File!.Fail("UPLOAD_FAILED", Now)).Returns(Task.CompletedTask);
            Repository.Setup(x => x.FindOwnedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid id, Guid user, CancellationToken _) => File?.Id == id && File.IsOwnedBy(user) ? File : null);
            Repository.Setup(x => x.TryClaimProcessingAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync((Guid id, Guid user, Guid _, DateTimeOffset _, DateTimeOffset _, CancellationToken _) =>
                    File?.Id == id && File.IsOwnedBy(user) && File.Status == FileStatus.Processing ? File : null);
            Repository.Setup(x => x.CompleteProcessingAsync(It.IsAny<Guid>(), Owner, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid _, Guid _, string textId, string hash, DateTimeOffset now, CancellationToken _) =>
                { File!.CompleteProcessing(textId, hash, now); Order.Add("extracted"); return true; });
            Storage.Setup(x => x.WriteAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string id, Stream content, string _, CancellationToken token) =>
                { WrittenContent = content; using var target = new MemoryStream(); await content.CopyToAsync(target, token).ConfigureAwait(true); Blobs[id] = target.ToArray(); Order.Add("write"); });
            Storage.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, CancellationToken _) => new MemoryStream(Blobs[id], writable: false));
            Extractor.Setup(x => x.ValidateAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => Order.Add("validate")).Returns(Task.CompletedTask);
            Extractor.Setup(x => x.ExtractAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => Order.Add("extract")).ReturnsAsync(new ExtractedText("متن معتبر", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("متن معتبر")))));
            Scanner.Setup(x => x.ScanAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>())).Callback(() => Order.Add("scan")).ReturnsAsync(VirusScanResult.Clean);
        }

        public static HandlerFixture Processing()
        {
            var setup = new HandlerFixture { File = UploadedFile.Create(Guid.NewGuid(), Owner, "private.txt", "text/plain", 12, "blob", Now) };
            setup.File.CompleteUpload(12, Now);
            setup.Blobs[setup.File.GridFsId] = Encoding.UTF8.GetBytes("متن معتبر");
            return setup;
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RepeatedByteStream(long remaining) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, remaining);
            buffer.AsSpan(offset, read).Fill((byte)'a');
            remaining -= read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, remaining);
            buffer.Span[..read].Fill((byte)'a');
            remaining -= read;
            return ValueTask.FromResult(read);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task UploadPreservesASeekableStreamsStartingPositionAndStoresOnlyItsRemainingBytes()
    {
        var setup = new HandlerFixture();
        using var source = new MemoryStream("xxvalid text"u8.ToArray());
        source.Position = 2;

        var result = await setup.Upload.Handle(new UploadFileCommand(Owner, "private.txt", "text/plain", source), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        Assert.Equal(10, result.Value.SizeBytes);
        Assert.Same(source, setup.WrittenContent);
        Assert.Equal("valid text", Encoding.UTF8.GetString(setup.Blobs.Values.Single()));
    }

    [Fact]
    public async Task SeekableOversizedUploadIsRejectedBeforeStorageReservation()
    {
        var setup = new HandlerFixture();
        using var source = new MemoryStream(new byte[UploadedFile.MaxSizeBytes + 1]);

        var result = await setup.Upload.Handle(new UploadFileCommand(Owner, "file.txt", "text/plain", source), CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.IsFailed);
        Assert.Equal(0, setup.Reservations);
        Assert.Empty(setup.Blobs);
    }
}
