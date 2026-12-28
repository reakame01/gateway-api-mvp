using MockBank.Application.Debits;
using MockBank.Domain;

namespace MockBank.UnitTests;

public sealed class DebitServiceTests
{
    private readonly FakeDebitStore _store = new();
    private readonly DebitService _service;

    public DebitServiceTests()
    {
        _store.Accounts.Add(Account(TestAccounts.Succeed, 100_000, AccountStatus.Active, AccountBehavior.Succeed));
        _store.Accounts.Add(Account(TestAccounts.InsufficientFunds, 0, AccountStatus.Active, AccountBehavior.InsufficientFunds));
        _store.Accounts.Add(Account(TestAccounts.SucceedThenDelay, 100_000, AccountStatus.Active, AccountBehavior.SucceedThenDelay));
        _store.Accounts.Add(Account(TestAccounts.Unavailable, 100_000, AccountStatus.Active, AccountBehavior.Unavailable));
        _store.Accounts.Add(Account(TestAccounts.Suspended, 100_000, AccountStatus.Suspended, AccountBehavior.Suspended));
        _service = new DebitService(_store, new MockBankSettings(TimeSpan.FromSeconds(10)), TimeProvider.System);
    }

    [Fact]
    public async Task Debit_succeeds_and_reduces_balance()
    {
        var result = await _service.DebitAsync(Command("pay_ok", TestAccounts.Succeed, 15000));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(BankTransactionStatus.Succeeded, result.Record?.Status);
        Assert.Equal(85_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Succeed).Balance);
        Assert.False(result.DelayResponse);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task Debit_rejects_non_positive_amount(long? amount)
    {
        var ex = await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(new DebitCommand("pay_bad_amount", TestAccounts.Succeed, amount, false)));

