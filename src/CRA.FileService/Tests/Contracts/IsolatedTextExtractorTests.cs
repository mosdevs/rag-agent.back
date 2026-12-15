using System.Text;
using CRA.FileService.Api.Authentication;
using CRA.FileService.Application.Interfaces;
using CRA.FileService.Infrastructure.Extraction;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace CRA.FileService.Tests.Contracts;

public sealed class IsolatedTextExtractorTests
{
    [Fact]
    public async Task Private_worker_extracts_bounded_text_and_preserves_exact_source()
    {
        var extractor = Worker();
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("سلام می‌روم\n123"));
        var extracted = await extractor.ExtractAsync(content, "text/plain", default).ConfigureAwait(true);
        Assert.Equal("سلام می‌روم\n123", extracted.Content);
        Assert.Equal(64, extracted.Sha256.Length);
    }

    [Fact]
    public async Task Worker_can_read_parent_staged_pdf_and_docx_files()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(200, 200).AddText("Private PDF", 12, new PdfPoint(20, 100), font);
        using var pdf = new MemoryStream(builder.Build());
        using var docx = DocumentTextExtractorTests.Docx("گزارش خصوصی", "می‌روم");
        var worker = Worker();
        var pdfText = await worker.ExtractAsync(pdf, "application/pdf", default).ConfigureAwait(true);
        var docxText = await worker.ExtractAsync(docx,
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document", default).ConfigureAwait(true);
        Assert.Equal("Private PDF\n", pdfText.Content);
        Assert.Equal("گزارش خصوصی\nمی‌روم\n", docxText.Content);
        Assert.True(pdf.CanRead && docx.CanRead);
    }

    [Fact]
    public async Task Private_worker_rejects_malformed_input_without_exposing_parser_diagnostics()
    {
        using var content = new MemoryStream("%PDF-1.7\nprivate corrupt document\n%%EOF"u8.ToArray());
        var exception = await Assert.ThrowsAsync<FileContentException>(() => Worker().ExtractAsync(content, "application/pdf", default)).ConfigureAwait(true);
        Assert.Equal("The document could not be safely extracted.", exception.Message);
    }

    [Fact]
    public async Task Worker_requires_configured_entry_point_and_propagates_cancellation()
    {
        using var content = new MemoryStream("text"u8.ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => new IsolatedTextExtractor(Options.Create(new DocumentExtractionOptions()))
            .ExtractAsync(content, "text/plain", default)).ConfigureAwait(true);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().ExtractAsync(content, "text/plain", cancellation.Token)).ConfigureAwait(true);
    }

    private static IsolatedTextExtractor Worker() => new(Options.Create(new DocumentExtractionOptions
    {
        WorkerAssemblyPath = typeof(FileJwtOptions).Assembly.Location,
        TimeoutSeconds = 10
    }));
}
