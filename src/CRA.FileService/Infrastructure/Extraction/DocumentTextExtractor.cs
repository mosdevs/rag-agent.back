using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using CRA.FileService.Application.Interfaces;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;

namespace CRA.FileService.Infrastructure.Extraction;

/// <summary>Reads bounded input on disk; preserves the original Unicode text for later RAG tokenization.</summary>
public sealed class DocumentTextExtractor(IOptions<DocumentExtractionOptions> options) : ITextExtractor
{
    private const long MaxFileBytes = 50L * 1024 * 1024;
    private const string DocxMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly DocumentExtractionOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    public async Task ValidateAsync(Stream content, string originalName, string mimeType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(originalName);
        ArgumentNullException.ThrowIfNull(mimeType);
        var extension = Path.GetExtension(originalName).ToLowerInvariant();
        var expected = extension switch { ".txt" => "text/plain", ".pdf" => "application/pdf", ".docx" => DocxMime, _ => string.Empty };
        if (expected.Length == 0 || !string.Equals(mimeType, expected, StringComparison.OrdinalIgnoreCase))
            throw new FileContentException("Only matching PDF, DOCX and UTF-8 TXT files are supported.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        var originalPosition = content.CanSeek ? content.Position : (long?)null;
        try
        {
            if (content.CanSeek)
            {
                var remainingBytes = content.Length - content.Position;
                if (remainingBytes <= 0)
                    throw new FileContentException("The file is empty.");
                if (remainingBytes > MaxFileBytes)
                    throw new FileContentException("File exceeds the maximum allowed size.");
                using var slice = new ReadOnlyStreamSlice(content, content.Position, remainingBytes);
                await ValidateContentAsync(slice, mimeType.ToLowerInvariant(), timeout.Token, shallow: true).ConfigureAwait(false);
            }
            else
            {
                var disk = await CopyToDiskAsync(content, timeout.Token).ConfigureAwait(false);
                await using var diskScope = disk.ConfigureAwait(false);
                await ValidateContentAsync(disk, mimeType.ToLowerInvariant(), timeout.Token, shallow: true).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or XmlException or DecoderFallbackException)
        {
            throw new FileContentException("The document format is invalid or exceeds processing limits.");
        }
        finally { if (originalPosition.HasValue) content.Position = originalPosition.Value; }
    }

    public async Task<ExtractedText> ExtractAsync(Stream content, string mimeType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(mimeType);
        mimeType = mimeType.ToLowerInvariant();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            var disk = await CopyToDiskAsync(content, timeout.Token).ConfigureAwait(false);
            await using var diskScope = disk.ConfigureAwait(false);
            await ValidateContentAsync(disk, mimeType, timeout.Token).ConfigureAwait(false);
            disk.Position = 0;
            var text = mimeType switch
            {
                "text/plain" => await ReadTextAsync(disk, timeout.Token).ConfigureAwait(false),
                "application/pdf" => ReadPdf(disk, timeout.Token),
                DocxMime => ReadDocx(disk, timeout.Token),
                _ => throw new FileContentException("Unsupported document format.")
            };
            if (string.IsNullOrWhiteSpace(text))
                throw new FileContentException("The document contains no extractable text.");
            timeout.Token.ThrowIfCancellationRequested();
            return new ExtractedText(text, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant());
        }
        catch (Exception exception) when (exception is InvalidDataException or XmlException or DecoderFallbackException or OpenXmlPackageException)
        {
            throw new FileContentException("The document format is invalid or exceeds processing limits.");
        }
    }

    private static async Task<FileStream> CopyToDiskAsync(Stream content, CancellationToken cancellationToken)
    {
        var diskOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows()) diskOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var disk = new FileStream(Path.Combine(Path.GetTempPath(), "cra-document-" + Guid.NewGuid().ToString("N")), diskOptions);
        try
        {
            var buffer = new byte[64 * 1024];
            long size = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                size += read;
                if (size > MaxFileBytes) throw new FileContentException("File exceeds the maximum allowed size.");
                await disk.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            if (size == 0) throw new FileContentException("The file is empty.");
            disk.Position = 0;
            return disk;
        }
        catch { await disk.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task ValidateContentAsync(Stream disk, string mimeType, CancellationToken cancellationToken, bool shallow = false)
    {
        disk.Position = 0;
        switch (mimeType)
        {
            case "text/plain":
                _ = await ReadTextAsync(disk, cancellationToken).ConfigureAwait(false);
                break;
            case "application/pdf":
                var header = new byte[8];
                if (await disk.ReadAsync(header, cancellationToken).ConfigureAwait(false) != header.Length ||
                    !header.AsSpan(0, 5).SequenceEqual("%PDF-"u8) || header[5] is < (byte)'1' or > (byte)'2' || header[6] != '.')
                    throw new FileContentException("The file is not a supported PDF document.");
                var tail = new byte[Math.Min(1024, (int)disk.Length)];
                disk.Position = disk.Length - tail.Length;
                await disk.ReadExactlyAsync(tail, cancellationToken).ConfigureAwait(false);
                if (!Encoding.ASCII.GetString(tail).Contains("%%EOF", StringComparison.Ordinal))
                    throw new FileContentException("The PDF document is incomplete.");
                break;
            case DocxMime:
                if (shallow)
                {
                    var signature = new byte[4];
                    if (await disk.ReadAsync(signature, cancellationToken).ConfigureAwait(false) != 4 || !signature.AsSpan().SequenceEqual("PK\u0003\u0004"u8))
                        throw new FileContentException("The file is not a DOCX package.");
                }
                else await ValidateDocxAsync(disk, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new FileContentException("Unsupported document format.");
        }
        disk.Position = 0;
    }

    private async Task<string> ReadTextAsync(Stream content, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(content, StrictUtf8, false, 4096, leaveOpen: true);
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            foreach (var value in buffer.AsSpan(0, read))
                if (char.IsControl(value) && value is not '\r' and not '\n' and not '\t')
                    throw new FileContentException("TXT files must contain UTF-8 text without binary control characters.");
            Append(text, buffer.AsSpan(0, read));
        }
        // Only an encoding marker is removed; letters/ZWNJ and citation text are preserved.
        return text.Length > 0 && text[0] == '\uFEFF' ? text.ToString(1, text.Length - 1) : text.ToString();
    }

    private async Task ValidateDocxAsync(Stream content, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > _options.MaxArchiveEntries || archive.GetEntry("[Content_Types].xml") is null ||
            archive.GetEntry("word/document.xml") is null || archive.GetEntry("_rels/.rels") is null)
            throw new FileContentException("The file is not a bounded DOCX package.");
        long expanded = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? defaultXmlType = null;
        string? documentOverrideType = null;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            expanded = checked(expanded + entry.Length);
            if (!names.Add(entry.FullName) || entry.FullName.Contains("..", StringComparison.Ordinal) || entry.FullName.StartsWith('/') ||
                entry.FullName.Contains('\\') || entry.FullName.Contains("vbaProject", StringComparison.OrdinalIgnoreCase) ||
                expanded > _options.MaxExpandedBytes || entry.Length > Math.Max(1, entry.CompressedLength) * _options.MaxCompressionRatio)
                throw new FileContentException("DOCX archive contents exceed safe processing limits.");
            var stream = entry.Open();
            await using var streamScope = stream.ConfigureAwait(false);
            if (entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            {
                using var xml = XmlReader.Create(stream, new XmlReaderSettings
                {
                    Async = true,
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = _options.MaxExpandedBytes,
                    IgnoreComments = true
                });
                while (await xml.ReadAsync().ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (xml.NodeType != XmlNodeType.Element) continue;
                    if (xml.LocalName == "Relationship" && string.Equals(xml.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
                        throw new FileContentException("External DOCX resources are not supported.");
                    var type = xml.GetAttribute("ContentType");
                    if (type?.Contains("macroEnabled", StringComparison.OrdinalIgnoreCase) == true || type?.Contains("vbaProject", StringComparison.OrdinalIgnoreCase) == true)
                        throw new FileContentException("Macro-enabled documents are not supported.");
                    if (entry.FullName == "[Content_Types].xml")
                    {
                        if (xml.LocalName == "Override" && xml.GetAttribute("PartName") == "/word/document.xml")
                            documentOverrideType = type;
                        else if (xml.LocalName == "Default" && string.Equals(xml.GetAttribute("Extension"), "xml", StringComparison.OrdinalIgnoreCase))
                            defaultXmlType = type;
                    }
                }
            }
            else
            {
                // Read all expanded bytes, including media, instead of trusting ZIP central-directory lengths.
                var buffer = new byte[8192];
                long actual = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                    if ((actual += read) > entry.Length) throw new FileContentException("The DOCX archive entry length is invalid.");
            }
        }
        if ((documentOverrideType ?? defaultXmlType) != "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")
            throw new FileContentException("The package does not contain a DOCX document.");
    }

    private string ReadPdf(Stream content, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        using var guarded = new GuardedReadStream(content, cancellationToken);
        using var document = PdfDocument.Open(guarded, ParsingOptions.LenientParsingOff);
        if (document.NumberOfPages > _options.MaxPdfPages)
            throw new FileContentException("The PDF exceeds the page limit.");
        var text = new StringBuilder();
        for (var page = 1; page <= document.NumberOfPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.Elapsed > TimeSpan.FromSeconds(_options.TimeoutSeconds))
                throw new FileContentException("The PDF exceeds the extraction time limit.");
            Append(text, document.GetPage(page).Text.AsSpan());
            Append(text, "\n".AsSpan());
        }
        return text.ToString();
    }

    private string ReadDocx(Stream content, CancellationToken cancellationToken)
    {
        using var package = WordprocessingDocument.Open(content, false,
            new OpenSettings { AutoSave = false, MaxCharactersInPart = _options.MaxExpandedBytes });
        if (package.MainDocumentPart is null) throw new FileContentException("The DOCX main document is missing.");
        using var reader = OpenXmlReader.Create(package.MainDocumentPart);
        var text = new StringBuilder();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.ElementType == typeof(DocumentFormat.OpenXml.Wordprocessing.Text) && reader.IsStartElement)
                Append(text, reader.GetText().AsSpan());
            else if (reader.ElementType == typeof(DocumentFormat.OpenXml.Wordprocessing.Paragraph) && reader.IsEndElement)
                Append(text, "\n".AsSpan());
            else if (reader.ElementType == typeof(DocumentFormat.OpenXml.Wordprocessing.TabChar) && reader.IsStartElement)
                Append(text, "\t".AsSpan());
            else if (reader.ElementType == typeof(DocumentFormat.OpenXml.Wordprocessing.Break) && reader.IsStartElement)
                Append(text, "\n".AsSpan());
        }
        return text.ToString();
    }