        Assert.Equal(400, ex.StatusCode);
        Assert.Equal(DebitErrorCodes.InvalidAmount, ex.Code);
        Assert.Equal(100_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Succeed).Balance);
    }

    [Fact]
    public async Task Debit_rejects_non_integer_amount()
    {
        var ex = await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(new DebitCommand("pay_decimal", TestAccounts.Succeed, null, true)));

        Assert.Equal(DebitErrorCodes.InvalidAmount, ex.Code);
    }

    [Fact]
    public async Task Debit_rejects_insufficient_funds_without_changing_balance()
    {
        var result = await _service.DebitAsync(Command("pay_nsf", TestAccounts.InsufficientFunds, 15000));

        Assert.Equal(422, result.StatusCode);
        Assert.Equal(DebitErrorCodes.InsufficientFunds, result.ErrorCode);
        Assert.Equal(0, _store.Accounts.Single(account => account.AccountNo == TestAccounts.InsufficientFunds).Balance);
        Assert.Equal(BankTransactionStatus.Failed, result.Record?.Status);
    }

    [Fact]
    public async Task Debit_replays_same_reference_without_second_debit()
    {
        var first = await _service.DebitAsync(Command("pay_replay", TestAccounts.Succeed, 15000));
        var second = await _service.DebitAsync(Command("pay_replay", TestAccounts.Succeed, 15000));

        Assert.Equal(200, second.StatusCode);
        Assert.Equal(first.Record?.Id, second.Record?.Id);
        Assert.Equal(85_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Succeed).Balance);
        Assert.Single(_store.Transactions);
    }

    [Fact]
    public async Task Debit_conflicts_when_same_reference_has_different_payload()
    {
        await _service.DebitAsync(Command("pay_conflict", TestAccounts.Succeed, 15000));

        var ex = await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(Command("pay_conflict", TestAccounts.Succeed, 16000)));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal(DebitErrorCodes.GatewayReferenceConflict, ex.Code);
        Assert.Equal(85_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Succeed).Balance);
    }

    [Fact]
    public async Task Debit_marks_slow_account_for_delayed_response_after_success()
    {
        var result = await _service.DebitAsync(Command("pay_slow", TestAccounts.SucceedThenDelay, 15000));

        Assert.Equal(200, result.StatusCode);
        Assert.True(result.DelayResponse);
        Assert.Equal(85_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.SucceedThenDelay).Balance);
    }

    [Fact]
    public async Task Debit_returns_503_without_recording_unavailable_account()
    {
        var ex = await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(Command("pay_down", TestAccounts.Unavailable, 15000)));

        Assert.Equal(503, ex.StatusCode);
        Assert.Equal(DebitErrorCodes.BankUnavailable, ex.Code);
        Assert.Empty(_store.Transactions);
        Assert.Equal(100_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Unavailable).Balance);
    }

    [Fact]
    public async Task Debit_rejects_suspended_account_without_changing_balance()
    {
        var result = await _service.DebitAsync(Command("pay_hold", TestAccounts.Suspended, 15000));

        Assert.Equal(422, result.StatusCode);
        Assert.Equal(DebitErrorCodes.AccountSuspended, result.ErrorCode);
        Assert.Equal(100_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Suspended).Balance);
    }

    [Fact]
    public async Task Inquiry_returns_existing_debit()
    {
        var created = await _service.DebitAsync(Command("pay_inq", TestAccounts.Succeed, 15000));

        var found = await _service.InquireAsync("pay_inq");

        Assert.Equal(created.Record?.Id, found.Id);
        Assert.Equal(BankTransactionStatus.Succeeded, found.Status);
    }

    [Fact]
    public async Task Inquiry_returns_not_found_when_reference_is_unknown()
    {
        var ex = await Assert.ThrowsAsync<DebitException>(() => _service.InquireAsync("missing_ref"));

        Assert.Equal(404, ex.StatusCode);
        Assert.Equal(DebitErrorCodes.BankDebitNotFound, ex.Code);
    }

    [Fact]
    public async Task Inquiry_returns_not_found_after_unavailable_debit()
    {
        await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(Command("pay_down_inq", TestAccounts.Unavailable, 15000)));

        var ex = await Assert.ThrowsAsync<DebitException>(() => _service.InquireAsync("pay_down_inq"));
        Assert.Equal(DebitErrorCodes.BankDebitNotFound, ex.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Debit_rejects_missing_gateway_reference(string? reference)
    {
        var ex = await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(new DebitCommand(reference, TestAccounts.Succeed, 15000, false)));

        Assert.Equal(400, ex.StatusCode);
        Assert.Equal(DebitErrorCodes.InvalidGatewayReference, ex.Code);
        Assert.Equal(100_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Succeed).Balance);
    }

    [Fact]
    public async Task Debit_rejects_gateway_reference_longer_than_64()
    {
        var ex = await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(Command(new string('a', 65), TestAccounts.Succeed, 15000)));

        Assert.Equal(DebitErrorCodes.InvalidGatewayReference, ex.Code);
    }

    [Fact]
    public async Task Debit_accepts_gateway_reference_of_64_characters()
    {
        var result = await _service.DebitAsync(Command(new string('b', 64), TestAccounts.Succeed, 15000));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(85_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Succeed).Balance);
    }

    [Fact]
    public async Task Debit_unknown_account_returns_404()
    {
        var ex = await Assert.ThrowsAsync<DebitException>(() =>
            _service.DebitAsync(Command("pay_missing_acct", "1999999999", 15000)));

        Assert.Equal(404, ex.StatusCode);
        Assert.Equal(DebitErrorCodes.AccountNotFound, ex.Code);
    }

    [Fact]
    public async Task Debit_succeeds_when_amount_equals_remaining_balance()
    {
        var result = await _service.DebitAsync(Command("pay_exact", TestAccounts.Succeed, 100_000));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(0, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Succeed).Balance);
    }

    [Fact]
    public async Task Replay_of_failed_insufficient_funds_returns_same_422()
    {
        var first = await _service.DebitAsync(Command("pay_nsf_replay", TestAccounts.InsufficientFunds, 15000));
        var second = await _service.DebitAsync(Command("pay_nsf_replay", TestAccounts.InsufficientFunds, 15000));

        Assert.Equal(422, first.StatusCode);
        Assert.Equal(422, second.StatusCode);
        Assert.Equal(first.Record?.Id, second.Record?.Id);
        Assert.Equal(DebitErrorCodes.InsufficientFunds, second.ErrorCode);
        Assert.Single(_store.Transactions);
    }

    [Fact]
    public async Task Replay_of_failed_suspended_returns_same_422()
    {
        var first = await _service.DebitAsync(Command("pay_hold_replay", TestAccounts.Suspended, 15000));
        var second = await _service.DebitAsync(Command("pay_hold_replay", TestAccounts.Suspended, 15000));

        Assert.Equal(422, second.StatusCode);
        Assert.Equal(first.Record?.Id, second.Record?.Id);
        Assert.Equal(DebitErrorCodes.AccountSuspended, second.ErrorCode);
        Assert.Equal(100_000, _store.Accounts.Single(account => account.AccountNo == TestAccounts.Suspended).Balance);
    }

    private static DebitCommand Command(string reference, string accountNo, long amount)
    {
        return new DebitCommand(reference, accountNo, amount, false);
    }

    private static Account Account(string accountNo, long balance, string status, string behavior)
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

internal sealed class FakeDebitStore : IDebitStore
{
    public List<Account> Accounts { get; } = [];

    public List<BankTransaction> Transactions { get; } = [];

    public Task<Account?> GetAccountAsync(string accountNo, CancellationToken cancellationToken)
    {
        return Task.FromResult(Accounts.SingleOrDefault(account => account.AccountNo == accountNo));
    }

    public Task<BankTransaction?> GetByReferenceAsync(string gatewayReference, CancellationToken cancellationToken)
    {
        return Task.FromResult(Transactions.SingleOrDefault(transaction => transaction.GatewayReference == gatewayReference));
    }

    public Task<bool> TryDebitAndRecordSuccessAsync(
        string accountNo,
        long amount,
        BankTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (Transactions.Any(row => row.GatewayReference == transaction.GatewayReference))
        {
            throw new DuplicateGatewayReferenceException();
        }

        var account = Accounts.Single(row => row.AccountNo == accountNo);
        if (account.Status != AccountStatus.Active || account.Balance < amount)
        {
            return Task.FromResult(false);
        }

        account.Balance -= amount;
        Transactions.Add(transaction);
        return Task.FromResult(true);
    }

    public Task RecordFailureAsync(BankTransaction transaction, CancellationToken cancellationToken)
    {
        if (Transactions.Any(row => row.GatewayReference == transaction.GatewayReference))
        {
            throw new DuplicateGatewayReferenceException();
        }

        Transactions.Add(transaction);
        return Task.CompletedTask;
    }
}
