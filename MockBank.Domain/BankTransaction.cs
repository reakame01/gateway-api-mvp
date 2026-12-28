namespace MockBank.Domain;

public sealed class BankTransaction
{
    public BankTransaction()
    {
    }

    public required string Id { get; init; }

    public required string GatewayReference { get; init; }

    public required string AccountNo { get; init; }

    // Money is stored as satang so totals never go through floating point.
    public required long Amount { get; init; }

    public required string Status { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
