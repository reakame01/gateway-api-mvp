using System.Text.Json;
using Gateway.Domain;

namespace Gateway.Application.Webhooks;

public sealed record WebhookResendResult(int StatusCode, string? Code, string? Body);

public sealed record WebhookEventSnapshot(string Id, string PaymentId, string Type, WebhookEventStatus Status);

public sealed class WebhookResendService(IWebhookStore store, TimeProvider clock)
{
    public async Task<WebhookResendResult> ResendAsync(
        string merchantId,
        string eventId,
        CancellationToken cancellationToken)
    {
        var webhookEvent = await store.FindOwnedAsync(merchantId, eventId, cancellationToken);
        if (webhookEvent is null)
        {
            return new WebhookResendResult(404, "WEBHOOK_EVENT_NOT_FOUND", null);
        }

        var now = clock.GetUtcNow();
        if (!await store.TryResendAsync(eventId, now, cancellationToken))
        {
            return new WebhookResendResult(409, "WEBHOOK_EVENT_IN_PROGRESS", null);
        }

        var body = JsonSerializer.Serialize(
            new
            {
                id = webhookEvent.Id,
                paymentId = webhookEvent.PaymentId,
                type = webhookEvent.Type,
                status = "PENDING"
            },
            JsonSerializerOptions.Web);
        return new WebhookResendResult(202, null, body);
    }
}
