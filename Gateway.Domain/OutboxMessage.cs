namespace Gateway.Domain;

public sealed class OutboxMessage
{
    public OutboxMessage()
    {
    }

    public required string Id { get; init; }

    public required string Topic { get; init; }

    public required string MessageKey { get; init; }

    public required string Payload { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? PublishedAt { get; private set; }

    public void MarkPublished(DateTimeOffset publishedAt)
    {
        PublishedAt = publishedAt;
    }
}

public static class OutboxTopics
{
    public const string PaymentRequested = "payment.requested";
    public const string WebhookSend = "webhook.send";
    public const string WebhookRetry10s = "webhook.retry.10s";
    public const string WebhookRetry1m = "webhook.retry.1m";
    public const string WebhookRetry5m = "webhook.retry.5m";
    public const string WebhookDlq = "webhook.dlq";
}
