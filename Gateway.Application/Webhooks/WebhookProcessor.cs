using Gateway.Domain;

namespace Gateway.Application.Webhooks;

public enum WebhookProcessOutcome
{
    Skipped,
    Delivered,
    Failed,
    Invalid
}

public sealed record WebhookProcessResult(
    WebhookProcessOutcome Outcome,
    string? EventId,
    string? LastError,
    string? NextTopic,
    DateTimeOffset? NotBefore,
    DateTimeOffset? FailedAt);

public sealed class WebhookProcessor(
    IWebhookStore store,
    IWebhookSender sender,
    WebhookSettings settings,
    TimeProvider clock)
{
    public async Task<WebhookProcessResult> ProcessAsync(
        string? payload,
        string currentTopic,
        CancellationToken cancellationToken)
    {
        var message = WebhookSendMessage.TryParse(payload);
        if (message is null)
        {
            return new WebhookProcessResult(WebhookProcessOutcome.Invalid, null, null, null, null, null);
        }

        var delivery = await store.GetDeliveryAsync(message.EventId, cancellationToken);
        if (delivery is null)
        {
            return new WebhookProcessResult(WebhookProcessOutcome.Invalid, message.EventId, null, null, null, null);
        }

        // A finished event must not be posted again when Kafka redelivers the command.
        if (delivery.Status != WebhookEventStatus.PENDING)
        {
            return new WebhookProcessResult(WebhookProcessOutcome.Skipped, delivery.EventId, null, null, null, null);
        }

        var now = clock.GetUtcNow();
        var timestamp = now.ToUnixTimeSeconds().ToString();
        var signature = WebhookSignature.Compute(delivery.WebhookSecret, timestamp, delivery.Payload);
        var send = await sender.SendAsync(
            new WebhookSendRequest(delivery.WebhookUrl, delivery.EventId, timestamp, signature, delivery.Payload),
            cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        // The merchant already received this attempt, so retry only the DB write.
        await RecordAttemptAsync(
            delivery.EventId,
            new WebhookAttemptRecord(send.HttpStatus, send.Error),
            send.Delivered,
            cancellationToken);

        if (send.Delivered)
        {
            return new WebhookProcessResult(WebhookProcessOutcome.Delivered, delivery.EventId, null, null, null, null);
        }

        var nextTopic = settings.NextTopic(currentTopic);
        var failedAt = clock.GetUtcNow();
        DateTimeOffset? notBefore = nextTopic is null || nextTopic == OutboxTopics.WebhookDlq
            ? null
            : failedAt + settings.DelayFor(nextTopic);

        return new WebhookProcessResult(
            WebhookProcessOutcome.Failed,
            delivery.EventId,
            send.Error ?? (send.HttpStatus is int status ? $"HTTP_{status}" : "NETWORK_ERROR"),
            nextTopic,
            notBefore,
            failedAt);
    }

    private async Task RecordAttemptAsync(
        string eventId,
        WebhookAttemptRecord attempt,
        bool delivered,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await store.RecordAttemptAsync(eventId, attempt, delivered, clock.GetUtcNow(), cancellationToken);
                return;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
        }
    }
}
