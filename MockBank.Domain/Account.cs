namespace MockBank.Domain;

public sealed class Account
{
    public Account()
    {
    }

    public required string AccountNo { get; init; }

    // Money is stored as satang so balances never go through floating point.
    public long Balance { get; set; }

    public required string Status { get; init; }

    public required string Behavior { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
