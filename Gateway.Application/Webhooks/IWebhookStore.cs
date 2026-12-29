using Gateway.Domain;

namespace Gateway.Application.Webhooks;

public sealed record WebhookDelivery(
    string EventId,
    string PaymentId,
    WebhookEventStatus Status,
    string Payload,
    string WebhookUrl,
    string WebhookSecret);

public sealed record WebhookAttemptRecord(int? HttpStatus, string? Error);

public interface IWebhookStore
{
    Task<WebhookDelivery?> GetDeliveryAsync(string eventId, CancellationToken cancellationToken);

    Task RecordAttemptAsync(
        string eventId,
        WebhookAttemptRecord attempt,
        bool delivered,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task MarkDeadLetteredAsync(string eventId, CancellationToken cancellationToken);

    Task<WebhookEventSnapshot?> FindOwnedAsync(
        string merchantId,
        string eventId,
        CancellationToken cancellationToken);

    Task<bool> TryResendAsync(string eventId, DateTimeOffset now, CancellationToken cancellationToken);
}
