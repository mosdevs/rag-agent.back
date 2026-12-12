using System.Globalization;

namespace CRA.RagService.DatasetPreparation;

internal static class Program
{
    private const string HELP = """
        Prepare unchunked CRA corpus documents for the external Python RAG owner.
        Usage: prepare --input <file> --output <new-directory> --dataset <id>
          --revision <revision> --scope-reference <access-policy-reference>
          --id-field <field> --text-field <field> [--title-field <field>]
          [--url-field <field>] [--format json|jsonl|csv] [--batch-size 1..1000] [--resume]

        Input must be UTF-8. JSON is an array; JSONL is one object per line.
        Field names are exact top-level names. Format defaults to the file extension.
        Output contains original text; protect it like the source dataset.
        Preparation does not index or publish data, or grant corpus access.
        """;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args is ["--help"] or ["prepare", "--help"])
        {
            Console.WriteLine(HELP);
            return args.Length == 0 ? 2 : 0;
        }
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        try
        {
            var options = Parse(args);
            var manifest = await DatasetPreparer.PrepareAsync(options, new ConsoleProgress(), cancellation.Token).ConfigureAwait(false);
            Console.WriteLine(FormattableString.Invariant($"Prepared {manifest.DocumentCount} documents in {manifest.Batches.Count} batches. Indexing is pending."));
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Preparation cancelled. Resume with the same input and settings.");
            return 130;
        }
        catch (ArgumentException)
        {
            Console.Error.WriteLine("Invalid arguments. Run --help for required settings and limits.");
            return 2;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Parser exceptions and filesystem messages can contain data or private paths.
            Console.Error.WriteLine("Preparation failed. Check the input, output permissions, limits and checkpoint integrity. No indexing was performed.");
            return 1;
        }
    }

    private static PreparationOptions Parse(string[] args)
    {
        if (args[0] != "prepare") throw new ArgumentException("Expected prepare command.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var resume = false;
        string[] names = ["--input", "--output", "--dataset", "--revision", "--scope-reference", "--id-field", "--text-field", "--title-field", "--url-field", "--format", "--batch-size"];
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--resume")
            {
                if (resume) throw new ArgumentException("Duplicate flag.");
                resume = true;
            }
            else
            {
                var name = args[i];
                if (!names.Contains(name, StringComparer.Ordinal) || i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !values.TryAdd(name, args[++i])) throw new ArgumentException("Invalid flag.");
            }
        }
        string Required(string name) => values.TryGetValue(name, out var value) ? value : throw new ArgumentException("Missing flag.");
        var input = Required("--input");
        var size = values.TryGetValue("--batch-size", out var count)
            ? int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new ArgumentException("Invalid batch size.")
            : 100;
        return new PreparationOptions(input, Required("--output"), Required("--dataset"), Required("--revision"),
            Required("--scope-reference"), values.GetValueOrDefault("--format") ?? Path.GetExtension(input).TrimStart('.').ToLowerInvariant(),
            new FieldMapping(Required("--id-field"), Required("--text-field"), values.GetValueOrDefault("--title-field"), values.GetValueOrDefault("--url-field")), size, resume);
    }

    private sealed class ConsoleProgress : IProgress<PreparationProgress>
    {
        public void Report(PreparationProgress value) => Console.WriteLine(FormattableString.Invariant(
            $"Prepared documents: {value.PreparedDocuments}; batches: {value.PreparedBatches}."));
    }
}
