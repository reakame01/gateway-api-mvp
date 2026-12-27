namespace Gateway.Domain;

public sealed class IdempotencyKey
{
    public IdempotencyKey()
    {
    }

    public required string MerchantId { get; init; }

    public required string Key { get; init; }

    public required string RequestHash { get; init; }

    public required int ResponseStatus { get; init; }

    public required string ResponseBody { get; init; }

    public required string PaymentSessionId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
