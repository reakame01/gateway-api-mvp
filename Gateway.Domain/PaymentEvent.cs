namespace Gateway.Domain;

public sealed class PaymentEvent
{
    public PaymentEvent()
    {
    }

    public required string Id { get; init; }

    public required string PaymentId { get; init; }

    public PaymentStatus? FromStatus { get; init; }

    public required PaymentStatus ToStatus { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public static PaymentEvent Created(string id, string paymentId, DateTimeOffset createdAt)
    {
        return new PaymentEvent
        {
            Id = id,
            PaymentId = paymentId,
            FromStatus = null,
            ToStatus = PaymentStatus.CREATED,
            CreatedAt = createdAt
        };
    }

    public static PaymentEvent Transitioned(
        string id,
        string paymentId,
        PaymentStatus from,
        PaymentStatus to,
        DateTimeOffset createdAt)
    {
        return new PaymentEvent
        {
            Id = id,
            PaymentId = paymentId,
            FromStatus = from,
            ToStatus = to,
            CreatedAt = createdAt
        };
    }
}
