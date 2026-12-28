using Microsoft.EntityFrameworkCore;
using MockBank.Domain;
using MockBank.Infrastructure.Persistence;

namespace MockBank.Infrastructure.Seeding;

public sealed class AccountSeeder(MockBankDbContext db)
{
    public const long FundedBalanceSatang = 100_000_000;

    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        var seeds = new[]
        {
            Create(TestAccounts.Succeed, FundedBalanceSatang, AccountStatus.Active, AccountBehavior.Succeed),
            Create(TestAccounts.InsufficientFunds, 0, AccountStatus.Active, AccountBehavior.InsufficientFunds),
            Create(TestAccounts.SucceedThenDelay, FundedBalanceSatang, AccountStatus.Active, AccountBehavior.SucceedThenDelay),
            Create(TestAccounts.Unavailable, FundedBalanceSatang, AccountStatus.Active, AccountBehavior.Unavailable),
            Create(TestAccounts.Suspended, FundedBalanceSatang, AccountStatus.Suspended, AccountBehavior.Suspended)
        };

        foreach (var seed in seeds)
        {
            var existing = await db.Accounts.SingleOrDefaultAsync(
                account => account.AccountNo == seed.AccountNo,
                cancellationToken);
            if (existing is not null)
            {
                continue;
            }

            db.Accounts.Add(seed);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static Account Create(string accountNo, long balance, string status, string behavior)
    {
        return new Account
        {
            AccountNo = accountNo,
            Balance = balance,
            Status = status,
            Behavior = behavior,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}
