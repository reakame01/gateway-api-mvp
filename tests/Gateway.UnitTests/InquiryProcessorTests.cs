using Gateway.Application.Checkout;
using Gateway.Application.Inquiry;
using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class InquiryProcessorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly BankDebitRequest Debit = new("ps_test", "1000000003", 15000);
    private static readonly InquirySettings Settings = new(
        true,
        TimeSpan.FromSeconds(1),
        20,
        5,
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(3));

    private readonly FakeStore _store = new();
    private readonly FakeInquiry _inquiry = new();
    private readonly FakeBank _bank = new();
    private readonly MutableClock _clock = new(Start);
    private readonly InquiryProcessor _processor;

    public InquiryProcessorTests()
    {
        _store.Stored = NewSession(nextInquiryAt: Start);
        _processor = new InquiryProcessor(_store, _inquiry, _bank, Settings, _clock);
    }

    [Fact]
    public async Task Session_is_not_inquired_before_it_is_due()
    {
        _store.Stored = NewSession(nextInquiryAt: Start.AddSeconds(1));

        Assert.Empty(await _processor.ListDueAsync(CancellationToken.None));
        Assert.Equal(InquiryResult.Skipped, await ProcessAsync());
        Assert.Empty(_inquiry.Requests);
    }

    [Theory]
    [InlineData(BankInquiryOutcome.Succeeded, PaymentStatus.SUCCEEDED)]
    [InlineData(BankInquiryOutcome.Failed, PaymentStatus.FAILED)]
    public async Task Clear_inquiry_result_settles_the_session(BankInquiryOutcome outcome, PaymentStatus expected)
    {
        _inquiry.Outcome = outcome;

        Assert.Equal(InquiryResult.Settled, await ProcessAsync());

        Assert.Equal(Debit, Assert.Single(_inquiry.Requests));
        Assert.Equal(expected, _store.Stored.Status);
        Assert.Equal(1, _store.Stored.InquiryCount);
        var paymentEvent = Assert.Single(_store.Events);
        Assert.Equal(PaymentStatus.PROCESSING, paymentEvent.FromStatus);
        Assert.Equal(expected, paymentEvent.ToStatus);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Unknown_result_stays_processing_and_backs_off()
    {
        _inquiry.Outcome = BankInquiryOutcome.Unknown;
        var delays = new List<double>();

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            Assert.Equal(InquiryResult.Pending, await ProcessAsync());
            Assert.Equal(attempt, _store.Stored.InquiryCount);
            delays.Add((_store.Stored.NextInquiryAt!.Value - _clock.Now).TotalSeconds);
            _clock.Now = _store.Stored.NextInquiryAt.Value;
        }

        Assert.Equal([10d, 20d, 40d, 60d], delays);
        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored.Status);
        Assert.Empty(_store.Events);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Stale_session_without_a_schedule_is_inquired()
    {
        _store.Stored = NewSession();
        _store.ProcessingSince = Start.AddSeconds(-59);
        Assert.Empty(await _processor.ListDueAsync(CancellationToken.None));

        _store.ProcessingSince = Start.AddSeconds(-60);
        var due = Assert.Single(await _processor.ListDueAsync(CancellationToken.None));
        Assert.Equal(InquiryResult.Settled, await _processor.ProcessAsync(due, CancellationToken.None));
    }

    [Fact]
    public async Task Lost_claim_does_not_call_the_bank()
    {
        var stale = _store.Copy();
        _store.Stored.BeginInquiry(Start.AddSeconds(10));

        Assert.Equal(InquiryResult.Skipped, await _processor.ProcessAsync(stale, CancellationToken.None));
        Assert.Empty(_inquiry.Requests);
    }

    [Fact]
    public async Task Result_does_not_overwrite_a_concurrent_settlement()
    {
        _inquiry.OnInquire = () => _store.Stored.Fail();

        Assert.Equal(InquiryResult.Skipped, await ProcessAsync());
        Assert.Equal(PaymentStatus.FAILED, _store.Stored.Status);
        Assert.Empty(_store.Events);
    }

    [Fact]
    public async Task Session_without_a_payer_account_is_not_sent_to_the_bank()
    {
        _store.Stored = NewSession(nextInquiryAt: Start, payerAccount: null);

        Assert.Equal(InquiryResult.Pending, await ProcessAsync());
        Assert.Empty(_inquiry.Requests);
    }

    [Fact]
    public async Task Shutdown_leaves_the_claim_for_a_later_round()
    {
        using var stopping = new CancellationTokenSource();
        _inquiry.OnInquire = stopping.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _processor.ProcessAsync(_store.Copy(), stopping.Token));

        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored.Status);
        _inquiry.OnInquire = null;
        _clock.Now = _store.Stored.NextInquiryAt!.Value;
        Assert.Equal(InquiryResult.Settled, await ProcessAsync());
    }

    [Theory]
    [InlineData(BankDebitOutcome.Succeeded, PaymentStatus.SUCCEEDED)]
    [InlineData(BankDebitOutcome.Rejected, PaymentStatus.FAILED)]
    public async Task Missing_debit_is_sent_again_with_the_same_reference(BankDebitOutcome outcome, PaymentStatus expected)
    {
        _inquiry.Outcome = BankInquiryOutcome.NotFound;
        _bank.Outcome = outcome;

        Assert.Equal(InquiryResult.Settled, await ProcessAsync());

        Assert.Equal(Debit, Assert.Single(_bank.Requests));
        Assert.Equal(expected, _store.Stored.Status);
    }

    [Theory]
    [InlineData(BankInquiryOutcome.Unknown)]
    [InlineData(BankInquiryOutcome.NotFound)]
    public async Task Unknown_result_on_the_last_attempt_requires_review(BankInquiryOutcome outcome)
    {
        _store.Stored = NewSession(inquiryCount: 4, nextInquiryAt: Start);
        _inquiry.Outcome = outcome;
        _bank.Outcome = BankDebitOutcome.Unknown;

        Assert.Equal(InquiryResult.RequiresReview, await ProcessAsync());

        Assert.Equal(PaymentStatus.REQUIRES_REVIEW, _store.Stored.Status);
        Assert.Equal(5, _store.Stored.InquiryCount);
        var paymentEvent = Assert.Single(_store.Events);
        Assert.Equal(PaymentStatus.PROCESSING, paymentEvent.FromStatus);
        Assert.Equal(PaymentStatus.REQUIRES_REVIEW, paymentEvent.ToStatus);
    }

    [Fact]
    public async Task Clear_result_on_the_last_attempt_still_settles()
    {
        _store.Stored = NewSession(inquiryCount: 4, nextInquiryAt: Start);

        Assert.Equal(InquiryResult.Settled, await ProcessAsync());
        Assert.Equal(PaymentStatus.SUCCEEDED, _store.Stored.Status);
    }

    [Fact]
    public async Task Used_up_attempts_require_review_without_calling_the_bank()
    {
        _store.Stored = NewSession(inquiryCount: 5, nextInquiryAt: Start);

        Assert.Equal(InquiryResult.RequiresReview, await ProcessAsync());

        Assert.Empty(_inquiry.Requests);
        Assert.Empty(_bank.Requests);
        Assert.Equal(5, _store.Stored.InquiryCount);
        Assert.Equal(PaymentStatus.REQUIRES_REVIEW, _store.Stored.Status);
    }

    [Fact]
    public async Task Shutdown_during_the_repeated_debit_does_not_require_review()
    {
        _store.Stored = NewSession(inquiryCount: 4, nextInquiryAt: Start);
        using var stopping = new CancellationTokenSource();
        _inquiry.Outcome = BankInquiryOutcome.NotFound;
        _bank.OnDebit = stopping.Cancel;
        _bank.Outcome = BankDebitOutcome.Unknown;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _processor.ProcessAsync(_store.Copy(), stopping.Token));

        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored.Status);
    }

    [Fact]
    public async Task Unknown_repeated_debit_stays_pending_before_the_limit()
    {
        _inquiry.Outcome = BankInquiryOutcome.NotFound;
        _bank.Outcome = BankDebitOutcome.Unknown;

        Assert.Equal(InquiryResult.Pending, await ProcessAsync());

        Assert.Single(_bank.Requests);
        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored.Status);
        Assert.Equal(Start.AddSeconds(10), _store.Stored.NextInquiryAt);
        Assert.Empty(_store.Events);
    }

    [Fact]
    public async Task Two_jobs_with_the_same_session_inquire_once()
    {
        var first = _store.Copy();
        var second = _store.Copy();

        var results = await Task.WhenAll(
            _processor.ProcessAsync(first, CancellationToken.None),
            _processor.ProcessAsync(second, CancellationToken.None));

        Assert.Equal([InquiryResult.Settled, InquiryResult.Skipped], results);
        Assert.Single(_inquiry.Requests);
    }

    [Fact]
    public async Task Session_in_review_is_not_inquired_again()
    {
        _store.Stored = NewSession(inquiryCount: 5, nextInquiryAt: Start, status: PaymentStatus.REQUIRES_REVIEW);

        Assert.Empty(await _processor.ListDueAsync(CancellationToken.None));
        Assert.Empty(_inquiry.Requests);
    }

    [Fact]
    public async Task Missing_payer_account_on_the_last_attempt_requires_review()
    {
        _store.Stored = NewSession(inquiryCount: 4, nextInquiryAt: Start, payerAccount: null);

        Assert.Equal(InquiryResult.RequiresReview, await ProcessAsync());
        Assert.Empty(_inquiry.Requests);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Unexpected_error_keeps_the_claim_for_a_later_round()
    {
        _inquiry.OnInquire = () => throw new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(ProcessAsync);

        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored.Status);
        Assert.Equal(Start.AddSeconds(10), _store.Stored.NextInquiryAt);
        _inquiry.OnInquire = null;
        _clock.Now = Start.AddSeconds(10);
        Assert.Equal(InquiryResult.Settled, await ProcessAsync());
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(3, 40)]
    [InlineData(4, 60)]
    [InlineData(int.MaxValue, 60)]
    public void Backoff_doubles_up_to_the_cap(int inquiryCount, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), Settings.BackoffFor(inquiryCount));
    }

    [Fact]
    public void Settings_accept_their_lower_bounds()
    {
        var delay = Settings.BankTimeout * 2 + TimeSpan.FromTicks(1);
        (Settings with { MaxAttempts = 1, BatchSize = 1, BaseDelay = delay, MaxDelay = delay }).Validate();
    }

    [Fact]
    public async Task Single_allowed_attempt_requires_review_right_away()
    {
        var processor = new InquiryProcessor(_store, _inquiry, _bank, Settings with { MaxAttempts = 1 }, _clock);
        _inquiry.Outcome = BankInquiryOutcome.Unknown;

        Assert.Equal(InquiryResult.RequiresReview, await processor.ProcessAsync(_store.Copy(), CancellationToken.None));
        Assert.Equal(1, _store.Stored.InquiryCount);
    }

    [Fact]
    public async Task Blank_payer_account_is_not_sent_to_the_bank()
    {
        _store.Stored = NewSession(nextInquiryAt: Start, payerAccount: " ");

        Assert.Equal(InquiryResult.Pending, await ProcessAsync());
        Assert.Empty(_inquiry.Requests);
    }

    [Fact]
    public async Task Cancelled_round_does_not_claim_or_review()
    {
        _store.Stored = NewSession(inquiryCount: 5, nextInquiryAt: Start);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _processor.ProcessAsync(_store.Copy(), new CancellationToken(true)));

        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored.Status);
        Assert.Empty(_store.Events);
    }

    [Fact]
    public async Task Shutdown_after_not_found_skips_the_repeated_debit()
    {
        using var stopping = new CancellationTokenSource();
        _inquiry.Outcome = BankInquiryOutcome.NotFound;
        _inquiry.OnInquire = stopping.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _processor.ProcessAsync(_store.Copy(), stopping.Token));

        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Review_of_used_up_attempts_respects_a_concurrent_settlement()
    {
        _store.Stored = NewSession(inquiryCount: 5, nextInquiryAt: Start);
        var stale = _store.Copy();
        _store.Stored.Succeed();

        Assert.Equal(InquiryResult.Skipped, await _processor.ProcessAsync(stale, CancellationToken.None));
        Assert.Equal(PaymentStatus.SUCCEEDED, _store.Stored.Status);
        Assert.Empty(_store.Events);
    }

    [Fact]
    public void Invalid_settings_are_rejected()
    {
        Settings.Validate();
        Assert.Throws<InvalidOperationException>(() => (Settings with { MaxAttempts = 0 }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Settings with { BatchSize = 0 }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Settings with { BaseDelay = TimeSpan.FromSeconds(6) }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Settings with { MaxDelay = TimeSpan.FromSeconds(9) }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Settings with { PollInterval = TimeSpan.Zero }).Validate());
        Assert.Throws<InvalidOperationException>(() => (Settings with { StaleAfter = TimeSpan.Zero }).Validate());
    }

    [Fact]
    public void Session_counts_inquiries_and_moves_to_review()
    {
        var session = NewSession();

        session.BeginInquiry(Start.AddSeconds(10));
        session.BeginInquiry(Start.AddSeconds(30));
        session.RequireReview();

        Assert.Equal(2, session.InquiryCount);
        Assert.Equal(Start.AddSeconds(30), session.NextInquiryAt);
        Assert.Equal(PaymentStatus.REQUIRES_REVIEW, session.Status);
    }

    [Fact]
    public void Session_cannot_require_review_after_settling()
    {
        var session = NewSession();
        session.Succeed();

        Assert.Throws<InvalidPaymentTransitionException>(session.RequireReview);
        Assert.Equal(PaymentStatus.SUCCEEDED, session.Status);
    }

    private Task<InquiryResult> ProcessAsync() => _processor.ProcessAsync(_store.Copy(), CancellationToken.None);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeInquiry : IBankInquiryClient
    {
        public BankInquiryOutcome Outcome { get; set; } = BankInquiryOutcome.Succeeded;

        public Action? OnInquire { get; set; }

        public List<BankDebitRequest> Requests { get; } = [];

        public Task<BankInquiryOutcome> InquireAsync(BankDebitRequest expected, CancellationToken cancellationToken)
        {
            Requests.Add(expected);
            OnInquire?.Invoke();
            return Task.FromResult(Outcome);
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
            return Task.FromResult(Outcome);
        }
    }

    private sealed class FakeStore : IInquiryStore
    {
        public PaymentSession Stored { get; set; } = null!;

        public DateTimeOffset ProcessingSince { get; set; } = Start;

        public List<PaymentEvent> Events { get; } = [];

        public PaymentSession Copy() => Copy(Stored);

        public Task<IReadOnlyList<PaymentSession>> ListDueAsync(
            DateTimeOffset now, DateTimeOffset staleBefore, int limit, CancellationToken cancellationToken)
        {
            IReadOnlyList<PaymentSession> due = IsDue(now, staleBefore) ? [Copy()] : [];
            return Task.FromResult(due);
        }

        public Task<bool> TryClaimAsync(
            PaymentSession session, DateTimeOffset now, DateTimeOffset staleBefore, CancellationToken cancellationToken)
        {
            if (!IsDue(now, staleBefore) || Stored.InquiryCount != session.InquiryCount - 1)
            {
                return Task.FromResult(false);
            }

            Stored = Copy(session);
            return Task.FromResult(true);
        }

        public Task<bool> TrySaveResultAsync(PaymentSession session, PaymentEvent paymentEvent, CancellationToken cancellationToken)
        {
            if (Stored.Status != PaymentStatus.PROCESSING || Stored.InquiryCount != session.InquiryCount)
            {
                return Task.FromResult(false);
            }

            Stored = Copy(session);
            Events.Add(paymentEvent);
            return Task.FromResult(true);
        }

        private bool IsDue(DateTimeOffset now, DateTimeOffset staleBefore)
        {
            return Stored.Status == PaymentStatus.PROCESSING
                && (Stored.NextInquiryAt is { } next ? next <= now : ProcessingSince <= staleBefore);
        }

        private static PaymentSession Copy(PaymentSession s) => PaymentSession.Rehydrate(
            s.Id, s.MerchantId, s.MerchantOrderId, s.Amount, s.Currency, s.Status, s.CheckoutToken,
            s.ReturnUrl, s.PayerAccount, s.ExpiresAt, s.NextInquiryAt, s.InquiryCount, s.CreatedAt);
    }

    private static PaymentSession NewSession(
        int inquiryCount = 0,
        DateTimeOffset? nextInquiryAt = null,
        string? payerAccount = "1000000003",
        PaymentStatus status = PaymentStatus.PROCESSING)
    {
        return PaymentSession.Rehydrate(
            "ps_test",
            "mch_a",
            "order-1001",
            15000,
            "THB",
            status,
            "token-test",
            "http://localhost:4000/result",
            payerAccount,
            Start.AddMinutes(15),
            nextInquiryAt,
            inquiryCount,
            Start.AddMinutes(-1));
    }
}
