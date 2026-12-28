using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MockBank.Domain;
using MockBank.Infrastructure.Persistence;

namespace MockBank.IntegrationTests;

public sealed class BankIsolationTests : IClassFixture<MockBankApiFactory>
{
    private readonly MockBankApiFactory _factory;

    public BankIsolationTests(MockBankApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Health_returns_ok_when_bank_database_is_ready()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Mock_bank_connects_only_to_bank_db()
    {
        _ = _factory.CreateClient();
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();
        var bankDb = configuration.GetConnectionString("BankDb");

        Assert.Contains("Database=bank_db", bankDb, StringComparison.OrdinalIgnoreCase);
        Assert.Null(configuration.GetConnectionString("GatewayDb"));
    }

    [Fact]
    public async Task Startup_seeds_five_test_accounts()
    {
        _ = _factory.CreateClient();

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
        var accounts = await db.Accounts.OrderBy(account => account.AccountNo).ToListAsync();

        Assert.Equal(5, accounts.Count);
        AssertAccount(accounts, TestAccounts.Succeed, 100_000_000, AccountStatus.Active, AccountBehavior.Succeed);
        AssertAccount(accounts, TestAccounts.InsufficientFunds, 0, AccountStatus.Active, AccountBehavior.InsufficientFunds);
        AssertAccount(accounts, TestAccounts.SucceedThenDelay, 100_000_000, AccountStatus.Active, AccountBehavior.SucceedThenDelay);
        AssertAccount(accounts, TestAccounts.Unavailable, 100_000_000, AccountStatus.Active, AccountBehavior.Unavailable);
        AssertAccount(accounts, TestAccounts.Suspended, 100_000_000, AccountStatus.Suspended, AccountBehavior.Suspended);
    }

    private static void AssertAccount(
        IReadOnlyCollection<Account> accounts,
        string accountNo,
        long balance,
        string status,
        string behavior)
    {
        var account = Assert.Single(accounts, row => row.AccountNo == accountNo);
        Assert.Equal(balance, account.Balance);
        Assert.Equal(status, account.Status);
        Assert.Equal(behavior, account.Behavior);
    }
}
