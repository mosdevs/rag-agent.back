using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CRA.ChatService.Application.Interfaces;

namespace CRA.ChatService.Infrastructure.Rag;

/// <summary>Reads the caller's scanned extractions from File. No caller-supplied owner or URL is accepted.</summary>
public sealed class FileAttachmentReader(HttpClient http, ICallerContext caller)
{
    public async Task<IReadOnlyList<RagAttachment>> ReadAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (string.IsNullOrWhiteSpace(caller.AccessToken) || ids.Count is < 1 or > 20 ||
            ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new InvalidDataException("Invalid attachment scope.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var remaining = RagAttachment.MaxTotalCharacters;
        var files = new List<RagAttachment>(ids.Count);
        var buffer = new char[8192];
        foreach (var id in ids)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"api/files/internal/{id:D}/attachment");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.AccessToken);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var headers = response.Content.Headers;
            var name = headers.ContentDisposition?.FileNameStar;
            if (response.StatusCode != HttpStatusCode.OK || headers.ContentType?.MediaType != "text/plain" ||
                string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl) ||
                name.Contains('/') || name.Contains('\\') ||
                headers.ContentLength > 3L * remaining)
                throw new InvalidDataException("Attachment unavailable.");

            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var lifetime = stream.ConfigureAwait(false);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, leaveOpen: true);
            var content = new StringBuilder();
            try
            {
                int read;
                while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    remaining -= read;
                    if (remaining < 0 || buffer.AsSpan(0, read).Contains('\0'))
                        throw new InvalidDataException("Attachment exceeds the input budget or is invalid.");
                    content.Append(buffer, 0, read);
                }
            }
            catch (DecoderFallbackException) { throw new InvalidDataException("Invalid attachment encoding."); }
            var text = content.ToString();
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Empty attachment.");
            files.Add(new RagAttachment(id, name, text));
        }
        return files;
    }
}
