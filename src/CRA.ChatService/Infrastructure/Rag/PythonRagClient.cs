using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Domain.Entities;
using Microsoft.Extensions.Options;

namespace CRA.ChatService.Infrastructure.Rag;

public sealed class PythonRagOptions
{
    public string PythonExecutable { get; set; } = "/usr/bin/python3";
    public string RagRoot { get; set; } = "/home/mos/Desktop/rag";
    public string BridgePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "RagBridge", "rag_bridge.py");

    public static bool IsValid(PythonRagOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return !string.IsNullOrWhiteSpace(options.PythonExecutable) && !string.IsNullOrWhiteSpace(options.RagRoot) &&
            !string.IsNullOrWhiteSpace(options.BridgePath) && Path.IsPathFullyQualified(options.PythonExecutable) &&
            Path.IsPathFullyQualified(options.RagRoot) && Path.IsPathFullyQualified(options.BridgePath);
    }
}

public sealed class PythonRagProcessLimiter : IDisposable
{
    internal SemaphoreSlim Slots { get; } = new(2, 2);
    public void Dispose() => Slots.Dispose();
}

public sealed class PythonRagClient(IOptions<PythonRagOptions> options, PythonRagProcessLimiter limiter) : IRagClient
{
    private static readonly JsonSerializerOptions ProtocolJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 16
    };
    private static readonly string[] EnvironmentNames =
    [
        "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP",
        "LD_LIBRARY_PATH", "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE",
        "OPENAI_API_KEY", "OPENAI_API_BASE", "LANGSMITH_API_KEY", "LANGSMITH_PROJECT",
        "LANGSMITH_ENDPOINT", "LANGSMITH_WORKSPACE_ID", "LANGSMITH_TRACING"
    ];
    public bool SupportsAttachments => false;
    public bool UsesConversationState => true;
    public int MaxQuestionLength => 4_000;
    public RagPending? CompletionPending { get; private set; }

    public async IAsyncEnumerable<string> StreamAsync(RagRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CompletionPending = null;
        if (request.UserId == Guid.Empty || request.SessionId == Guid.Empty ||
            !Message.IsValidContent(request.Question) || request.Question.Length > MaxQuestionLength ||
            request.AttachedFileIds.Count > 0 || request.Messages.Count > 20 ||
            request.Messages.Any(message => message.Role is not ("user" or "assistant") || !Message.IsValidContent(message.Content)) ||
            request.Messages.Sum(message => (long)message.Content.Length) > Message.MaxContentLength)
            throw new InvalidDataException("The request is unsupported by the configured RAG corpus.");
        ValidatePending(request.Pending);
        var input = JsonSerializer.Serialize(new { question = request.Question, messages = request.Messages, pending = request.Pending }, ProtocolJson);
        if (Encoding.UTF8.GetByteCount(input) > 262_144) throw new InvalidDataException("The RAG request exceeds its budget.");
        if (!await limiter.Slots.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new IOException("RAG generation capacity is unavailable.");
        try
        {
            using var process = Start(false);
            var errors = DrainErrorsAsync(process.StandardError, cancellationToken);
            try
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
                process.StandardInput.Close();
                var completed = false;
                RagPending? pending = null;
                var total = 0;
                var frames = 0;
                var answer = new StringBuilder();
                await foreach (var line in ReadLinesAsync(process.StandardOutput, cancellationToken).ConfigureAwait(false))
                {
                    if (++frames > 16_384 || completed) throw new InvalidDataException("The RAG bridge returned invalid completion.");
                    using var document = ParseFrame(line);
                    var frame = document.RootElement;
                    if (frame.ValueKind != JsonValueKind.Object || frame.TryGetProperty("error", out _))
                        throw new InvalidDataException("The RAG bridge could not complete the response.");
                    if (frame.TryGetProperty("token", out var token))
                    {
                        if (frame.EnumerateObject().Count() != 1 || token.ValueKind != JsonValueKind.String)
                            throw new InvalidDataException("The RAG bridge returned an invalid token.");
                        var value = ReadString(token);
                        total += value.Length;
                        if (total > Message.MaxContentLength || value.Contains('\0', StringComparison.Ordinal))
                            throw new InvalidDataException("The RAG output exceeds its budget.");
                        answer.Append(value);
                        yield return value;
                    }
                    else
                    {
                        if (frame.EnumerateObject().Count() != 2 || !frame.TryGetProperty("done", out var done) ||
                            done.ValueKind != JsonValueKind.True || !frame.TryGetProperty("pending", out var state))
                            throw new InvalidDataException("The RAG bridge returned invalid completion.");
                        pending = ReadPending(state);
                        completed = true;
                    }
                }
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                if (process.ExitCode != 0 || !completed || !Message.IsValidContent(answer.ToString()))
                    throw new InvalidDataException("The RAG bridge ended before successful completion.");
                if (pending is not null && pending.ClarificationQuestion != answer.ToString())
                    throw new InvalidDataException("The RAG clarification did not match its saved state.");
                CompletionPending = pending;
            }
            finally
            {
                await StopAsync(process, errors).ConfigureAwait(false);
            }
        }
        finally
        {
            limiter.Slots.Release();
        }
    }

    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var process = Start(true);
            var errors = DrainErrorsAsync(process.StandardError, deadline.Token);
            try
            {
                process.StandardInput.Close();
                var frames = new List<string>();
                await foreach (var line in ReadLinesAsync(process.StandardOutput, deadline.Token).ConfigureAwait(false))
                {
                    if (frames.Count > 0) return false;
                    frames.Add(line);
                }
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                if (process.ExitCode != 0 || frames.Count != 1) return false;
                using var frame = ParseFrame(frames[0]);
                return frame.RootElement.ValueKind == JsonValueKind.Object && frame.RootElement.EnumerateObject().Count() == 1 &&
                    frame.RootElement.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True;
            }
            finally
            {
                await StopAsync(process, errors).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    private Process Start(bool check)
    {
        var configured = options.Value;
        if (!PythonRagOptions.IsValid(configured) || !File.Exists(configured.PythonExecutable) ||
            !Directory.Exists(configured.RagRoot) || !File.Exists(configured.BridgePath))
            throw new IOException("The Python RAG runtime is not configured.");
        var start = new ProcessStartInfo
        {
            FileName = configured.PythonExecutable,
            WorkingDirectory = configured.RagRoot,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false, true),
            StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(configured.BridgePath);
        start.ArgumentList.Add("--rag-root");
        start.ArgumentList.Add(configured.RagRoot);
        if (check) start.ArgumentList.Add("--check");
        start.Environment.Clear();
        foreach (var name in EnvironmentNames)
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        start.Environment["PYTHONUTF8"] = "1";
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        try { return Process.Start(start) ?? throw new IOException("The Python RAG process could not be started."); }
        catch (Win32Exception) { throw new IOException("The Python RAG process could not be started."); }
    }

    private static JsonDocument ParseFrame(string value)
    {
        try { return JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { throw new InvalidDataException("The RAG bridge returned invalid JSON."); }
    }

    private static string ReadString(JsonElement value)
    {
        try { return value.GetString() ?? string.Empty; }
        catch (InvalidOperationException) { throw new InvalidDataException("The RAG bridge returned invalid text."); }
    }

    private static RagPending? ReadPending(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        try
        {
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 3 ||
                !value.TryGetProperty("userQuery", out _) || !value.TryGetProperty("clarificationHistory", out _) ||
                !value.TryGetProperty("clarificationQuestion", out _))
                throw new InvalidDataException("The RAG bridge returned invalid conversation state.");
            var pending = value.Deserialize<RagPending>(ProtocolJson);
            ValidatePending(pending);
            return pending ?? throw new InvalidDataException("The RAG bridge returned invalid conversation state.");
        }
        catch (JsonException) { throw new InvalidDataException("The RAG bridge returned invalid conversation state."); }
    }

    private static void ValidatePending(RagPending? pending)
    {
        if (pending is null) return;
        if (!Message.IsValidContent(pending.UserQuery) || pending.UserQuery.Length > 4_000 ||
            !Message.IsValidContent(pending.ClarificationQuestion) || pending.ClarificationQuestion.Length > 4_000 ||
            pending.ClarificationHistory is null || pending.ClarificationHistory.Count > 3 ||
            pending.ClarificationHistory.Any(pair => pair is null || !Message.IsValidContent(pair.Question) || pair.Question.Length > 4_000 ||
                !Message.IsValidContent(pair.Answer) || pair.Answer.Length > 4_000) ||
            JsonSerializer.Serialize(pending, ProtocolJson).Length > 6_000)
            throw new InvalidDataException("The RAG conversation state exceeds its budget.");
    }

    private static async IAsyncEnumerable<string> ReadLinesAsync(StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[2_048];
        var line = new StringBuilder();
        while (true)
        {
            int count;
            try { count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false); }
            catch (DecoderFallbackException) { throw new InvalidDataException("The RAG bridge returned invalid UTF-8."); }
            if (count == 0) break;
            for (var index = 0; index < count; index++)
            {
                var character = buffer[index];
                if (character == '\n')
                {
                    yield return line.ToString();
                    line.Clear();
                }
                else
                {
                    line.Append(character);
                    if (line.Length > 16_384) throw new InvalidDataException("The RAG bridge line exceeds its budget.");
                }
            }
        }
        if (line.Length > 0) throw new InvalidDataException("The RAG bridge returned an incomplete frame.");
    }

    private static async Task DrainErrorsAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4_096];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) != 0) { }
    }

    private static async Task StopAsync(Process process, Task errors)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        try { await errors.ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException) { }
    }
}
