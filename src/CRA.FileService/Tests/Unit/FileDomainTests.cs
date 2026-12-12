using CRA.FileService.Domain.Entities;
using CRA.FileService.Domain.Events;
using Xunit;

namespace CRA.FileService.Tests.Unit;

public sealed class FileDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
    private static UploadedFile File() => UploadedFile.Create(Guid.NewGuid(), Guid.NewGuid(), " سند.txt ", "text/plain", 20, "reserved", Now);

    [Fact]
    public void ReservationKeepsOriginalAndTextStoragePrivateUntilProcessingCompletes()
    {
        var file = File();
        Assert.Equal("سند.txt", file.OriginalName);
        Assert.Equal("reserved", file.GridFsId);
        Assert.Equal("reserved-text", file.ExtractedTextId);
        Assert.Equal(FileStatus.Uploading, file.Status);
        Assert.Equal(0, file.Progress);
        Assert.Equal(1, file.Version);
        Assert.False(file.CanDownload);
        Assert.Empty(file.DomainEvents);
    }

    [Fact]
    public void ExtractionAndIndexingAreSeparateStateTransitions()
    {
        var file = File();
        file.CompleteUpload(20, Now);
        Assert.Equal(FileStatus.Processing, file.Status);
        Assert.False(file.CanDownload);
        Assert.Equal(10, file.Progress);
        var uploaded = Assert.IsType<DocumentUploaded>(Assert.Single(file.DomainEvents));
        Assert.Equal(file.UserId, uploaded.UserId);
        Assert.Equal(file.Id, uploaded.FileId);
        file.CompleteProcessing(file.ExtractedTextId, new string('A', 64), Now);
        Assert.Equal(FileStatus.Extracted, file.Status);
        Assert.True(file.CanDownload);
        Assert.Equal(0, file.ChunkCount);
        Assert.Equal(80, file.Progress);
        Assert.Equal(3, file.ExtractionVersion);
        Assert.Equal(new string('a', 64), file.ExtractedTextHash);
        file.MarkReady(7, Now);
        Assert.Equal(FileStatus.Ready, file.Status);
        Assert.Equal(100, file.Progress);
        Assert.Equal(7, file.ChunkCount);
        Assert.Equal(4, file.Version);
        Assert.Equal(3, file.ExtractionVersion);
    }

    [Fact]
    public void ReadinessCannotBypassScanAndExtraction()
    {
        var file = File();
        Assert.Throws<InvalidOperationException>(() => file.MarkReady(1, Now));
        Assert.Throws<InvalidOperationException>(() => file.CompleteProcessing(file.ExtractedTextId, new string('a', 64), Now));
        file.CompleteUpload(20, Now);
        Assert.Throws<InvalidOperationException>(() => file.MarkReady(1, Now));
    }

    [Fact]
    public void DeletionIsIdempotentAndRejectsLateExtractionAndIndexing()
    {
        var file = File();
        file.CompleteUpload(20, Now);
        file.Delete(Now);
        file.Delete(Now);
        Assert.Equal(FileStatus.Deleted, file.Status);
        Assert.False(file.IsOwnedBy(file.UserId));
        Assert.False(file.CanDownload);
        Assert.Equal(3, file.Version);
        Assert.Throws<InvalidOperationException>(() => file.CompleteProcessing(file.ExtractedTextId, new string('a', 64), Now));
        Assert.Throws<InvalidOperationException>(() => file.MarkReady(2, Now));
        Assert.Throws<InvalidOperationException>(() => file.Fail("FAILED", Now));
        Assert.IsType<DocumentDeleted>(file.DomainEvents.Last());
    }

    [Fact]
    public void FailedScanningNeverMakesContentDownloadable()
    {
        var file = File();
        file.CompleteUpload(20, Now);
        file.RecordRetry("SCANNER_UNAVAILABLE", Now);
        Assert.Equal(FileStatus.Processing, file.Status);
        Assert.False(file.CanDownload);
        file.Fail("SCAN_INFECTED", Now);
        Assert.Equal(FileStatus.Failed, file.Status);
        Assert.Equal("SCAN_INFECTED", file.ErrorCode);
        Assert.False(file.CanDownload);
        Assert.IsType<DocumentProcessingFailed>(file.DomainEvents.Last());
    }

    [Fact]
    public void FilenameRejectsTraversalAndControlsButPreservesPersianDisplayMetadata()
    {
        Assert.False(UploadedFile.IsValidName("../x.txt"));
        Assert.False(UploadedFile.IsValidName("C:\\x.txt"));
        Assert.False(UploadedFile.IsValidName("file\r\n.txt"));
        Assert.False(UploadedFile.IsValidName(new string('a', 256)));
        Assert.True(UploadedFile.IsValidName("مجوز ارائه خدمات.txt"));
    }

    [Theory]
    [InlineData("x.pdf", "application/pdf")]
    [InlineData("x.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("x.TXT", "text/plain")]
    public void SupportedExtensionAndMimePairsAreAccepted(string name, string mime)
    {
        Assert.True(UploadedFile.IsSupportedFormat(name, mime));
    }

    [Theory]
    [InlineData("x.pdf", "text/plain")]
    [InlineData("x.doc", "application/msword")]
    [InlineData("x.exe", "text/plain")]
    public void MimeMismatchAndUnsupportedFormatsAreRejected(string name, string mime)
    {
        Assert.False(UploadedFile.IsSupportedFormat(name, mime));
    }

    [Fact]
    public void FileSizesHaveInclusiveUpperBoundAndCannotCommitEmptyUploads()
    {
        var file = File();
        Assert.Throws<ArgumentOutOfRangeException>(() => file.CompleteUpload(0, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.CompleteUpload(UploadedFile.MaxSizeBytes + 1, Now));
        file.CompleteUpload(UploadedFile.MaxSizeBytes, Now);
        Assert.Equal(UploadedFile.MaxSizeBytes, file.SizeBytes);
    }

    [Fact]
    public void ExtractionMustUseReservedIdentityAndValidHash()
    {
        var file = File();
        file.CompleteUpload(20, Now);
        Assert.Throws<ArgumentException>(() => file.CompleteProcessing("foreign-text", new string('a', 64), Now));
        Assert.Throws<ArgumentException>(() => file.CompleteProcessing(file.ExtractedTextId, "bad-hash", Now));
        Assert.Throws<ArgumentException>(() => file.Fail("secret exception message", Now));
        Assert.Equal(FileStatus.Processing, file.Status);
    }
}
