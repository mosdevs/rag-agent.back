using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CRA.FileService.Infrastructure.Extraction;

/// <summary>Private child-process entry point; never exposed as an HTTP operation.</summary>
public static class FileExtractionProcess
{
    internal const int StorageFailure = 3;
    internal const int TimeoutFailure = 4;

    public static async Task<int> RunAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length != 4 || args[0] != "--extract-file") return 2;
        try
        {
            var options = JsonSerializer.Deserialize<DocumentExtractionOptions>(Convert.FromBase64String(args[3]))
                ?? throw new InvalidDataException();
            // The parent still owns a writable, delete-on-close handle. Windows requires
            // this reader to share both rights for the lifetime of that handle.
            var content = new FileStream(args[1], FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);
            await using var contentScope = content.ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds));
            var result = await new DocumentTextExtractor(Options.Create(options)).ExtractAsync(content, args[2], timeout.Token).ConfigureAwait(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            await Console.Out.WriteAsync(result.Content.AsMemory(), timeout.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) { return TimeoutFailure; }
        catch (Exception exception) when (exception is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            return StorageFailure;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Parser diagnostics can contain private source text and paths. Return only a failure exit code.
            return 1;
        }
    }
}