    private void Append(StringBuilder text, ReadOnlySpan<char> value)
    {
        if (text.Length + (long)value.Length > _options.MaxCharacters)
            throw new FileContentException("The document exceeds the extracted text limit.");
        text.Append(value);
    }

    private sealed class GuardedReadStream(Stream inner, CancellationToken cancellationToken) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set { cancellationToken.ThrowIfCancellationRequested(); inner.Position = value; } }
        public override int Read(byte[] buffer, int offset, int count) { cancellationToken.ThrowIfCancellationRequested(); return inner.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { cancellationToken.ThrowIfCancellationRequested(); return inner.Read(buffer); }
        public override int ReadByte() { cancellationToken.ThrowIfCancellationRequested(); return inner.ReadByte(); }
        public override long Seek(long offset, SeekOrigin origin) { cancellationToken.ThrowIfCancellationRequested(); return inner.Seek(offset, origin); }
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ReadOnlyStreamSlice(Stream inner, long origin, long length) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => inner.Position - origin;
            set
            {
                if (value < 0 || value > length) throw new ArgumentOutOfRangeException(nameof(value));
                inner.Position = origin + value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (offset > buffer.Length - count) throw new ArgumentException("Offset and count exceed the buffer bounds.");
            var remaining = length - Position;
            return remaining <= 0 ? 0 : inner.Read(buffer, offset, (int)Math.Min(count, remaining));
        }

        public override int Read(Span<byte> buffer)
        {
            var remaining = length - Position;
            return remaining <= 0 ? 0 : inner.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var remaining = length - Position;
            return remaining <= 0 ? ValueTask.FromResult(0) : inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (offset > buffer.Length - count) throw new ArgumentException("Offset and count exceed the buffer bounds.");
            var remaining = length - Position;
            return remaining <= 0 ? Task.FromResult(0) : inner.ReadAsync(buffer, offset, (int)Math.Min(count, remaining), cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin seekOrigin)
        {
            var target = seekOrigin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(Position + offset),
                SeekOrigin.End => checked(length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(seekOrigin))
            };
            Position = target;
            return target;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            // The caller owns the underlying upload stream.
            base.Dispose(disposing);
        }
    }
}
