using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRA.FileService.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace CRA.FileService.Infrastructure.Extraction;

/// <summary>Enforces a process boundary around parsers that cannot cooperatively cancel hostile input.</summary>
public sealed class IsolatedTextExtractor(IOptions<DocumentExtractionOptions> options) : ITextExtractor
{
    private readonly DocumentExtractionOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    public Task ValidateAsync(Stream content, string originalName, string mimeType, CancellationToken cancellationToken) =>
        new DocumentTextExtractor(Options.Create(_options)).ValidateAsync(content, originalName, mimeType, cancellationToken);

    public async Task<ExtractedText> ExtractAsync(Stream content, string mimeType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (string.IsNullOrWhiteSpace(_options.WorkerAssemblyPath) || !File.Exists(_options.WorkerAssemblyPath))
            throw new InvalidOperationException("The isolated extraction worker is not configured.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        var path = Path.Combine(Path.GetTempPath(), "cra-worker-" + Guid.NewGuid().ToString("N"));
        var settings = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read,
            BufferSize = 65536,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var disk = new FileStream(path, settings);
        await using var diskScope = disk.ConfigureAwait(false);
        var buffer = new byte[65536];
        long total = 0;
        int count;
        while ((count = await content.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > 50L * 1024 * 1024) throw new FileContentException("File exceeds the maximum allowed size.");
            await disk.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
        }
        await disk.FlushAsync(timeout.Token).ConfigureAwait(false);
        var start = new ProcessStartInfo
        {
            FileName = DotnetHost(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        start.ArgumentList.Add(_options.WorkerAssemblyPath);
        start.ArgumentList.Add("--extract-file");
        start.ArgumentList.Add(path);
        start.ArgumentList.Add(mimeType);
        start.ArgumentList.Add(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(_options)));
        // The parser process needs no service/database credentials. Limit managed heap in addition to working set monitoring.
        start.Environment.Clear();
        // On Windows the fallback temp directory can be the non-writable Windows directory.
        foreach (var name in new[] { "DOTNET_ROOT", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) start.Environment[name] = value;
        start.Environment["DOTNET_GCHeapHardLimit"] = (_options.MaxWorkerMemoryBytes / 2).ToString("X", CultureInfo.InvariantCulture);
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start document extraction.");
        var output = ReadOutputAsync(process.StandardOutput, timeout.Token);
        var errors = DrainErrorsAsync(process.StandardError, timeout.Token);
        try
        {
            while (!process.HasExited)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (output.IsFaulted) await output.ConfigureAwait(false);
                try
                {
                    process.Refresh();
                    if (process.WorkingSet64 > _options.MaxWorkerMemoryBytes)
                        throw new FileContentException("The document exceeds the parser memory limit.");
                }
                catch (Exception exception) when ((exception is System.ComponentModel.Win32Exception or InvalidOperationException) && process.HasExited)
                {
                    // The process can exit between HasExited and querying its native memory counters.
                    break;
                }
                await Task.Delay(50, timeout.Token).ConfigureAwait(false);
            }
            var text = await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode == FileExtractionProcess.StorageFailure)
                throw new IOException("The extraction worker could not access its temporary storage.");
            if (process.ExitCode == FileExtractionProcess.TimeoutFailure)
                throw new TimeoutException("The extraction worker exceeded its deadline.");
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(text))
                throw new FileContentException("The document could not be safely extracted.");
            return new ExtractedText(text, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant());
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { /* Exit raced with cancellation. */ }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await output.ConfigureAwait(false); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or FileContentException) { }
            try { await errors.ConfigureAwait(false); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException) { }
        }
    }

    private async Task<string> ReadOutputAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (result.Length + (long)read > _options.MaxCharacters)
                throw new FileContentException("The document exceeds the extracted text limit.");
            result.Append(buffer, 0, read);
        }
        return result.ToString();
    }

    private static async Task DrainErrorsAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) != 0) { }
    }

    private static string DotnetHost()
    {
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(root))
        {
            var candidate = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return candidate;
        }
        var processPath = Environment.ProcessPath;
        if (processPath is not null && Path.GetFileNameWithoutExtension(processPath) == "dotnet") return processPath;
        var runtimeRoot = Directory.GetParent(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory())?.Parent?.Parent?.FullName;
        if (runtimeRoot is not null)
        {
            var candidate = Path.Combine(runtimeRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return candidate;
        }
        return "dotnet";
    }
}
