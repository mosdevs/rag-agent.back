using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace CRA.RagService.DatasetPreparation;

/// <summary>Reads source documents without normalizing or chunking their text.</summary>
public static class DatasetReader
{
    private const int MAX_ROW_BYTES = 8 * 1024 * 1024;
    private const int MAX_CONTENT_BYTES = 1024 * 1024;
    private const int MAX_METADATA_CHARACTERS = 2048;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async IAsyncEnumerable<DatasetRecord> ReadAsync(string path, string format,
        FieldMapping mapping, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentNullException.ThrowIfNull(mapping);
        ValidateMapping(mapping);
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var streamScope = stream.ConfigureAwait(false);
        // Only UTF-8 is accepted. Automatic BOM detection would also permit UTF-16/32.
        using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: false);
        var input = new CharacterInput(reader);
        var rows = format.ToLowerInvariant() switch
        {
            "json" => ReadJsonArrayAsync(input, mapping, cancellationToken),
            "jsonl" => ReadJsonLinesAsync(input, mapping, cancellationToken),
            "csv" => ReadCsvAsync(input, mapping, cancellationToken),
            _ => throw new ArgumentException("Supported input formats are json, jsonl and csv.", nameof(format))
        };
        await foreach (var row in rows.ConfigureAwait(false))
            yield return row;
    }

    private static void ValidateMapping(FieldMapping mapping)
    {
        var names = new[] { mapping.Id, mapping.Text, mapping.Title, mapping.Url };
        if (string.IsNullOrWhiteSpace(mapping.Id) || string.IsNullOrWhiteSpace(mapping.Text) ||
            names.Any(name => name is not null && (string.IsNullOrWhiteSpace(name) ||
                name.Length > MAX_METADATA_CHARACTERS || name.Any(char.IsControl))) ||
            names.Where(name => name is not null).Distinct(StringComparer.Ordinal).Count() != names.Count(name => name is not null))
            throw new ArgumentException("Mapped fields must have distinct, nonempty names.", nameof(mapping));
    }

    private static async IAsyncEnumerable<DatasetRecord> ReadJsonArrayAsync(CharacterInput input,
        FieldMapping mapping, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long rowNumber = 1;
        if (await ReadNonWhitespaceAsync(input, cancellationToken).ConfigureAwait(false) != '[')
            throw InvalidRow(rowNumber, "Expected a JSON array.");
        var next = await ReadNonWhitespaceAsync(input, cancellationToken).ConfigureAwait(false);
        if (next == ']')
        {
            await RequireEndAsync(input, cancellationToken).ConfigureAwait(false);
            yield break;
        }
        while (true)
        {
            if (next != '{') throw InvalidRow(rowNumber, "Expected a JSON object.");
            var json = new StringBuilder("{");
            var depth = 1;
            var inString = false;
            var escaped = false;
            var rawBytes = 1;
            while (depth > 0)
            {
                next = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (next < 0) throw InvalidRow(rowNumber, "Unterminated JSON object.");
                var character = (char)next;
                AddToBudget(ref rawBytes, character, rowNumber);
                json.Append(character);
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (character == '\\') escaped = true;
                    else if (character == '"') inString = false;
                }
                else if (character == '"') inString = true;
                else if (character is '{' or '[')
                {
                    if (++depth > 64) throw InvalidRow(rowNumber, "JSON nesting exceeded its limit.");
                }
                else if (character is '}' or ']') depth--;
            }
            yield return ParseJsonRow(json.ToString(), mapping, rowNumber);
            next = await ReadNonWhitespaceAsync(input, cancellationToken).ConfigureAwait(false);
            if (next == ']')
            {
                await RequireEndAsync(input, cancellationToken).ConfigureAwait(false);
                yield break;
            }
            if (next != ',') throw InvalidRow(rowNumber, "Expected a JSON row separator.");
            rowNumber++;
            next = await ReadNonWhitespaceAsync(input, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<DatasetRecord> ReadJsonLinesAsync(CharacterInput input,
        FieldMapping mapping, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long rowNumber = 0;
        while (true)
        {
            rowNumber++;
            var line = new StringBuilder();
            var rawBytes = 0;
            int next;
            while ((next = await input.ReadAsync(cancellationToken).ConfigureAwait(false)) >= 0 && next != '\n')
            {
                AddToBudget(ref rawBytes, (char)next, rowNumber);
                line.Append((char)next);
            }
            if (line.Length == 0 && next < 0) yield break;
            // A single CR belongs to the CRLF delimiter; empty records remain invalid.
            if (line.Length > 0 && line[^1] == '\r') line.Length--;
            yield return ParseJsonRow(line.ToString(), mapping, rowNumber);
            if (next < 0) yield break;
        }
    }

    private static DatasetRecord ParseJsonRow(string json, FieldMapping mapping, long rowNumber)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidRow(rowNumber, "Expected a JSON object.");
            ValidateJsonProperties(root, rowNumber);
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                fields.Add(property.Name, property.Value);
            var id = ReadJsonField(fields, mapping.Id, required: true, rowNumber);
            var text = ReadJsonField(fields, mapping.Text, required: true, rowNumber);
            var title = ReadJsonField(fields, mapping.Title, required: false, rowNumber);
            var url = ReadJsonField(fields, mapping.Url, required: false, rowNumber);
            return ValidateRecord(id ?? string.Empty, text ?? string.Empty, title, url, rowNumber);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            // Parser exceptions can contain source text; expose only a stable diagnostic.
            throw InvalidRow(rowNumber, "Invalid JSON record.");
        }
    }

    private static void ValidateJsonProperties(JsonElement element, long rowNumber)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw InvalidRow(rowNumber, "Duplicate JSON field.");
                ValidateJsonProperties(property.Value, rowNumber);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) ValidateJsonProperties(child, rowNumber);
        }
    }

    private static string? ReadJsonField(Dictionary<string, JsonElement> fields, string? name, bool required, long rowNumber)
    {
        if (name is null) return null;
        if (!fields.TryGetValue(name, out var value))
        {
            if (required) throw InvalidRow(rowNumber, "A required mapped field is missing.");
            return null;
        }
        if (!required && value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw InvalidRow(rowNumber, "Mapped fields must be strings.");
        return value.GetString();
    }

    private static async IAsyncEnumerable<DatasetRecord> ReadCsvAsync(CharacterInput input, FieldMapping mapping,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var header = await ReadCsvRowAsync(input, 1, cancellationToken).ConfigureAwait(false);
        if (header is null) throw InvalidRow(1, "CSV header is missing.");
        if (header.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > MAX_METADATA_CHARACTERS || name.Any(char.IsControl)) ||
            header.Distinct(StringComparer.Ordinal).Count() != header.Count)
            throw InvalidRow(1, "CSV headers must be nonempty and unique.");
        var idIndex = FindColumn(header, mapping.Id);
        var textIndex = FindColumn(header, mapping.Text);
        var titleIndex = FindColumn(header, mapping.Title);
        var urlIndex = FindColumn(header, mapping.Url);
        long rowNumber = 1;
        while (true)
        {
            rowNumber++;
            var row = await ReadCsvRowAsync(input, rowNumber, cancellationToken).ConfigureAwait(false);
            if (row is null) yield break;
            if (row.Count != header.Count) throw InvalidRow(rowNumber, "CSV row does not match its header.");
            yield return ValidateRecord(row[idIndex], row[textIndex], titleIndex < 0 ? null : row[titleIndex],
                urlIndex < 0 ? null : row[urlIndex], rowNumber);
        }
    }

    private static int FindColumn(List<string> header, string? name)
    {
        if (name is null) return -1;
        var index = header.FindIndex(column => string.Equals(column, name, StringComparison.Ordinal));
        if (index < 0) throw InvalidRow(1, "A mapped CSV column is missing.");
        return index;
    }

    private static async Task<List<string>?> ReadCsvRowAsync(CharacterInput input, long rowNumber,
        CancellationToken cancellationToken)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var afterQuote = false;
        var fieldStarted = false;
        var rowStarted = false;
        var rawBytes = 0;
        while (true)
        {
            var next = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (next < 0)
            {
                if (quoted) throw InvalidRow(rowNumber, "Unterminated CSV quoted field.");
                if (!rowStarted) return null;
                fields.Add(field.ToString());
                return fields;
            }
            var character = (char)next;
            rowStarted = true;
            AddToBudget(ref rawBytes, character, rowNumber);
            if (quoted)
            {
                if (character == '"') { quoted = false; afterQuote = true; }
                else field.Append(character);
                continue;
            }
            if (afterQuote && character == '"')
            {
                field.Append('"');
                quoted = true;
                afterQuote = false;
                continue;
            }
            if (character == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
                afterQuote = false;
                if (fields.Count >= 4096) throw InvalidRow(rowNumber, "CSV column limit exceeded.");
            }
            else if (character is '\r' or '\n')
            {
                if (character == '\r')
                {
                    var following = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
                    if (following != '\n' && following >= 0) input.PushBack(following);
                }
                fields.Add(field.ToString());
                return fields;
            }
            else if (afterQuote) throw InvalidRow(rowNumber, "Unexpected data after a CSV quote.");
            else if (character == '"')
            {
                if (fieldStarted) throw InvalidRow(rowNumber, "Unexpected CSV quote.");
                quoted = true;
                fieldStarted = true;
            }
            else
            {
                field.Append(character);
                fieldStarted = true;
            }
        }
    }

    private static DatasetRecord ValidateRecord(string id, string content, string? title, string? url, long rowNumber)
    {
        try
        {
            StrictUtf8.GetByteCount(id);
            if (title is not null) StrictUtf8.GetByteCount(title);
            if (url is not null) StrictUtf8.GetByteCount(url);
        }
        catch (EncoderFallbackException) { throw InvalidRow(rowNumber, "Invalid metadata encoding."); }
        if (string.IsNullOrWhiteSpace(id) || id.Length > MAX_METADATA_CHARACTERS || id.Any(char.IsControl))
            throw InvalidRow(rowNumber, "Invalid source identifier.");
        if (string.IsNullOrWhiteSpace(content) || StrictUtf8.GetByteCount(content) > MAX_CONTENT_BYTES ||
            content.Any(character => char.IsControl(character) && character is not ('\t' or '\r' or '\n')))
            throw InvalidRow(rowNumber, "Invalid document text or text limit exceeded.");
        if (title is not null && (title.Length > MAX_METADATA_CHARACTERS || title.Any(char.IsControl)))
            throw InvalidRow(rowNumber, "Invalid document title.");
        if (string.IsNullOrEmpty(url)) url = null;
        if (url is not null && (url.Length > MAX_METADATA_CHARACTERS || url.Any(char.IsControl) || url != url.Trim() ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo)))
            throw InvalidRow(rowNumber, "Invalid source URL.");
        return new DatasetRecord(id, content, title, url);
    }

    private static void AddToBudget(ref int bytes, char character, long rowNumber)
    {
        // UTF-8 decoder emits surrogate pairs; count their four bytes at the low surrogate.
        bytes += character < 0x80 ? 1 : character < 0x800 ? 2 : char.IsHighSurrogate(character) ? 0 : char.IsLowSurrogate(character) ? 4 : 3;
        if (bytes > MAX_ROW_BYTES) throw InvalidRow(rowNumber, "Raw record limit exceeded.");
    }

    private static async ValueTask<int> ReadNonWhitespaceAsync(CharacterInput input, CancellationToken cancellationToken)
    {
        int character;
        do { character = await input.ReadAsync(cancellationToken).ConfigureAwait(false); }
        while (character is ' ' or '\r' or '\n' or '\t');
        return character;
    }

    private static async Task RequireEndAsync(CharacterInput input, CancellationToken cancellationToken)
    {
        if (await ReadNonWhitespaceAsync(input, cancellationToken).ConfigureAwait(false) >= 0)
            throw InvalidRow(1, "Unexpected content after the JSON array.");
    }

    private static InvalidDataException InvalidRow(long rowNumber, string reason) => new($"Record {rowNumber}: {reason}");

    private sealed class CharacterInput(StreamReader reader)
    {
        private readonly char[] buffer = new char[16 * 1024];
        private int offset;
        private int count;
        private bool beginning = true;
        private int pushedBack = -1;

        public void PushBack(int character) => pushedBack = character;

        public async ValueTask<int> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pushedBack >= 0)
            {
                var value = pushedBack;
                pushedBack = -1;
                return value;
            }
            while (true)
            {
                if (offset == count)
                {
                    try { count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false); }
                    catch (DecoderFallbackException) { throw new InvalidDataException("Input must contain valid UTF-8."); }
                    offset = 0;
                    if (count == 0) return -1;
                }
                var character = buffer[offset++];
                if (beginning)
                {
                    beginning = false;
                    if (character == '\uFEFF') continue;
                }
                return character;
            }
        }
    }
}
