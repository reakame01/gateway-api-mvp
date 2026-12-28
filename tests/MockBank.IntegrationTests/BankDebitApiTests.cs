using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MockBank.Domain;
using MockBank.Infrastructure.Persistence;
using MockBank.Infrastructure.Seeding;

namespace MockBank.IntegrationTests;

public sealed class BankDebitApiTests : IClassFixture<MockBankApiFactory>
{
    private readonly MockBankApiFactory _factory;

    public BankDebitApiTests(MockBankApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Debit_succeed_account_returns_200_and_reduces_balance()
    {
        var client = _factory.CreateClient();
        var before = await GetBalanceAsync(TestAccounts.Succeed);
        var reference = UniqueRef();

        var response = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 15000));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<DebitBody>();
        Assert.NotNull(body);
        Assert.StartsWith("bt_", body.Id);
        Assert.Equal(reference, body.GatewayReference);
        Assert.Equal(TestAccounts.Succeed, body.AccountNo);
        Assert.Equal(15000, body.Amount);
        Assert.Equal(BankTransactionStatus.Succeeded, body.Status);
        Assert.Equal(before - 15000, await GetBalanceAsync(TestAccounts.Succeed));
        Assert.Equal(1, await CountTransactionsAsync(reference));
    }

    [Fact]
    public async Task Debit_decimal_amount_returns_400_and_does_not_change_balance()
    {
        var client = _factory.CreateClient();
        var before = await GetBalanceAsync(TestAccounts.Succeed);

        var response = await client.PostAsync(
            "/bank/debits",
            new StringContent(
                """
                {
                  "gatewayReference": "pay_decimal",
                  "accountNo": "1000000001",
                  "amount": 15000.5
                }
                """,
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("INVALID_AMOUNT", error?.Code);
        Assert.Equal(before, await GetBalanceAsync(TestAccounts.Succeed));
    }

    [Fact]
    public async Task Replay_same_reference_does_not_debit_twice()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var first = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 15000));
        var firstBody = await first.Content.ReadFromJsonAsync<DebitBody>();
        var afterFirst = await GetBalanceAsync(TestAccounts.Succeed);

        var second = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 15000));
        var secondBody = await second.Content.ReadFromJsonAsync<DebitBody>();

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(firstBody?.Id, secondBody?.Id);
        Assert.Equal(afterFirst, await GetBalanceAsync(TestAccounts.Succeed));
        Assert.Equal(1, await CountTransactionsAsync(reference));
    }

    [Fact]
    public async Task Same_reference_with_different_amount_returns_409()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 15000));
        var afterFirst = await GetBalanceAsync(TestAccounts.Succeed);

        var response = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 16000));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("GATEWAY_REFERENCE_CONFLICT", error?.Code);
        Assert.Equal(afterFirst, await GetBalanceAsync(TestAccounts.Succeed));
    }

    [Fact]
    public async Task Inquiry_returns_existing_debit()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var created = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 15000));
        var createdBody = await created.Content.ReadFromJsonAsync<DebitBody>();

        var response = await client.GetAsync($"/bank/debits/{reference}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<DebitBody>();
        Assert.Equal(createdBody?.Id, body?.Id);
        Assert.Equal(BankTransactionStatus.Succeeded, body?.Status);
    }

    [Fact]
    public async Task Inquiry_unknown_reference_returns_404()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/bank/debits/{UniqueRef()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("BANK_DEBIT_NOT_FOUND", error?.Code);
    }

    [Fact]
    public async Task Debit_insufficient_funds_returns_422_and_records_failed()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var before = await GetBalanceAsync(TestAccounts.InsufficientFunds);

        var response = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.InsufficientFunds, 15000));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("INSUFFICIENT_FUNDS", error?.Code);
        Assert.Equal(before, await GetBalanceAsync(TestAccounts.InsufficientFunds));

        var inquiry = await client.GetAsync($"/bank/debits/{reference}");
        var body = await inquiry.Content.ReadFromJsonAsync<DebitBody>();
        Assert.Equal(HttpStatusCode.OK, inquiry.StatusCode);
        Assert.Equal(BankTransactionStatus.Failed, body?.Status);
    }

    [Fact]
    public async Task Debit_unavailable_account_returns_503_without_recording()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var before = await GetBalanceAsync(TestAccounts.Unavailable);

        var response = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Unavailable, 15000));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("BANK_UNAVAILABLE", error?.Code);
        Assert.Equal(before, await GetBalanceAsync(TestAccounts.Unavailable));
        Assert.Equal(0, await CountTransactionsAsync(reference));

        var inquiry = await client.GetAsync($"/bank/debits/{reference}");
        Assert.Equal(HttpStatusCode.NotFound, inquiry.StatusCode);
    }

    [Fact]
    public async Task Debit_suspended_account_returns_422_without_changing_balance()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var before = await GetBalanceAsync(TestAccounts.Suspended);

        var response = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Suspended, 15000));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("ACCOUNT_SUSPENDED", error?.Code);
        Assert.Equal(before, await GetBalanceAsync(TestAccounts.Suspended));
    }

    [Fact]
    public async Task Debit_slow_account_commits_before_delay_so_inquiry_works_after_timeout()
    {
        var client = _factory.CreateClient();
        client.Timeout = TimeSpan.FromMilliseconds(400);
        var reference = UniqueRef();
        var before = await GetBalanceAsync(TestAccounts.SucceedThenDelay);
        var started = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.SucceedThenDelay, 15000)));

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2));

        var inquiryClient = _factory.CreateClient();
        DebitBody? body = null;
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            var inquiry = await inquiryClient.GetAsync($"/bank/debits/{reference}");
            if (inquiry.StatusCode == HttpStatusCode.OK)
            {
                body = await inquiry.Content.ReadFromJsonAsync<DebitBody>();
                break;
            }

            await Task.Delay(50);
        }

        Assert.Equal(BankTransactionStatus.Succeeded, body?.Status);
        Assert.Equal(before - 15000, await GetBalanceAsync(TestAccounts.SucceedThenDelay));
    }

    [Fact]
    public async Task Concurrent_debits_do_not_drive_balance_negative()
    {
        const long startBalance = 100_000;
        const long amount = 20_000;
        await SetBalanceAsync(TestAccounts.Succeed, startBalance);

        try
        {
            var tasks = Enumerable.Range(0, 8).Select(async index =>
            {
                var client = _factory.CreateClient();
                var response = await client.PostAsJsonAsync(
                    "/bank/debits",
                    Body($"conc_{index}_{Guid.NewGuid():N}", TestAccounts.Succeed, amount));
                return response.StatusCode;
            });
            var results = await Task.WhenAll(tasks);
            var succeeded = results.Count(status => status == HttpStatusCode.OK);
            var rejected = results.Count(status => status == HttpStatusCode.UnprocessableEntity);

            Assert.Equal(5, succeeded);
            Assert.Equal(3, rejected);
            Assert.Equal(0, await GetBalanceAsync(TestAccounts.Succeed));
        }
        finally
        {
            await SetBalanceAsync(TestAccounts.Succeed, AccountSeeder.FundedBalanceSatang);
        }
    }

    [Fact]
    public async Task Concurrent_same_reference_debits_once()
    {
        var reference = UniqueRef();
        var before = await GetBalanceAsync(TestAccounts.Succeed);

        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            var client = _factory.CreateClient();
            var response = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 15000));
            var body = await response.Content.ReadFromJsonAsync<DebitBody>();
            return (response.StatusCode, body?.Id);
        });
        var results = await Task.WhenAll(tasks);

        Assert.All(results, result => Assert.Equal(HttpStatusCode.OK, result.StatusCode));
        Assert.Single(results.Select(result => result.Id).Distinct());
        Assert.Equal(before - 15000, await GetBalanceAsync(TestAccounts.Succeed));
        Assert.Equal(1, await CountTransactionsAsync(reference));
    }

    [Fact]
    public async Task Debit_empty_gateway_reference_returns_400()
    {
        var client = _factory.CreateClient();
        var before = await GetBalanceAsync(TestAccounts.Succeed);

        var response = await client.PostAsJsonAsync("/bank/debits", Body("", TestAccounts.Succeed, 15000));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("INVALID_GATEWAY_REFERENCE", error?.Code);
        Assert.Equal(before, await GetBalanceAsync(TestAccounts.Succeed));
    }

    [Fact]
    public async Task Debit_unknown_account_returns_404()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/bank/debits", Body(UniqueRef(), "1999999999", 15000));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("ACCOUNT_NOT_FOUND", error?.Code);
    }

    [Fact]
    public async Task Debit_missing_amount_returns_400()
    {
        var client = _factory.CreateClient();
        var before = await GetBalanceAsync(TestAccounts.Succeed);

        var response = await client.PostAsync(
            "/bank/debits",
            new StringContent(
                """
                {
                  "gatewayReference": "pay_missing_amount",
                  "accountNo": "1000000001"
                }
                """,
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("INVALID_AMOUNT", error?.Code);
        Assert.Equal(before, await GetBalanceAsync(TestAccounts.Succeed));
    }

    [Fact]
    public async Task Debit_string_amount_returns_400()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsync(
            "/bank/debits",
            new StringContent(
                """
                {
                  "gatewayReference": "pay_string_amount",
                  "accountNo": "1000000001",
                  "amount": "15000"
                }
                """,
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("INVALID_AMOUNT", error?.Code);
    }

    [Fact]
    public async Task Replay_of_failed_insufficient_funds_returns_422()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var first = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.InsufficientFunds, 15000));
        var firstInquiry = await (await client.GetAsync($"/bank/debits/{reference}")).Content.ReadFromJsonAsync<DebitBody>();

        var second = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.InsufficientFunds, 15000));
        var error = await second.Content.ReadFromJsonAsync<ErrorBody>();
        var secondInquiry = await (await client.GetAsync($"/bank/debits/{reference}")).Content.ReadFromJsonAsync<DebitBody>();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, first.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal("INSUFFICIENT_FUNDS", error?.Code);
        Assert.Equal(firstInquiry?.Id, secondInquiry?.Id);
        Assert.Equal(1, await CountTransactionsAsync(reference));
    }

    [Fact]
    public async Task Debit_exact_remaining_balance_succeeds_and_leaves_zero()
    {
        await SetBalanceAsync(TestAccounts.Succeed, 15000);
        try
        {
            var client = _factory.CreateClient();
            var reference = UniqueRef();

            var response = await client.PostAsJsonAsync(
                "/bank/debits",
                Body(reference, TestAccounts.Succeed, 15000));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(0, await GetBalanceAsync(TestAccounts.Succeed));
        }
        finally
        {
            await SetBalanceAsync(TestAccounts.Succeed, AccountSeeder.FundedBalanceSatang);
        }
    }

    [Fact]
    public async Task Debit_suspended_account_records_failed_and_replays_same_rejection()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var before = await GetBalanceAsync(TestAccounts.Suspended);

        var first = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Suspended, 15000));
        var inquiry = await client.GetAsync($"/bank/debits/{reference}");
        var recorded = await inquiry.Content.ReadFromJsonAsync<DebitBody>();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, inquiry.StatusCode);
        Assert.Equal(BankTransactionStatus.Failed, recorded?.Status);
        Assert.Equal(1, await CountTransactionsAsync(reference));

        var replay = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Suspended, 15000));
        var error = await replay.Content.ReadFromJsonAsync<ErrorBody>();
        var afterReplay = await (await client.GetAsync($"/bank/debits/{reference}")).Content.ReadFromJsonAsync<DebitBody>();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode);
        Assert.Equal("ACCOUNT_SUSPENDED", error?.Code);
        Assert.Equal(recorded?.Id, afterReplay?.Id);
        Assert.Equal(1, await CountTransactionsAsync(reference));
        Assert.Equal(before, await GetBalanceAsync(TestAccounts.Suspended));
    }

    [Fact]
    public async Task Same_reference_with_different_account_returns_409()
    {
        var client = _factory.CreateClient();
        var reference = UniqueRef();
        var first = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.Succeed, 15000));
        var firstBody = await first.Content.ReadFromJsonAsync<DebitBody>();
        var originalBalance = await GetBalanceAsync(TestAccounts.Succeed);
        var otherBalance = await GetBalanceAsync(TestAccounts.SucceedThenDelay);

        var response = await client.PostAsJsonAsync("/bank/debits", Body(reference, TestAccounts.SucceedThenDelay, 15000));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("GATEWAY_REFERENCE_CONFLICT", error?.Code);
        Assert.Equal(originalBalance, await GetBalanceAsync(TestAccounts.Succeed));
        Assert.Equal(otherBalance, await GetBalanceAsync(TestAccounts.SucceedThenDelay));

        var stored = await (await client.GetAsync($"/bank/debits/{reference}")).Content.ReadFromJsonAsync<DebitBody>();
        Assert.Equal(firstBody?.Id, stored?.Id);
        Assert.Equal(TestAccounts.Succeed, stored?.AccountNo);
    }

    private static object Body(string reference, string accountNo, long amount)
    {
        return new { gatewayReference = reference, accountNo, amount };
    }

    private static string UniqueRef() => $"pay_{Guid.NewGuid():N}";

    private async Task<long> GetBalanceAsync(string accountNo)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
        return await db.Accounts.Where(account => account.AccountNo == accountNo).Select(account => account.Balance).SingleAsync();
    }

    private async Task SetBalanceAsync(string accountNo, long balance)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
        await db.Accounts
            .Where(account => account.AccountNo == accountNo)
            .ExecuteUpdateAsync(setters => setters.SetProperty(account => account.Balance, balance));
    }

    private async Task<int> CountTransactionsAsync(string reference)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
        return await db.BankTransactions.CountAsync(transaction => transaction.GatewayReference == reference);
    }

    private sealed record DebitBody(
        string Id,
        string GatewayReference,
        string AccountNo,
        long Amount,
        string Status,
        DateTimeOffset CreatedAt);

    private sealed record ErrorBody(string Code, string Message);
}
