using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CRA.FileService.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace CRA.FileService.Infrastructure.Rag;

public sealed class ExternalRagOptions
{
    public const string SectionName = "File:Rag";
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = string.Empty;
    public string ServiceToken { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 10;

    public static bool IsValid(ExternalRagOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled) return true;
        return options.TimeoutSeconds is >= 1 and <= 30 &&
            !string.IsNullOrWhiteSpace(options.ServiceToken) && options.ServiceToken.Length <= 16_384 &&
            options.ServiceToken.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_') &&
            Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) &&
            string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) &&
            uri.AbsolutePath == "/";
    }
}

/// <summary>A 202 confirms durable acceptance only; File remains Extracted until its ingestion acknowledgment.</summary>
public sealed class ExternalRagDelivery(HttpClient http, IOptions<ExternalRagOptions> options) : IExternalRagDelivery
{
    private const int MaximumResponseBytes = 8_192;
    public bool Enabled => options.Value.Enabled;

    public async Task DeliverAsync(ExternalRagNotification notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var configured = options.Value;
        if (!configured.Enabled) throw new InvalidOperationException("External RAG HTTP delivery is disabled.");
        if (!ExternalRagOptions.IsValid(configured)) throw new InvalidOperationException("Invalid external RAG delivery configuration.");
        if (notification.MessageId == Guid.Empty || string.IsNullOrWhiteSpace(notification.Payload) ||
            Encoding.UTF8.GetByteCount(notification.Payload) > 16_384)
            throw new ArgumentException("A bounded, durable notification and delivery identity are required.", nameof(notification));
        var path = notification.Operation switch
        {
            ExternalRagOperation.Ingest => "api/rag/ingest",
            ExternalRagOperation.Delete => "api/rag/delete",
            _ => throw new ArgumentException("Unsupported RAG delivery operation.", nameof(notification))
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(configured.TimeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(configured.BaseUrl), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configured.ServiceToken);
        request.Headers.Add("Idempotency-Key", notification.MessageId.ToString("D"));
        request.Content = new StringContent(notification.Payload, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        // Never infer durable processing from 200/204 or follow a redirect carrying service credentials.
        if (response.StatusCode != HttpStatusCode.Accepted)
            throw new HttpRequestException("External RAG did not durably accept the notification.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("External RAG acknowledgment exceeded its response budget.");
        var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        await using var streamLifetime = stream.ConfigureAwait(false);
        var buffer = new byte[MaximumResponseBytes + 1];
        var received = 0;
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaximumResponseBytes + 1 - received)),
                deadline.Token).ConfigureAwait(false);
            if (count == 0) break;
            received += count;
            if (received > MaximumResponseBytes) throw new InvalidDataException("External RAG acknowledgment exceeded its response budget.");
        }
    }
}
