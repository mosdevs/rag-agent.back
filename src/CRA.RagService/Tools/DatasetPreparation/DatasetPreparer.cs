using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CRA.RagService.DatasetPreparation;

public sealed record PreparationOptions(string InputPath, string OutputDirectory, string DatasetId,
    string Revision, string ScopeReference, string Format, FieldMapping Fields, int BatchSize = 100, bool Resume = false);

public sealed record PreparationProgress(int PreparedDocuments, int PreparedBatches);
public sealed record PreparedBatch(string FileName, int DocumentCount, string Sha256);
public sealed record PreparationManifest(int SchemaVersion, string Status, string Fingerprint, string InputSha256,
    string DatasetId, string Revision, string ScopeReference, int DocumentCount, IReadOnlyList<PreparedBatch> Batches);

/// <summary>Prepares original documents for the external RAG owner; never chunks, embeds or publishes them.</summary>
public static partial class DatasetPreparer
{
    private const int MAX_BATCH_BYTES = 8 * 1024 * 1024;
    private const int MAX_DOCUMENTS = 1_000_000;
    private const int MAX_BATCHES = 10_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<PreparationManifest> PrepareAsync(PreparationOptions options,
        IProgress<PreparationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        Validate(options);
        cancellationToken.ThrowIfCancellationRequested();
        var input = Path.GetFullPath(options.InputPath);
        var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.OutputDirectory));
        if (input == output || input.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Input must be outside the output directory.");
        var existed = Directory.Exists(output);
        if (existed && !options.Resume) throw new InvalidDataException("Output already exists; use resume with the original input and options.");
        if (options.Resume && !existed) throw new InvalidDataException("There is no preparation to resume.");
        var inputHash = await HashFileAsync(input, cancellationToken).ConfigureAwait(false);
        var fingerprint = Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            options.DatasetId,
            options.Revision,
            options.ScopeReference,
            options.Format,
            options.Fields,
            options.BatchSize,
            inputSha256 = inputHash
        }, JsonOptions));
        Directory.CreateDirectory(output);
        RejectLink(output);
        var lockPath = Path.Combine(output, ".prepare.lock");
        RejectLink(lockPath);
        using var preparationLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var manifestPath = Path.Combine(output, "manifest.json");
        RejectLink(manifestPath);
        var manifest = new PreparationManifest(1, "preparing", fingerprint, inputHash, options.DatasetId,
            options.Revision, options.ScopeReference, 0, []);
        PreparationManifest? previous = null;
        if (options.Resume)
        {
            previous = await ReadManifestAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            if (previous.SchemaVersion != 1 || previous.Fingerprint != fingerprint || previous.InputSha256 != inputHash ||
                previous.DatasetId != options.DatasetId || previous.Revision != options.Revision ||
                previous.ScopeReference != options.ScopeReference || previous.Status is not ("preparing" or "prepared") ||
                previous.Batches is null || previous.Batches.Count > MAX_BATCHES || previous.DocumentCount < 0 ||
                previous.DocumentCount > MAX_DOCUMENTS)
                throw new InvalidDataException("Input or preparation settings differ from the checkpoint.");
            var count = 0;
            for (var i = 0; i < previous.Batches.Count; i++)
            {
                var batch = previous.Batches[i];
                if (batch is null || batch.FileName != BatchName(i + 1) || batch.DocumentCount is < 1 or > 1000)
                    throw new InvalidDataException("Invalid preparation checkpoint.");
                var batchPath = Path.Combine(output, batch.FileName);
                RejectLink(batchPath);
                if (!File.Exists(batchPath) || await HashFileAsync(batchPath, cancellationToken).ConfigureAwait(false) != batch.Sha256)
                    throw new InvalidDataException("A checkpoint batch is missing or changed.");
                count += batch.DocumentCount;
            }
            if (count != previous.DocumentCount) throw new InvalidDataException("Invalid checkpoint document count.");
        }
        CheckOutputFiles(output);
        if (previous is null) await WriteJsonAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);

        var identities = new HashSet<string>(StringComparer.Ordinal);
        var batches = new List<PreparedBatch>();
        using var buffer = new MemoryStream();
        var batchDocuments = 0;
        var total = 0;
        await foreach (var record in DatasetReader.ReadAsync(input, options.Format, options.Fields, cancellationToken).ConfigureAwait(false))
        {
            if (!identities.Add(record.SourceId)) throw new InvalidDataException("Duplicate source ID in dataset.");
            if (++total > MAX_DOCUMENTS) throw new InvalidDataException("Dataset exceeds the document budget.");
            var line = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                options.DatasetId,
                options.Revision,
                sourceType = "cra_dataset",
                documentId = Hash(Encoding.UTF8.GetBytes(options.DatasetId + "\0" + record.SourceId)),
                record.SourceId,
                record.Content,
                contentSha256 = Hash(Encoding.UTF8.GetBytes(record.Content)),
                record.Title,
                record.Url,
                accessScope = "cra_corpus",
                options.ScopeReference
            }, JsonOptions);
            if (buffer.Length > 0 && buffer.Length + line.Length + 1 > MAX_BATCH_BYTES)
                await CommitBatchAsync().ConfigureAwait(false);
            if (line.Length + 1 > MAX_BATCH_BYTES) throw new InvalidDataException("Serialized document exceeds the batch budget.");
            await buffer.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            buffer.WriteByte((byte)'\n');
            batchDocuments++;
            if (batchDocuments == options.BatchSize) await CommitBatchAsync().ConfigureAwait(false);
        }
        if (batchDocuments > 0) await CommitBatchAsync().ConfigureAwait(false);
        if (total == 0) throw new InvalidDataException("Dataset contains no documents.");
        if (previous is not null && previous.Batches.Count > batches.Count)
            throw new InvalidDataException("Checkpoint contains unexpected batches.");
        var expected = batches.Select(batch => batch.FileName).ToHashSet(StringComparer.Ordinal);
        if (Directory.EnumerateFiles(output, "batch-*.jsonl").Any(path => !expected.Contains(Path.GetFileName(path))))
            throw new InvalidDataException("Output contains unexpected batches.");
        // Detect edits during preparation before publishing a complete manifest.
        if (await HashFileAsync(input, cancellationToken).ConfigureAwait(false) != inputHash)
            throw new InvalidDataException("Input changed during preparation; use a new output directory.");
        manifest = manifest with { Status = "prepared", DocumentCount = total, Batches = batches.ToArray() };
        await WriteJsonAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);
        return manifest;

        async Task CommitBatchAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (batches.Count >= MAX_BATCHES) throw new InvalidDataException("Dataset exceeds the batch budget.");
            var bytes = buffer.ToArray();
            var batch = new PreparedBatch(BatchName(batches.Count + 1), batchDocuments, Hash(bytes));
            var path = Path.Combine(output, batch.FileName);
            RejectLink(path);
            if (File.Exists(path))
            {
                if (await HashFileAsync(path, cancellationToken).ConfigureAwait(false) != batch.Sha256)
                    throw new InvalidDataException("Existing batch differs from the canonical input.");
            }
            else await WriteAtomicAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            if (previous is not null && batches.Count < previous.Batches.Count && previous.Batches[batches.Count] != batch)
                throw new InvalidDataException("Batch differs from the preparation checkpoint.");
            batches.Add(batch);
            manifest = manifest with { DocumentCount = batches.Sum(item => item.DocumentCount), Batches = batches.ToArray() };
            // Keep the last durable checkpoint until replay has reached it.
            if (previous is null || batches.Count >= previous.Batches.Count)
                await WriteJsonAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);
            progress?.Report(new PreparationProgress(manifest.DocumentCount, batches.Count));
            buffer.SetLength(0);
            batchDocuments = 0;
        }
    }

    private static void Validate(PreparationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.InputPath) || string.IsNullOrWhiteSpace(options.OutputDirectory) ||
            options.DatasetId is null || !DatasetIdPattern().IsMatch(options.DatasetId) ||
            !Printable(options.Revision, 128) || !Printable(options.ScopeReference, 2048) ||
            options.Format is not ("json" or "jsonl" or "csv") || options.BatchSize is < 1 or > 1000 ||
            options.Fields is null || !Printable(options.Fields.Id, 128) || !Printable(options.Fields.Text, 128) ||
            options.Fields.Title is not null && !Printable(options.Fields.Title, 128) ||
            options.Fields.Url is not null && !Printable(options.Fields.Url, 128))
            throw new ArgumentException("Invalid dataset settings; check format, field mapping, identity, revision, scope reference and batch size.");
    }

    private static bool Printable(string? value, int maximum) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= maximum && !value.Any(char.IsControl);

    private static string BatchName(int index) => $"batch-{index:D6}.jsonl";
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Output links are not supported.");
    }

    private static void CheckOutputFiles(string output)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(output))
        {
            RejectLink(path);
            var name = Path.GetFileName(path);
            if (Directory.Exists(path) || name is not ("manifest.json" or "manifest.json.tmp" or ".prepare.lock") &&
                !BatchFilePattern().IsMatch(name))
                throw new InvalidDataException("Output contains unrelated files.");
        }
    }

    private static async Task<PreparationManifest> ReadManifestAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Preparation checkpoint is missing or exceeds its budget.");
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<PreparationManifest>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Invalid preparation checkpoint.");
        }
        catch (JsonException) { throw new InvalidDataException("Invalid preparation checkpoint."); }
    }

    private static Task WriteJsonAsync(string path, PreparationManifest manifest, CancellationToken cancellationToken) =>
        WriteAtomicAsync(path, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions), cancellationToken);

    private static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        RejectLink(temporary);
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(temporary, path, overwrite: true);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatasetIdPattern();
    [GeneratedRegex("^batch-[0-9]{6}\\.jsonl(\\.tmp)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BatchFilePattern();
}
