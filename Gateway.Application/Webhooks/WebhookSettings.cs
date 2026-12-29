using Gateway.Domain;

namespace Gateway.Application.Webhooks;

public sealed record WebhookSettings(
    bool Enabled,
    TimeSpan Timeout,
    TimeSpan Retry10s,
    TimeSpan Retry1m,
    TimeSpan Retry5m,
    string ConsumerGroupId)
{
    public static readonly string[] ConsumeTopics =
    [
        OutboxTopics.WebhookSend,
        OutboxTopics.WebhookRetry10s,
        OutboxTopics.WebhookRetry1m,
        OutboxTopics.WebhookRetry5m
    ];

    public void Validate()
    {
        Require(Timeout > TimeSpan.Zero, "Webhook:Timeout must be positive.");
        Require(Retry10s > TimeSpan.Zero, "Webhook:RetryDelays:10s must be positive.");
        Require(Retry1m > TimeSpan.Zero, "Webhook:RetryDelays:1m must be positive.");
        Require(Retry5m > TimeSpan.Zero, "Webhook:RetryDelays:5m must be positive.");
        Require(!string.IsNullOrWhiteSpace(ConsumerGroupId), "Webhook:ConsumerGroupId is required.");
    }

    public string? NextTopic(string currentTopic)
    {
        return currentTopic switch
        {
            OutboxTopics.WebhookSend => OutboxTopics.WebhookRetry10s,
            OutboxTopics.WebhookRetry10s => OutboxTopics.WebhookRetry1m,
            OutboxTopics.WebhookRetry1m => OutboxTopics.WebhookRetry5m,
            OutboxTopics.WebhookRetry5m => OutboxTopics.WebhookDlq,
            _ => null
        };
    }

    public TimeSpan DelayFor(string topic)
    {
        return topic switch
        {
            OutboxTopics.WebhookRetry10s => Retry10s,
            OutboxTopics.WebhookRetry1m => Retry1m,
            OutboxTopics.WebhookRetry5m => Retry5m,
            _ => TimeSpan.Zero
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
