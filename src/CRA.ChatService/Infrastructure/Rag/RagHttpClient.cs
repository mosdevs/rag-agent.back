using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CRA.ChatService.Application.Interfaces;
using CRA.ChatService.Domain.Entities;
using CRA.Shared.Observability.Metrics;
using CRA.Shared.Observability.Tracing;

namespace CRA.ChatService.Infrastructure.Rag;

public sealed class RagHttpClient(HttpClient http, ICallerContext caller) : IRagClient
{
    public async IAsyncEnumerable<string> StreamAsync(RagRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(caller.AccessToken)) throw new InvalidOperationException("Trusted caller credential is required.");
        using var activity = TracingConfiguration.StartRagPipelineActivity("rag.remote.ask");
        var started = Stopwatch.GetTimestamp();
        var completed = false;
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "api/rag/ask");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.AccessToken);
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            // RAG must authorize attachment IDs using this JWT, rather than trusting a body UserId.
            message.Content = JsonContent.Create(new
            {
                question = request.Question,
                sessionId = request.SessionId,
                attachedFileIds = request.AttachedFileIds
            });
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                throw new InvalidDataException("RAG must return an event stream.");
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var streamScope = stream.ConfigureAwait(false);
            // SSE is UTF-8. Replacement decoding would silently change a generated answer before persistence.
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var data = new StringBuilder();
            var total = 0;
            var frames = 0;
            await foreach (var line in ReadLinesAsync(reader, cancellationToken).ConfigureAwait(false))
            {
                if (++frames > 100_000) throw new InvalidDataException("RAG stream exceeded its frame budget.");
                if (line.Length == 0)
                {
                    if (data.Length == 0) continue;
                    var payload = data.ToString();
                    data.Clear();
                    if (payload == "[DONE]") { completed = true; yield break; }
                    var value = ReadToken(payload);
                    total += value.Length;
                    if (total > Message.MaxContentLength) throw new InvalidDataException("RAG output exceeded its budget.");
                    yield return value;
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart(' '));
                    if (data.Length > 16_384) throw new InvalidDataException("RAG event exceeded its budget.");
                }
                else if (line.StartsWith("event:", StringComparison.Ordinal) && line.AsSpan(6).TrimStart(' ').SequenceEqual("error"))
                    throw new InvalidDataException("RAG reported an error.");
            }
            // A socket close without completion cannot turn a partial answer into a committed message.
            throw new InvalidDataException("RAG stream ended before completion.");
        }
        finally
        {
            // Includes response-body consumption. Stopping before DONE cannot count
            // as success even when the upstream returned HTTP 200.
            var outcome = completed ? "completed" : cancellationToken.IsCancellationRequested ? "cancelled" : "incomplete";
            var tags = new TagList { { "outcome", outcome } };
            CustomMetrics.RagPipelineDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
            CustomMetrics.RagRequestsTotal.Add(1, tags);
            activity?.SetTag("outcome", outcome);
            if (completed) activity?.SetStatus(ActivityStatusCode.Ok);
            else if (outcome == "incomplete") activity?.SetStatus(ActivityStatusCode.Error);
        }
    }

    private static string ReadToken(string payload)
    {
        try
        {
            using var json = JsonDocument.Parse(payload);
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.TryGetProperty("error", out _) ||
                !json.RootElement.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid RAG event.");
            return token.GetString() ?? string.Empty;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid RAG event.", exception);
        }
    }

    private static async IAsyncEnumerable<string> ReadLinesAsync(StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[2048];
        var line = new StringBuilder();
        var pendingCr = false;
        var beginning = true;
        while (true)
        {
            int count;
            try { count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false); }
            catch (DecoderFallbackException) { throw new InvalidDataException("RAG returned invalid UTF-8."); }
            if (count == 0) break;
            for (var i = 0; i < count; i++)
            {
                var character = buffer[i];
                if (beginning)
                {
                    beginning = false;
                    if (character == '\uFEFF') continue;
                }
                if (pendingCr && character == '\n') { pendingCr = false; continue; }
                pendingCr = false;
                if (character is '\n' or '\r')
                {
                    yield return line.ToString();
                    line.Clear();
                    pendingCr = character == '\r';
                }
                else
                {
                    line.Append(character);
                    if (line.Length > 16_384) throw new InvalidDataException("RAG line exceeded its budget.");
                }
            }
        }
        if (line.Length > 0) yield return line.ToString();
    }
}

public sealed class RagClientOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public static bool IsValid(RagClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            && uri.AbsolutePath == "/";
    }
}
