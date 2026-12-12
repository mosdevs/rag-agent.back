using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CRA.RagService.DatasetPreparation;
using Xunit;

namespace CRA.RagService.Tests;

public sealed class DatasetPreparationTests : IDisposable
{
    private static readonly string[] TwoSourceIds = ["a", "b"];
    private static readonly string[] ThreeSourceIds = ["first", "second", "third"];
    private static readonly int[] BatchDocumentCounts = [2, 1];
    private readonly string directory = Path.Combine(Path.GetTempPath(), "cra-dataset-tests-" + Guid.NewGuid().ToString("N"));

    public DatasetPreparationTests() => Directory.CreateDirectory(directory);

    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    [InlineData("csv")]
    public async Task ReadersPreserveMappedPersianTextAndProvenance(string format)
    {
        const string content = "  مقررات ي و ی؛ می‌رود، پاسخ\nخط دوم با \"نقل قول\"  ";
        var input = Path.Combine(directory, "input." + format);
        var values = new { code = "rule-42", body = content, label = "مقررات", link = "https://example.org/rules/42" };
        var source = format switch
        {
            "json" => JsonSerializer.Serialize(new[] { values }),
            "jsonl" => JsonSerializer.Serialize(values) + "\n",
            _ => "code,body,label,link\r\nrule-42,\"" + content.Replace("\"", "\"\"", StringComparison.Ordinal) + "\",مقررات,https://example.org/rules/42\r\n"
        };
        await File.WriteAllTextAsync(input, source, new UTF8Encoding(true)).ConfigureAwait(true);

        var records = await ReadAsync(input, format, new FieldMapping("code", "body", "label", "link")).ConfigureAwait(true);

        var record = Assert.Single(records);
        Assert.Equal("rule-42", record.SourceId);
        Assert.Equal(content, record.Content);
        Assert.Equal("مقررات", record.Title);
        Assert.Equal("https://example.org/rules/42", record.Url);
    }

    [Fact]
    public async Task CsvHandlesQuotedHeadersEscapedQuotesAndFinalRowWithoutNewline()
    {
        var input = await WriteAsync("input.csv", "\"id\",\"text\",\"title\"\r\n\"a,b\",\"first\r\nsecond \"\"quote\"\"\",\"عنوان\"").ConfigureAwait(true);

        var record = Assert.Single(await ReadAsync(input, "csv", new FieldMapping("id", "text", "title")).ConfigureAwait(true));

        Assert.Equal("a,b", record.SourceId);
        Assert.Equal("first\r\nsecond \"quote\"", record.Content);
    }

    [Fact]
    public async Task JsonLinesCanEndWithoutTrailingNewline()
    {
        var input = await WriteAsync("input.jsonl", "{\"id\":\"a\",\"text\":\"first\"}\n{\"id\":\"b\",\"text\":\"second\"}").ConfigureAwait(true);

        var records = await ReadAsync(input).ConfigureAwait(true);

        Assert.Equal(TwoSourceIds, records.Select(record => record.SourceId));
    }

