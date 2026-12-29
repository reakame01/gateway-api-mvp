namespace Gateway.Domain;

public enum LedgerDirection
{
    DEBIT,
    CREDIT
}

public static class LedgerAccounts
{
    public const string BankClearing = "bank_clearing";
    public const string MerchantPayable = "merchant_payable";
}

public sealed class LedgerEntry
{
    public LedgerEntry()
    {
    }

    public required string Id { get; init; }

    public required string PaymentId { get; init; }

    public required string Account { get; init; }

    public required LedgerDirection Direction { get; init; }

    // Money is stored as satang so totals never go through floating point.
    public required long Amount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public static (LedgerEntry Debit, LedgerEntry Credit) CreateSucceededPair(
        string paymentId,
        long amount,
        DateTimeOffset createdAt)
    {
        if (amount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Ledger amount must be greater than zero.");
        }

        var debit = new LedgerEntry
        {
            Id = $"le_{Guid.NewGuid():N}",
            PaymentId = paymentId,
            Account = LedgerAccounts.BankClearing,
            Direction = LedgerDirection.DEBIT,
            Amount = amount,
            CreatedAt = createdAt
        };
        var credit = new LedgerEntry
        {
            Id = $"le_{Guid.NewGuid():N}",
            PaymentId = paymentId,
            Account = LedgerAccounts.MerchantPayable,
            Direction = LedgerDirection.CREDIT,
            Amount = amount,
            CreatedAt = createdAt
        };

        // Double-entry: the two sides must stay equal before either row is written.
        if (debit.Amount != credit.Amount)
        {
            throw new InvalidOperationException("Ledger debit and credit must balance.");
        }

        return (debit, credit);
    }
}
