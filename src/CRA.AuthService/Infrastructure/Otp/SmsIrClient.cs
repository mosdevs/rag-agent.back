using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CRA.AuthService.Infrastructure.Otp;

public sealed class SmsOptions
{
    public const string SectionName = "Auth:Sms";
    public string ApiKey { get; set; } = string.Empty;
    public int TemplateId { get; set; }
    public string BaseUrl { get; set; } = "https://api.sms.ir";
    public string CodeParameterName { get; set; } = "CODE";
}

public sealed class SmsIrClient(HttpClient httpClient, IOptions<SmsOptions> options)
{
    public async Task<bool> SendAsync(string normalizedPhone, string code, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(normalizedPhone);
        ArgumentException.ThrowIfNullOrEmpty(code);
        var settings = options.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(settings.BaseUrl), "/v1/send/verify"));
        request.Headers.Add("x-api-key", settings.ApiKey);
        request.Content = JsonContent.Create(new
        {
            mobile = "0" + normalizedPhone[3..],
            templateId = settings.TemplateId,
            parameters = new[] { new { name = settings.CodeParameterName, value = code } }
        });

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        // SMS sends are not retried: a timeout does not prove that the provider did not send the SMS.
        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 16 * 1024)
            {
                return false;
            }

            var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using var bodyScope = body.ConfigureAwait(false);
            var buffer = new byte[16 * 1024 + 1];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await body.ReadAsync(buffer.AsMemory(length), deadline.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
            }

            if (length > 16 * 1024)
            {
                return false;
            }

            using var json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 16 });
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var value) && value == 1;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
