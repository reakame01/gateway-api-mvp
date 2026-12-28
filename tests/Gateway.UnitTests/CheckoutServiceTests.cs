using Gateway.Application.Checkout;
using Gateway.Application.PaymentSessions;
using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class CheckoutServiceTests
{
    private const string Token = "token-test";
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Accounts = ["1000000001", "1000000002", "1000000003", "1000000004", "1000000005"];

    private readonly FakeStore _store = new();
    private readonly MutableClock _clock = new(Start);
    private readonly FakeBank _bank = new();
    private readonly CheckoutService _service;

    public CheckoutServiceTests()
    {
        _store.Stored = NewSession();
        _service = new CheckoutService(
            _store,
            _store,
            _bank,
            new CheckoutFlowSettings(Accounts, TimeSpan.FromSeconds(5)),
            _clock);
    }

    [Fact]
    public async Task Get_returns_checkout_details()
    {
        var view = await _service.GetAsync(Token);

        Assert.Equal("Merchant A", view.MerchantName);
        Assert.Equal(15000, view.Amount);
        Assert.Equal("THB", view.Currency);
        Assert.Equal("CREATED", view.Status);
        Assert.Equal(Start.AddMinutes(15), view.ExpiresAt);
        Assert.Equal("http://localhost:4000/result", view.ReturnUrl);
        Assert.Equal(Accounts, view.TestAccounts);
    }

    [Fact]
    public async Task Get_with_unknown_token_returns_not_found()
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => _service.GetAsync("missing"));

        Assert.Equal(404, error.StatusCode);
        Assert.Equal("CHECKOUT_NOT_FOUND", error.Code);
    }

    [Fact]
    public async Task Get_after_expiry_marks_the_session_expired_once()
    {
        _clock.Now = Start.AddMinutes(15);

        var first = await _service.GetAsync(Token);
        var second = await _service.GetAsync(Token);

        Assert.Equal("EXPIRED", first.Status);
        Assert.Equal("EXPIRED", second.Status);
        var paymentEvent = Assert.Single(_store.Events);
        Assert.Equal(PaymentStatus.CREATED, paymentEvent.FromStatus);
        Assert.Equal(PaymentStatus.EXPIRED, paymentEvent.ToStatus);
    }

    [Fact]
    public async Task Confirm_debits_the_stored_amount_and_records_success()
    {
        PaymentStatus? statusDuringDebit = null;
        _bank.OnDebit = () => statusDuringDebit = _store.Stored.Status;

        var view = await Confirm();

        Assert.Equal("SUCCEEDED", view.Status);
        Assert.Equal(PaymentStatus.PROCESSING, statusDuringDebit);
        Assert.Equal("1000000001", _store.Stored.PayerAccount);
        Assert.Equal(new BankDebitRequest("ps_test", "1000000001", 15000), Assert.Single(_bank.Requests));
        AssertEvents(PaymentStatus.PROCESSING, PaymentStatus.SUCCEEDED);
    }

    [Fact]
    public async Task Confirm_records_failure_when_the_bank_rejects()
    {
        _bank.Outcome = BankDebitOutcome.Rejected;

        var view = await Confirm("1000000002");

        Assert.Equal("FAILED", view.Status);
        AssertEvents(PaymentStatus.PROCESSING, PaymentStatus.FAILED);
    }

    [Fact]
    public async Task Confirm_stays_processing_and_schedules_inquiry_when_outcome_is_unknown()
    {
        _bank.Outcome = BankDebitOutcome.Unknown;

        var view = await Confirm("1000000003");

        Assert.Equal("PROCESSING", view.Status);
        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored.Status);
        Assert.Equal(Start.AddSeconds(5), _store.Stored.NextInquiryAt);
        AssertEvents(PaymentStatus.PROCESSING);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("000000")]
    public async Task Confirm_with_invalid_otp_does_not_start_payment(string? otp)
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm(otp: otp));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal("INVALID_OTP", error.Code);
        Assert.Equal(PaymentStatus.CREATED, _store.Stored.Status);
        Assert.Empty(_bank.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("9999999999")]
    public async Task Confirm_with_invalid_account_does_not_start_payment(string? accountNo)
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm(accountNo));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal("INVALID_ACCOUNT_NO", error.Code);
        Assert.Equal(PaymentStatus.CREATED, _store.Stored.Status);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Confirm_after_expiry_expires_the_session()
    {
        _clock.Now = Start.AddMinutes(16);

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm());

        Assert.Equal(409, error.StatusCode);
        Assert.Equal("CHECKOUT_NOT_CONFIRMABLE", error.Code);
        Assert.Equal(PaymentStatus.EXPIRED, _store.Stored.Status);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Confirm_that_expires_while_starting_expires_the_session()
    {
        _store.BeforeStartProcessing = () =>
        {
            _clock.Now = Start.AddMinutes(16);
            var s = _store.Stored;
            _store.Stored = PaymentSession.Rehydrate(
                s.Id, s.MerchantId, s.MerchantOrderId, s.Amount, s.Currency, s.Status, s.CheckoutToken,
                s.ReturnUrl, s.PayerAccount, Start, s.NextInquiryAt, s.InquiryCount, s.CreatedAt);
        };

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm());

        Assert.Equal("CHECKOUT_NOT_CONFIRMABLE", error.Code);
        Assert.Equal(PaymentStatus.EXPIRED, _store.Stored.Status);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Confirm_of_a_cancelled_session_is_rejected()
    {
        _store.Stored.Cancel();

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm());

        Assert.Equal(409, error.StatusCode);
        Assert.Equal("CHECKOUT_NOT_CONFIRMABLE", error.Code);
        Assert.Equal(PaymentStatus.CANCELLED, _store.Stored.Status);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Confirm_records_the_bank_result_after_the_caller_disconnects()
    {
        using var caller = new CancellationTokenSource();
        _bank.OnDebit = caller.Cancel;

        await Confirm(cancellationToken: caller.Token);

        Assert.Equal(PaymentStatus.SUCCEEDED, _store.Stored.Status);
    }

    [Fact]
    public async Task Confirm_returns_the_current_status_when_another_writer_settled_it()
    {
        _store.BeforeSaveResult = () => _store.Stored.Fail();

        var view = await Confirm();

        Assert.Equal("FAILED", view.Status);
    }

    [Fact]
    public async Task Confirm_with_unknown_token_returns_not_found()
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.ConfirmAsync("missing", new ConfirmCheckoutCommand("1000000001", "123456")));

        Assert.Equal(404, error.StatusCode);
        Assert.Equal("CHECKOUT_NOT_FOUND", error.Code);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Second_confirm_after_success_is_rejected_without_another_debit()
    {
        await Confirm();

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm());

        Assert.Equal(409, error.StatusCode);
        Assert.Equal("CHECKOUT_NOT_CONFIRMABLE", error.Code);
        Assert.Equal(PaymentStatus.SUCCEEDED, _store.Stored.Status);
        Assert.Single(_bank.Requests);
    }

    [Fact]
    public async Task Confirm_that_loses_the_race_does_not_call_the_bank()
    {
        _store.BeforeStartProcessing = () => _store.Stored.StartProcessing("1000000002");

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm());

        Assert.Equal("CHECKOUT_NOT_CONFIRMABLE", error.Code);
        Assert.Equal("1000000002", _store.Stored.PayerAccount);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Confirm_schedules_inquiry_after_the_caller_disconnects()
    {
        using var caller = new CancellationTokenSource();
        _bank.Outcome = BankDebitOutcome.Unknown;
        _bank.OnDebit = caller.Cancel;

        var view = await Confirm(cancellationToken: caller.Token);

        Assert.Equal("PROCESSING", view.Status);
        Assert.Equal(Start.AddSeconds(5), _store.Stored.NextInquiryAt);
    }

    [Fact]
    public async Task Get_does_not_expire_a_processing_session()
    {
        _bank.Outcome = BankDebitOutcome.Unknown;
        await Confirm();
        _clock.Now = Start.AddHours(1);

        var view = await _service.GetAsync(Token);

        Assert.Equal("PROCESSING", view.Status);
        AssertEvents(PaymentStatus.PROCESSING);
    }

    [Fact]
    public async Task Confirm_rejects_an_account_longer_than_32_even_when_configured()
    {
        var tooLong = new string('1', 33);
        var service = new CheckoutService(
            _store,
            _store,
            _bank,
            new CheckoutFlowSettings([tooLong], TimeSpan.FromSeconds(5)),
            _clock);

        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => service.ConfirmAsync(Token, new ConfirmCheckoutCommand(tooLong, "123456")));

        Assert.Equal("INVALID_ACCOUNT_NO", error.Code);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Confirm_accepts_a_configured_account_of_exactly_32_characters()
    {
        var account = new string('1', 32);
        var service = new CheckoutService(
            _store,
            _store,
            _bank,
            new CheckoutFlowSettings([account], TimeSpan.FromSeconds(5)),
            _clock);

        var view = await service.ConfirmAsync(Token, new ConfirmCheckoutCommand(account, "123456"));

        Assert.Equal("SUCCEEDED", view.Status);
    }

    [Theory]
    [InlineData(" 123456")]
    [InlineData("1234567")]
    [InlineData("12345")]
    public async Task Confirm_requires_an_exact_otp(string otp)
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm(otp: otp));

        Assert.Equal("INVALID_OTP", error.Code);
        Assert.DoesNotContain(otp, error.Message);
    }

    [Fact]
    public async Task Confirm_checks_status_and_account_before_otp()
    {
        var accountError = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm("bad", "bad"));
        _store.Stored.Cancel();
        var statusError = await Assert.ThrowsAsync<PaymentSessionException>(() => Confirm("bad", "bad"));

        Assert.Equal("INVALID_ACCOUNT_NO", accountError.Code);
        Assert.Equal("CHECKOUT_NOT_CONFIRMABLE", statusError.Code);
    }

    [Fact]
    public async Task Confirm_just_before_expiry_is_accepted()
    {
        _clock.Now = Start.AddMinutes(15).AddTicks(-1);

        var view = await Confirm();

        Assert.Equal("SUCCEEDED", view.Status);
    }

    [Fact]
    public void Session_moves_through_processing_to_a_final_result()
    {
        var succeeded = NewSession();
        succeeded.StartProcessing("1000000001");
        Assert.Equal(PaymentStatus.PROCESSING, succeeded.Status);
        Assert.Equal("1000000001", succeeded.PayerAccount);
        succeeded.ScheduleInquiry(Start.AddSeconds(5));
        Assert.Equal(Start.AddSeconds(5), succeeded.NextInquiryAt);
        succeeded.Succeed();
        Assert.Equal(PaymentStatus.SUCCEEDED, succeeded.Status);

        var failed = NewSession();
        failed.StartProcessing("1000000002");
        failed.Fail();
        Assert.Equal(PaymentStatus.FAILED, failed.Status);
    }

    [Fact]
    public void Session_cannot_succeed_before_processing()
    {
        var session = NewSession();

        Assert.Throws<InvalidPaymentTransitionException>(session.Succeed);
        Assert.Equal(PaymentStatus.CREATED, session.Status);
    }

    private Task<CheckoutView> Confirm(
        string? accountNo = "1000000001",
        string? otp = "123456",
        CancellationToken cancellationToken = default)
    {
        return _service.ConfirmAsync(Token, new ConfirmCheckoutCommand(accountNo, otp), cancellationToken);
    }

    private void AssertEvents(params PaymentStatus[] statuses)
    {
        var from = PaymentStatus.CREATED;
        Assert.Equal(statuses.Length, _store.Events.Count);
        for (var i = 0; i < statuses.Length; i++)
        {
            Assert.Equal(from, _store.Events[i].FromStatus);
            Assert.Equal(statuses[i], _store.Events[i].ToStatus);
            from = statuses[i];
        }
    }

    private sealed class FakeBank : IBankClient
    {
        public BankDebitOutcome Outcome { get; set; } = BankDebitOutcome.Succeeded;

        public Action? OnDebit { get; set; }

        public List<BankDebitRequest> Requests { get; } = [];

        public Task<BankDebitOutcome> DebitAsync(BankDebitRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            OnDebit?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Outcome);
        }
    }

    private static PaymentSession NewSession()
    {
        return PaymentSession.Create(
            "ps_test",
            "mch_a",
            "order-1001",
            15000,
            "THB",
            "token-test",
            "http://localhost:4000/result",
            Start.AddMinutes(15),
            Start);
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeStore : ICheckoutStore, IPaymentSessionStore
    {
        public PaymentSession Stored { get; set; } = null!;

        public List<PaymentEvent> Events { get; } = [];

        public Action? BeforeStartProcessing { get; set; }

        public Action? BeforeSaveResult { get; set; }

        public Task<PaymentSession?> GetByTokenAsync(string checkoutToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Stored.CheckoutToken == checkoutToken ? Copy(Stored) : null);
        }

        public Task<string> GetMerchantNameAsync(string merchantId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult("Merchant A");
        }

        public Task<bool> TryStartProcessingAsync(
            PaymentSession session,
            DateTimeOffset now,
            PaymentEvent paymentEvent,
            CancellationToken cancellationToken)
        {
            BeforeStartProcessing?.Invoke();
            if (Stored.Status != PaymentStatus.CREATED || Stored.ExpiresAt <= now)
            {
                return Task.FromResult(false);
            }

            return Save(session, paymentEvent);
        }

        public Task<bool> TrySaveResultAsync(PaymentSession session, PaymentEvent paymentEvent, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeforeSaveResult?.Invoke();
            return Stored.Status == PaymentStatus.PROCESSING ? Save(session, paymentEvent) : Task.FromResult(false);
        }

        public Task<bool> TryScheduleInquiryAsync(PaymentSession session, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stored.Status != PaymentStatus.PROCESSING)
            {
                return Task.FromResult(false);
            }

            Stored.ScheduleInquiry(session.NextInquiryAt!.Value);
            return Task.FromResult(true);
        }

        public Task<PaymentSession?> GetByIdAsync(string id, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Stored.Id == id ? Copy(Stored) : null);
        }

        public Task<bool> TrySaveStatusChangeAsync(
            string sessionId,
            PaymentStatus fromStatus,
            PaymentStatus toStatus,
            DateTimeOffset now,
            PaymentEvent paymentEvent,
            CancellationToken cancellationToken)
        {
            if (Stored.Status != fromStatus || Stored.ExpiresAt > now)
            {
                return Task.FromResult(false);
            }

            Stored.Expire();
            Events.Add(paymentEvent);
            return Task.FromResult(true);
        }

        public Task AddCreatedAsync(PaymentSession session, PaymentEvent createdEvent, IdempotencyKey? idempotencyKey, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<IdempotencyKey?> GetIdempotencyKeyAsync(string merchantId, string key, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PaymentEvent>> ListEventsAsync(string paymentId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PaymentEvent>>(Events);

        private Task<bool> Save(PaymentSession session, PaymentEvent paymentEvent)
        {
            Stored = Copy(session);
            Events.Add(paymentEvent);
            return Task.FromResult(true);
        }

        private static PaymentSession Copy(PaymentSession s) => PaymentSession.Rehydrate(
            s.Id, s.MerchantId, s.MerchantOrderId, s.Amount, s.Currency, s.Status, s.CheckoutToken,
            s.ReturnUrl, s.PayerAccount, s.ExpiresAt, s.NextInquiryAt, s.InquiryCount, s.CreatedAt);
    }
}
