using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class LedgerEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Succeeded_payment_posts_balanced_debit_and_credit()
    {
        var (debit, credit) = LedgerEntry.CreateSucceededPair("ps_1", 15000, Now);

        Assert.Equal(LedgerAccounts.BankClearing, debit.Account);
        Assert.Equal(LedgerDirection.DEBIT, debit.Direction);
        Assert.Equal(LedgerAccounts.MerchantPayable, credit.Account);
        Assert.Equal(LedgerDirection.CREDIT, credit.Direction);
        Assert.Equal(15000, debit.Amount);
        Assert.Equal(debit.Amount, credit.Amount);
        Assert.Equal("ps_1", debit.PaymentId);
        Assert.StartsWith("le_", debit.Id);
        Assert.StartsWith("le_", credit.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Amount_must_be_positive(long amount)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LedgerEntry.CreateSucceededPair("ps_1", amount, Now));
    }
}