    [Fact]
    public async Task PreparationProducesBoundedUnchunkedBatchesAndVerifiedManifest()
    {
        const string content = "متن اصلی با نیم‌فاصله، ي و ی";
        var input = await WriteRowsAsync(
            new { id = "first", text = content, title = "عنوان", url = "https://example.org/first" },
            new { id = "second", text = "دوم", title = "دوم", url = "https://example.org/second" },
            new { id = "third", text = "سوم", title = "سوم", url = "https://example.org/third" }).ConfigureAwait(true);
        var reports = new List<PreparationProgress>();
        var options = Options(input) with { Fields = new FieldMapping("id", "text", "title", "url"), BatchSize = 2 };

        var manifest = await DatasetPreparer.PrepareAsync(options, new InlineProgress(reports.Add)).ConfigureAwait(true);

        Assert.Equal("prepared", manifest.Status);
        Assert.Equal(3, manifest.DocumentCount);
        Assert.Equal(BatchDocumentCounts, manifest.Batches.Select(batch => batch.DocumentCount));
        Assert.Equal(3, reports[^1].PreparedDocuments);
        Assert.Equal(2, reports[^1].PreparedBatches);
        using var savedManifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(options.OutputDirectory, "manifest.json")).ConfigureAwait(true));
        Assert.Equal("prepared", savedManifest.RootElement.GetProperty("status").GetString());
        Assert.Equal(Sha256(await File.ReadAllBytesAsync(input).ConfigureAwait(true)), savedManifest.RootElement.GetProperty("inputSha256").GetString(), ignoreCase: true);

        foreach (var batch in manifest.Batches)
        {
            var file = Path.Combine(options.OutputDirectory, batch.FileName);
            Assert.Equal(Sha256(await File.ReadAllBytesAsync(file).ConfigureAwait(true)), batch.Sha256, ignoreCase: true);
            Assert.Equal(batch.DocumentCount, (await File.ReadAllLinesAsync(file).ConfigureAwait(true)).Length);
        }

        using var first = JsonDocument.Parse((await File.ReadAllLinesAsync(Path.Combine(options.OutputDirectory, manifest.Batches[0].FileName)).ConfigureAwait(true))[0]);
        var document = first.RootElement;
        Assert.Equal(1, document.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("cra_dataset", document.GetProperty("sourceType").GetString());
        Assert.Equal("rules", document.GetProperty("datasetId").GetString());
        Assert.Equal("2026-12", document.GetProperty("revision").GetString());
        Assert.Equal("first", document.GetProperty("sourceId").GetString());
        Assert.Equal(content, document.GetProperty("content").GetString());
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes(content)), document.GetProperty("contentSha256").GetString(), ignoreCase: true);
        Assert.Equal("عنوان", document.GetProperty("title").GetString());
        Assert.Equal("https://example.org/first", document.GetProperty("url").GetString());
        Assert.Equal("cra_corpus", document.GetProperty("accessScope").GetString());
        Assert.Equal("corpus-review-42", document.GetProperty("scopeReference").GetString());
        Assert.False(document.TryGetProperty("embedding", out _));
        Assert.False(document.TryGetProperty("chunkIndex", out _));
    }

    [Fact]
    public async Task DocumentIdentityStaysStableAcrossRevisionsWhileContentHashChanges()
    {
        var oldInput = await WriteRowsAsync(new { id = "same-source", text = "نسخه قبلی" }).ConfigureAwait(true);
        var firstOptions = Options(oldInput);
        var firstManifest = await DatasetPreparer.PrepareAsync(firstOptions).ConfigureAwait(true);
        using var first = await FirstDocumentAsync(firstOptions.OutputDirectory, firstManifest).ConfigureAwait(true);
        var newInput = await WriteAsync("updated.jsonl", JsonSerializer.Serialize(new { id = "same-source", text = "نسخه جدید" })).ConfigureAwait(true);
        var newOptions = Options(newInput) with { OutputDirectory = Path.Combine(directory, "updated"), Revision = "2026-12-13" };

        var secondManifest = await DatasetPreparer.PrepareAsync(newOptions).ConfigureAwait(true);
        using var second = await FirstDocumentAsync(newOptions.OutputDirectory, secondManifest).ConfigureAwait(true);

        Assert.Equal(first.RootElement.GetProperty("documentId").GetString(), second.RootElement.GetProperty("documentId").GetString());
        Assert.NotEqual(first.RootElement.GetProperty("contentSha256").GetString(), second.RootElement.GetProperty("contentSha256").GetString());
        Assert.Equal("2026-12-13", second.RootElement.GetProperty("revision").GetString());
    }

    [Fact]
    public async Task DocumentIdentitySeparatesDatasetsWithTheSameSourceId()
    {
        var input = await WriteRowsAsync(new { id = "same-source", text = "متن" }).ConfigureAwait(true);
        var options = Options(input);
        var firstManifest = await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        using var first = await FirstDocumentAsync(options.OutputDirectory, firstManifest).ConfigureAwait(true);
        var otherOptions = options with { DatasetId = "other-rules", OutputDirectory = Path.Combine(directory, "other") };

        var secondManifest = await DatasetPreparer.PrepareAsync(otherOptions).ConfigureAwait(true);
        using var second = await FirstDocumentAsync(otherOptions.OutputDirectory, secondManifest).ConfigureAwait(true);

        Assert.NotEqual(first.RootElement.GetProperty("documentId").GetString(), second.RootElement.GetProperty("documentId").GetString());
    }

    [Fact]
    public async Task CompletedResumePreservesBatchBytesAndDoesNotDuplicateDocuments()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }, new { id = "second", text = "دوم" }).ConfigureAwait(true);
        var options = Options(input) with { BatchSize = 1 };
        var first = await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        var snapshots = new Dictionary<string, byte[]>();
        foreach (var batch in first.Batches)
            snapshots.Add(batch.FileName, await File.ReadAllBytesAsync(Path.Combine(options.OutputDirectory, batch.FileName)).ConfigureAwait(true));

        var resumed = await DatasetPreparer.PrepareAsync(options with { Resume = true }).ConfigureAwait(true);

        Assert.Equal(2, resumed.DocumentCount);
        Assert.Equal(2, resumed.Batches.Count);
        foreach (var batch in resumed.Batches)
            Assert.Equal(snapshots[batch.FileName], await File.ReadAllBytesAsync(Path.Combine(options.OutputDirectory, batch.FileName)).ConfigureAwait(true));
        Assert.Equal(2, Directory.GetFiles(options.OutputDirectory, "batch-*.jsonl").Length);
    }

    [Fact]
    public async Task ResumeRecoversBatchCommittedBeforeItsCheckpoint()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }, new { id = "second", text = "دوم" }).ConfigureAwait(true);
        var options = Options(input) with { BatchSize = 1 };
        var prepared = await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        var orphanPath = Path.Combine(options.OutputDirectory, prepared.Batches[1].FileName);
        var orphanBytes = await File.ReadAllBytesAsync(orphanPath).ConfigureAwait(true);
        var manifestPath = Path.Combine(options.OutputDirectory, "manifest.json");
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath).ConfigureAwait(true))!.AsObject();
        checkpoint["status"] = "preparing";
        checkpoint["documentCount"] = 1;
        checkpoint["batches"]!.AsArray().RemoveAt(1);
        await File.WriteAllTextAsync(manifestPath, checkpoint.ToJsonString()).ConfigureAwait(true);

        var resumed = await DatasetPreparer.PrepareAsync(options with { Resume = true }).ConfigureAwait(true);

        Assert.Equal("prepared", resumed.Status);
        Assert.Equal(2, resumed.DocumentCount);
        Assert.Equal(2, resumed.Batches.Count);
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(orphanPath).ConfigureAwait(true));
    }

    [Fact]
    public async Task ResumeRejectsUnrelatedFilesWithoutOverwritingThemOrTheCheckpoint()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var options = Options(input);
        await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        var manifestPath = Path.Combine(options.OutputDirectory, "manifest.json");
        var manifestBytes = await File.ReadAllBytesAsync(manifestPath).ConfigureAwait(true);
        var unrelated = Path.Combine(options.OutputDirectory, "operator-notes.txt");
        await File.WriteAllTextAsync(unrelated, "Preserve these notes.").ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(options with { Resume = true })).ConfigureAwait(true);

        Assert.Equal("Preserve these notes.", await File.ReadAllTextAsync(unrelated).ConfigureAwait(true));
        Assert.Equal(manifestBytes, await File.ReadAllBytesAsync(manifestPath).ConfigureAwait(true));
    }

    [Fact]
    public async Task ResumeRejectsCheckpointPathsOutsideTheOutputDirectory()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var options = Options(input);
        await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        var outside = await WriteAsync("outside.jsonl", "Do not alter this file.").ConfigureAwait(true);
        var manifestPath = Path.Combine(options.OutputDirectory, "manifest.json");
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath).ConfigureAwait(true))!.AsObject();
        checkpoint["batches"]![0]!["fileName"] = "../outside.jsonl";
        await File.WriteAllTextAsync(manifestPath, checkpoint.ToJsonString()).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(options with { Resume = true })).ConfigureAwait(true);

        Assert.Equal("Do not alter this file.", await File.ReadAllTextAsync(outside).ConfigureAwait(true));
    }

    [Fact]
    public async Task BatchByteBudgetFlushesBeforeTheRequestedDocumentCount()
    {
        var content = new string('م', 524_288);
        var input = await WriteRowsAsync(new { id = "first", text = content }, new { id = "second", text = content }, new { id = "third", text = content }).ConfigureAwait(true);
        var options = Options(input) with { BatchSize = 100 };

        var manifest = await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);

        Assert.Equal(3, manifest.DocumentCount);
        Assert.True(manifest.Batches.Count > 1);
        foreach (var batch in manifest.Batches)
            Assert.InRange(new FileInfo(Path.Combine(options.OutputDirectory, batch.FileName)).Length, 1, 8 * 1024 * 1024);
    }

    [Fact]
    public async Task CancellationAfterCommittedBatchCanResumeWithoutDuplicateDocuments()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }, new { id = "second", text = "دوم" }, new { id = "third", text = "سوم" }).ConfigureAwait(true);
        var options = Options(input) with { BatchSize = 1 };
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(value =>
        {
            if (value.PreparedDocuments == 1) cancellation.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DatasetPreparer.PrepareAsync(options, progress, cancellation.Token)).ConfigureAwait(true);
        using var interrupted = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(options.OutputDirectory, "manifest.json")).ConfigureAwait(true));
        Assert.Equal("preparing", interrupted.RootElement.GetProperty("status").GetString());

        var resumed = await DatasetPreparer.PrepareAsync(options with { Resume = true }).ConfigureAwait(true);

        Assert.Equal("prepared", resumed.Status);
        Assert.Equal(3, resumed.DocumentCount);
        Assert.Equal(3, resumed.Batches.Count);
        var sourceIds = new List<string>();
        foreach (var batch in resumed.Batches)
        {
            using var document = await FirstDocumentAsync(options.OutputDirectory, resumed with { Batches = [batch] }).ConfigureAwait(true);
            sourceIds.Add(document.RootElement.GetProperty("sourceId").GetString()!);
        }
        Assert.Equal(ThreeSourceIds, sourceIds);
    }

    [Fact]
    public async Task ResumeRejectsChangedInputAndLeavesCommittedBatchUntouched()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var options = Options(input);
        var manifest = await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        var batchFile = Path.Combine(options.OutputDirectory, manifest.Batches[0].FileName);
        var batch = await File.ReadAllBytesAsync(batchFile).ConfigureAwait(true);
        await File.AppendAllTextAsync(input, "\n" + JsonSerializer.Serialize(new { id = "second", text = "دوم" })).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(options with { Resume = true })).ConfigureAwait(true);

        Assert.Equal(batch, await File.ReadAllBytesAsync(batchFile).ConfigureAwait(true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ResumeRejectsChangedPreparationPolicy(int policy)
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول", alternate = "دیگر" }).ConfigureAwait(true);
        var options = Options(input);
        await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        var changed = policy switch
        {
            0 => options with { DatasetId = "other" },
            1 => options with { Revision = "other" },
            2 => options with { ScopeReference = "other-review" },
            3 => options with { BatchSize = 1 },
            _ => options with { Fields = new FieldMapping("id", "alternate") }
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(changed with { Resume = true })).ConfigureAwait(true);
    }

    [Fact]
    public async Task ResumeRejectsTamperedCommittedBatch()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var options = Options(input);
        var manifest = await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);
        var batch = Path.Combine(options.OutputDirectory, manifest.Batches[0].FileName);
        await File.AppendAllTextAsync(batch, "{\"content\":\"tampered\"}\n").ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(options with { Resume = true })).ConfigureAwait(true);
    }

    [Fact]
    public async Task DuplicateSourceIdsFailWithoutClaimingPreparedStatus()
    {
        var input = await WriteRowsAsync(new { id = "same", text = "متن محرمانه" }, new { id = "same", text = "متن دوم" }).ConfigureAwait(true);
        var options = Options(input) with { BatchSize = 1 };

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(options)).ConfigureAwait(true);

        Assert.DoesNotContain("متن محرمانه", error.Message, StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(options.OutputDirectory, "manifest.json")).ConfigureAwait(true));
        Assert.Equal("preparing", manifest.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ExistingOutputRequiresExplicitResume()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var options = Options(input);
        await DatasetPreparer.PrepareAsync(options).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(options)).ConfigureAwait(true);
    }

    [Fact]
    public async Task InputInsideOutputIsRejectedBeforeOutputMutation()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var original = await File.ReadAllBytesAsync(input).ConfigureAwait(true);
        var options = Options(input) with { OutputDirectory = directory };

        await Assert.ThrowsAnyAsync<ArgumentException>(() => DatasetPreparer.PrepareAsync(options)).ConfigureAwait(true);

        Assert.Equal(original, await File.ReadAllBytesAsync(input).ConfigureAwait(true));
        Assert.False(File.Exists(Path.Combine(directory, "manifest.json")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task InvalidOptionsAreRejectedBeforeCreatingOutput(int scenario)
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var options = Options(input);
        var invalid = scenario switch
        {
            0 => options with { DatasetId = "../rules" },
            1 => options with { DatasetId = "" },
            2 => options with { Revision = "" },
            3 => options with { Revision = "line\nfeed" },
            4 => options with { ScopeReference = "" },
            5 => options with { BatchSize = 0 },
            6 => options with { BatchSize = 1001 },
            _ => options with { Format = "parquet" }
        };

        await Assert.ThrowsAnyAsync<ArgumentException>(() => DatasetPreparer.PrepareAsync(invalid)).ConfigureAwait(true);

        Assert.False(Directory.Exists(options.OutputDirectory));
    }

    [Theory]
    [InlineData("json", "[]")]
    [InlineData("jsonl", "")]
    [InlineData("csv", "id,text\n")]
    public async Task EmptyDatasetsCannotBecomePrepared(string format, string source)
    {
        var input = await WriteAsync("input." + format, source).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => DatasetPreparer.PrepareAsync(Options(input) with { Format = format })).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task MalformedJsonRowsFailWithoutEchoingSensitiveText(int scenario)
    {
        const string sensitive = "sensitive-document-body";
        var row = scenario switch
        {
            0 => new { text = sensitive } as object,
            1 => new { id = "first" },
            2 => new { id = "first", text = "  " },
            3 => new { id = "", text = sensitive },
            4 => new { id = 42, text = sensitive },
            5 => new { id = "first", text = 42 },
            6 => new { id = "first", text = sensitive, url = "https://user:password@example.org/rule" },
            7 => new { id = "first", text = sensitive, url = "file:///etc/passwd" },
            8 => new { id = "first", text = sensitive, title = new string('x', 2049) },
            _ => new { id = "first\0second", text = sensitive }
        };
        var input = await WriteAsync("input.jsonl", JsonSerializer.Serialize(row)).ConfigureAwait(true);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(input, "jsonl", new FieldMapping("id", "text", "title", "url"))).ConfigureAwait(true);

        Assert.DoesNotContain(sensitive, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("password", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("jsonl")]
    [InlineData("json")]
    public async Task DuplicateJsonPropertiesAreRejected(string format)
    {
        const string row = "{\"id\":\"first\",\"text\":\"one\",\"text\":\"two\"}";
        var input = await WriteAsync("input." + format, format == "json" ? "[" + row + "]" : row).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(input, format)).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task InvalidJsonArrayStructureIsRejected(int scenario)
    {
        const string row = "{\"id\":\"first\",\"text\":\"متن\"}";
        var source = scenario switch
        {
            0 => row,
            1 => "[" + row + ",]",
            2 => "[" + row + "]" + row,
            3 => "[null]",
            4 => "[" + row,
            _ => "[" + row + row + "]"
        };
        var input = await WriteAsync("input.json", source).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(input, "json")).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task MalformedCsvIsRejected(int scenario)
    {
        var source = scenario switch
        {
            0 => "id,text,text\nfirst,one,two\n",
            1 => "id,text\nfirst,\"unterminated",
            2 => "id,text\nfirst,un\"quoted\n",
            3 => "id,text\nfirst,\"quoted\"unexpected\n",
            _ => "id,text\nfirst,one,extra\n"
        };
        var input = await WriteAsync("input.csv", source).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(input, "csv")).ConfigureAwait(true);
    }

    [Fact]
    public async Task CsvColumnBudgetAcceptsTheLimitAndRejectsOneExtraColumn()
    {
        var extraHeaders = Enumerable.Range(0, 4094).Select(index => "unused-" + index);
        var headers = "id,text," + string.Join(',', extraHeaders);
        var row = "first,متن," + new string(',', 4093);
        var input = await WriteAsync("limit.csv", headers + "\n" + row + "\n").ConfigureAwait(true);

        var record = Assert.Single(await ReadAsync(input, "csv").ConfigureAwait(true));

        Assert.Equal("first", record.SourceId);
        Assert.Equal("متن", record.Content);
        var oversized = await WriteAsync("over-limit.csv", headers + ",one-too-many\n" + row + ",\n").ConfigureAwait(true);
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(oversized, "csv")).ConfigureAwait(true);
    }

    [Fact]
    public async Task JsonFieldMappingIsCaseSensitive()
    {
        var input = await WriteAsync("input.jsonl", "{\"Id\":\"first\",\"Text\":\"متن\"}").ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(input)).ConfigureAwait(true);

        var record = Assert.Single(await ReadAsync(input, "jsonl", new FieldMapping("Id", "Text")).ConfigureAwait(true));
        Assert.Equal("متن", record.Content);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    [InlineData("csv")]
    public async Task InvalidUtf8CannotBecomeReplacementText(string format)
    {
        var input = Path.Combine(directory, "input." + format);
        var prefix = format switch
        {
            "json" => "[{\"id\":\"first\",\"text\":\"",
            "jsonl" => "{\"id\":\"first\",\"text\":\"",
            _ => "id,text\nfirst,"
        };
        var suffix = format switch { "json" => "\"}]", "jsonl" => "\"}", _ => "\n" };
        await File.WriteAllBytesAsync(input, [.. Encoding.UTF8.GetBytes(prefix), 0xff, .. Encoding.UTF8.GetBytes(suffix)]).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(input, format)).ConfigureAwait(true);
    }

    [Fact]
    public async Task ContentLimitCountsUtf8BytesAndRejectsOversizedPersianText()
    {
        var input = await WriteRowsAsync(new { id = "first", text = new string('م', 524_289) }).ConfigureAwait(true);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(input)).ConfigureAwait(true);
    }

    [Fact]
    public async Task AlreadyCancelledPreparationDoesNotCreateOutput()
    {
        var input = await WriteRowsAsync(new { id = "first", text = "اول" }).ConfigureAwait(true);
        var options = Options(input);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DatasetPreparer.PrepareAsync(options, cancellationToken: cancellation.Token)).ConfigureAwait(true);

        Assert.False(Directory.Exists(options.OutputDirectory));
    }

    [Fact]
    public async Task CliPreparesAndResumesWithFieldFlagsAndCountOnlyProgress()
    {
        const string text = "متن اصلی نباید در خروجی ترمینال نمایش داده شود";
        var input = await WriteAsync("input.csv", "code,body\nfirst," + text + "\n").ConfigureAwait(true);
        var output = Path.Combine(directory, "cli-prepared");
        string[] arguments = ["prepare", "--input", input, "--output", output, "--dataset", "rules", "--revision", "2026-12", "--scope-reference", "corpus-review-42", "--id-field", "code", "--text-field", "body", "--batch-size", "1"];

        var first = await RunCliAsync(arguments).ConfigureAwait(true);
        var resumed = await RunCliAsync([.. arguments, "--resume"]).ConfigureAwait(true);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, resumed.ExitCode);
        Assert.Contains("Prepared 1 documents in 1 batches. Indexing is pending.", first.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Prepared documents: 1; batches: 1.", first.StandardOutput, StringComparison.Ordinal);
        Assert.Empty(first.StandardError);
        Assert.Empty(resumed.StandardError);
        Assert.DoesNotContain(text, first.StandardOutput + first.StandardError + resumed.StandardOutput + resumed.StandardError, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(output, "batch-*.jsonl"));
    }

    [Fact]
    public async Task CliMalformedDataReturnsFailureWithoutDocumentOrPathDisclosure()
    {
        const string sensitive = "private-record-do-not-disclose";
        var input = await WriteAsync("private-source-name.jsonl", "{\"text\":\"" + sensitive + "\"}").ConfigureAwait(true);
        var output = Path.Combine(directory, "cli-failed");

        var result = await RunCliAsync(["prepare", "--input", input, "--output", output, "--dataset", "rules", "--revision", "2026-12", "--scope-reference", "corpus-review-42", "--id-field", "id", "--text-field", "text"]).ConfigureAwait(true);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Preparation failed.", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(sensitive, result.StandardOutput + result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(input, result.StandardOutput + result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliRejectsUnknownFlagsBeforePreparation()
    {
        var result = await RunCliAsync(["prepare", "--unknown", "value"]).ConfigureAwait(true);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Invalid arguments.", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(directory));
    }

    private PreparationOptions Options(string input) => new(input, Path.Combine(directory, "prepared"), "rules", "2026-12", "corpus-review-42", "jsonl", new FieldMapping("id", "text"));

    private async Task<string> WriteAsync(string fileName, string content)
    {
        var path = Path.Combine(directory, fileName);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false, true)).ConfigureAwait(true);
        return path;
    }

    private Task<string> WriteRowsAsync(params object[] rows) => WriteAsync("input.jsonl", string.Join('\n', rows.Select(row => JsonSerializer.Serialize(row))) + "\n");

    private static async Task<List<DatasetRecord>> ReadAsync(string path, string format = "jsonl", FieldMapping? fields = null)
    {
        var records = new List<DatasetRecord>();
        await foreach (var record in DatasetReader.ReadAsync(path, format, fields ?? new FieldMapping("id", "text")).ConfigureAwait(true)) records.Add(record);
        return records;
    }

    private static async Task<JsonDocument> FirstDocumentAsync(string output, PreparationManifest manifest) =>
        JsonDocument.Parse((await File.ReadAllLinesAsync(Path.Combine(output, manifest.Batches[0].FileName)).ConfigureAwait(true))[0]);

    private static string Sha256(byte[] value) => Convert.ToHexString(SHA256.HashData(value));

    private async Task<CliResult> RunCliAsync(string[] arguments)
    {
        var dotnetRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(DatasetPreparationTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add(typeof(DatasetPreparer).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(true);
            return new CliResult(process.ExitCode, await standardOutput.ConfigureAwait(true), await standardError.ConfigureAwait(true));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(true);
            }
        }
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private sealed class InlineProgress(Action<PreparationProgress> report) : IProgress<PreparationProgress>
    {
        public void Report(PreparationProgress value) => report(value);
    }

    private sealed record CliResult(int ExitCode, string StandardOutput, string StandardError);
}
