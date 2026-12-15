using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Infrastructure.Extraction;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace CRA.FileService.Tests.Contracts;

public sealed class DocumentTextExtractorTests
{
    private const string DocxMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private static DocumentTextExtractor Extractor(DocumentExtractionOptions? options = null) => new(Options.Create(options ?? new()));

    [Fact]
    public async Task Txt_preserves_Persian_ZWNJ_and_mixed_language_and_hashes_exact_text()
    {
        const string text = "می‌روم، ي ك سلام!\nEnglish 123 ؟";
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await Extractor().ValidateAsync(content, "test.TXT", "text/plain", default).ConfigureAwait(true);
        Assert.Equal(0, content.Position);
        var result = await Extractor().ExtractAsync(content, "text/plain", default).ConfigureAwait(true);
        Assert.Equal(text, result.Content);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(), result.Sha256);
    }

    [Fact]
    public async Task Validation_reads_seekable_stream_from_its_current_position_and_restores_it()
    {
        using var content = new MemoryStream([0xFF, .. "valid text"u8.ToArray()]);
        content.Position = 1;

        await Extractor().ValidateAsync(content, "test.txt", "text/plain", default).ConfigureAwait(true);

        Assert.Equal(1, content.Position);
    }

    [Fact]
    public async Task Validation_reads_docx_from_a_seekable_stream_slice()
    {
        using var docx = Docx("document text");
        using var content = new MemoryStream();
        await content.WriteAsync(new byte[] { 0xFF, 0xFE }).ConfigureAwait(true);
        await content.WriteAsync(docx.ToArray()).ConfigureAwait(true);
        content.Position = 2;

        await Extractor().ValidateAsync(content, "document.docx", DocxMime, default).ConfigureAwait(true);

        Assert.Equal(2, content.Position);
    }

    [Fact]
    public async Task Validation_reads_pdf_header_and_tail_from_a_seekable_stream_slice()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(200, 200).AddText("PDF text", 12, new PdfPoint(20, 100), font);
        using var content = new MemoryStream();
        await content.WriteAsync(new byte[] { 0xFF, 0xFE }).ConfigureAwait(true);
        await content.WriteAsync(builder.Build()).ConfigureAwait(true);
        content.Position = 2;

        await Extractor().ValidateAsync(content, "document.pdf", "application/pdf", default).ConfigureAwait(true);

        Assert.Equal(2, content.Position);
    }

    [Fact]
    public async Task Docx_extracts_paragraphs_without_changing_original_letters()
    {
        using var content = Docx("سلام می‌روم", "English");
        await Extractor().ValidateAsync(content, "document.docx", DocxMime, default).ConfigureAwait(true);
        var result = await Extractor().ExtractAsync(content, DocxMime, default).ConfigureAwait(true);
        Assert.Equal("سلام می‌روم\nEnglish\n", result.Content);
    }

    [Fact]
    public async Task Pdf_extracts_page_text_with_page_boundary()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(200, 200).AddText("Hello PDF", 12, new PdfPoint(20, 100), font);
        using var content = new MemoryStream(builder.Build());
        await Extractor().ValidateAsync(content, "document.pdf", "application/pdf", default).ConfigureAwait(true);
        var result = await Extractor().ExtractAsync(content, "application/pdf", default).ConfigureAwait(true);
        Assert.Equal("Hello PDF\n", result.Content);
    }

    [Theory]
    [InlineData("extension")]
    [InlineData("mime")]
    [InlineData("binary")]
    [InlineData("utf8")]
    [InlineData("empty")]
    [InlineData("pdf-header")]
    [InlineData("pdf-truncated")]
    [InlineData("zip-disguised")]
    public async Task Invalid_upload_formats_are_rejected(string scenario)
    {
        var bytes = scenario switch
        {
            "binary" => new byte[] { 0, 1, 2, 3 },
            "utf8" => new byte[] { 0xC0, 0xAF },
            "empty" => [],
            "pdf-truncated" => "%PDF-1.7\ntruncated"u8.ToArray(),
            "zip-disguised" => "not zip"u8.ToArray(),
            _ => "hello text"u8.ToArray()
        };
        using var content = new MemoryStream(bytes);
        var filename = scenario switch { "extension" => "document.exe", "pdf-header" or "pdf-truncated" => "document.pdf", "zip-disguised" => "document.docx", _ => "document.txt" };
        var mime = scenario switch { "mime" or "pdf-header" or "pdf-truncated" => "application/pdf", "zip-disguised" => DocxMime, _ => "text/plain" };
        await Assert.ThrowsAsync<FileContentException>(() => Extractor().ValidateAsync(content, filename, mime, default)).ConfigureAwait(true);
    }

    [Theory]
    [InlineData("external")]
    [InlineData("dtd")]
    [InlineData("macro")]
    [InlineData("entries")]
    [InlineData("expanded")]
    [InlineData("ratio")]
    public async Task Unsafe_docx_packages_are_rejected(string scenario)
    {
        using var content = Docx(scenario == "ratio" ? new string('x', 50000) : "document");
        var options = new DocumentExtractionOptions();
        if (scenario == "entries") options.MaxArchiveEntries = 1;
        else if (scenario == "expanded") options.MaxExpandedBytes = 32;
        else if (scenario == "ratio") options.MaxCompressionRatio = 2;
        else
        {
            using var archive = new ZipArchive(content, ZipArchiveMode.Update, leaveOpen: true);
            var entry = archive.CreateEntry(scenario == "macro" ? "word/vbaProject.bin" : "word/_rels/hostile.rels");
            var stream = entry.Open();
            await using var streamScope = stream.ConfigureAwait(true);
            var xml = scenario == "external"
                ? "<Relationships><Relationship TargetMode=\"External\" Target=\"https://example.invalid/private\"/></Relationships>"
                : "<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///etc/passwd'>]><x>&e;</x>";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(xml)).ConfigureAwait(true);
        }
        content.Position = 0;
        await Assert.ThrowsAsync<FileContentException>(() => Extractor(options).ExtractAsync(content, DocxMime, default)).ConfigureAwait(true);
    }

    [Fact]
    public async Task Text_and_page_limits_stop_extraction()
    {
        using var text = new MemoryStream("123456"u8.ToArray());
        await Assert.ThrowsAsync<FileContentException>(() => Extractor(new() { MaxCharacters = 5 }).ExtractAsync(text, "text/plain", default)).ConfigureAwait(true);
        var builder = new PdfDocumentBuilder();
        builder.AddPage(200, 200);
        builder.AddPage(200, 200);
        using var pdf = new MemoryStream(builder.Build());
        await Assert.ThrowsAsync<FileContentException>(() => Extractor(new() { MaxPdfPages = 1 }).ExtractAsync(pdf, "application/pdf", default)).ConfigureAwait(true);
    }

    [Fact]
    public async Task Caller_cancellation_stops_reads_and_preserves_original_stream_ownership()
    {
        using var text = new MemoryStream("content"u8.ToArray());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Extractor().ExtractAsync(text, "text/plain", cancellation.Token)).ConfigureAwait(true);
        Assert.True(text.CanRead);
    }

    internal static MemoryStream Docx(params string[] paragraphs)
    {
        var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document, true))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(paragraphs.Select(text => new Paragraph(new Run(new Text(text))))));
            main.Document.Save();
        }
        stream.Position = 0;
        return stream;
    }
}
