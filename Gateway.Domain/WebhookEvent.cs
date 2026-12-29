namespace Gateway.Domain;

public enum WebhookEventStatus
{
    PENDING,
    DELIVERED,
    DEAD_LETTERED
}

public static class WebhookEventTypes
{
    public const string PaymentSucceeded = "payment.succeeded";
    public const string PaymentFailed = "payment.failed";
    public const string PaymentExpired = "payment.expired";

    public static string? ForStatus(PaymentStatus status)
    {
        return status switch
        {
            PaymentStatus.SUCCEEDED => PaymentSucceeded,
            PaymentStatus.FAILED => PaymentFailed,
            PaymentStatus.EXPIRED => PaymentExpired,
            _ => null
        };
    }
}

public sealed class WebhookEvent
{
    public WebhookEvent()
    {
    }

    public required string Id { get; init; }

    public required string PaymentId { get; init; }

    public required string Type { get; init; }

    public required string Payload { get; init; }

    public WebhookEventStatus Status { get; private set; }

    public required DateTimeOffset CreatedAt { get; init; }

    public static WebhookEvent Create(
        string id,
        string paymentId,
        string type,
        string payload,
        DateTimeOffset createdAt)
    {
        return new WebhookEvent
        {
            Id = id,
            PaymentId = paymentId,
            Type = type,
            Payload = payload,
            Status = WebhookEventStatus.PENDING,
            CreatedAt = createdAt
        };
    }

    public void MarkDelivered()
    {
        Status = WebhookEventStatus.DELIVERED;
    }

    public void MarkDeadLettered()
    {
        Status = WebhookEventStatus.DEAD_LETTERED;
    }

    public void MarkPending()
    {
        Status = WebhookEventStatus.PENDING;
    }
}

public sealed class WebhookAttempt
{
    public WebhookAttempt()
    {
    }

    public required string Id { get; init; }

    public required string EventId { get; init; }

    public required int AttemptNo { get; init; }

    public int? HttpStatus { get; init; }

    public string? Error { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
