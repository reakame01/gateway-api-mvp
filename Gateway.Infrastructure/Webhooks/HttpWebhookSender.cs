using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Gateway.Application.Webhooks;

namespace Gateway.Infrastructure.Webhooks;

public sealed class HttpWebhookSender(HttpClient httpClient, WebhookSettings settings) : IWebhookSender
{
    public async Task<WebhookSendResult> SendAsync(WebhookSendRequest request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);

        using var message = new HttpRequestMessage(HttpMethod.Post, request.Url)
        {
            Content = new StringContent(request.RawBody, Encoding.UTF8, "application/json")
        };
        message.Headers.TryAddWithoutValidation("X-Event-Id", request.EventId);
        message.Headers.TryAddWithoutValidation("X-Timestamp", request.Timestamp);
        message.Headers.TryAddWithoutValidation("X-Signature", request.Signature);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await httpClient.SendAsync(message, timeout.Token);
            var status = (int)response.StatusCode;
            if (status is >= 200 and <= 299)
            {
                return new WebhookSendResult(true, status, null);
            }

            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (status == 409 && HasDuplicateCode(body))
            {
                // The merchant already stored this event id, so another retry would only reach the DLQ.
                return new WebhookSendResult(true, status, null);
            }

            return new WebhookSendResult(false, status, $"HTTP_{status}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookSendResult(false, null, "TIMEOUT");
        }
        catch (HttpRequestException)
        {
            return new WebhookSendResult(false, null, "NETWORK_ERROR");
        }
    }

    private static bool HasDuplicateCode(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("code", out var code)
                && code.GetString() == "DUPLICATE_EVENT_ID";
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
