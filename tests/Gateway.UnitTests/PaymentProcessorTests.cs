using Gateway.Application.Checkout;
using Gateway.Application.Outbox;
using Gateway.Application.Payments;
using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class PaymentProcessorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan InquiryDelay = TimeSpan.FromSeconds(5);

    private readonly FakeStore _store = new();
    private readonly FakeBank _bank = new();

    [Fact]
    public async Task Debits_the_stored_account_and_amount_and_records_success()
    {
        var result = await Process();

        Assert.Equal(PaymentProcessingResult.Settled, result);
        Assert.Equal(new BankDebitRequest("ps_1", "1000000001", 15000), Assert.Single(_bank.Requests));
        Assert.Equal(PaymentStatus.SUCCEEDED, _store.Stored!.Status);
        var paymentEvent = Assert.Single(_store.Events);
        Assert.Equal(PaymentStatus.PROCESSING, paymentEvent.FromStatus);
        Assert.Equal(PaymentStatus.SUCCEEDED, paymentEvent.ToStatus);
        Assert.Equal(Now, paymentEvent.CreatedAt);
    }

    [Fact]
    public async Task Records_failure_when_the_bank_rejects()
    {
        _bank.Outcome = BankDebitOutcome.Rejected;

        var result = await Process();

        Assert.Equal(PaymentProcessingResult.Settled, result);
        Assert.Equal(PaymentStatus.FAILED, _store.Stored!.Status);
        Assert.Equal(PaymentStatus.FAILED, Assert.Single(_store.Events).ToStatus);
    }

    [Fact]
    public async Task Stays_processing_and_schedules_inquiry_when_outcome_is_unknown()
    {
        _bank.Outcome = BankDebitOutcome.Unknown;

        var result = await Process();

        Assert.Equal(PaymentProcessingResult.InquiryScheduled, result);
        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored!.Status);
        Assert.Equal(Now + InquiryDelay, _store.Stored.NextInquiryAt);
        Assert.Empty(_store.Events);
    }

    [Theory]
    [InlineData(PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.CANCELLED)]
    [InlineData(PaymentStatus.EXPIRED)]
    public async Task Skips_a_session_that_is_not_processing(PaymentStatus status)
    {
        _store.Stored = NewSession(status);

        var result = await Process();

        Assert.Equal(PaymentProcessingResult.Skipped, result);
        Assert.Empty(_bank.Requests);
        Assert.Empty(_store.Events);
        Assert.Equal(status, _store.Stored.Status);
    }

    [Fact]
    public async Task Skips_a_session_waiting_for_inquiry()
    {
        _store.Stored = NewSession(nextInquiryAt: Now.AddSeconds(5));

        var result = await Process();

        Assert.Equal(PaymentProcessingResult.Skipped, result);
        Assert.Empty(_bank.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"messageId":"ob_1"}""")]
    [InlineData("""{"messageId":"ob_1","paymentId":" "}""")]
    [InlineData("""{"messageId":"ob_1","paymentId":"ps_missing"}""")]
    public async Task Reports_invalid_or_unknown_messages(string payload)
    {
        var result = await Process(payload);

        Assert.Equal(PaymentProcessingResult.Invalid, result);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Reports_a_processing_session_without_a_payer_account()
    {
        _store.Stored = NewSession(payerAccount: null);

        var result = await Process();

        Assert.Equal(PaymentProcessingResult.Invalid, result);
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Redelivery_after_settlement_does_not_debit_again()
    {
        await Process();

        var result = await Process();

        Assert.Equal(PaymentProcessingResult.Skipped, result);
        Assert.Single(_bank.Requests);
        Assert.Single(_store.Events);
    }

    [Theory]
    [InlineData(BankDebitOutcome.Succeeded)]
    [InlineData(BankDebitOutcome.Unknown)]
    public async Task Keeps_the_result_of_a_concurrent_settlement(BankDebitOutcome outcome)
    {
        _bank.Outcome = outcome;
        _bank.OnDebit = () => _store.Stored = NewSession(PaymentStatus.FAILED);

        var result = await Process();

        Assert.Equal(PaymentProcessingResult.Skipped, result);
        Assert.Equal(PaymentStatus.FAILED, _store.Stored!.Status);
        Assert.Empty(_store.Events);
    }

    [Theory]
    [InlineData(BankDebitOutcome.Succeeded)]
    [InlineData(BankDebitOutcome.Unknown)]
    public async Task Shutdown_during_the_debit_leaves_the_payment_untouched(BankDebitOutcome outcome)
    {
        using var shutdown = new CancellationTokenSource();
        _bank.Outcome = outcome;
        _bank.OnDebit = shutdown.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Process(cancellationToken: shutdown.Token));

        Assert.Equal(PaymentStatus.PROCESSING, _store.Stored!.Status);
        Assert.Null(_store.Stored.NextInquiryAt);
        Assert.Empty(_store.Events);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("""{"paymentId":42}""")]
    [InlineData("""{"paymentId":null}""")]
    [InlineData("""{"paymentId":"ps_1","occurredAt":"yesterday"}""")]
    [InlineData("""{"paymentId":"ps_\u0000"}""")]
    public async Task Reports_malformed_payload_fields(string payload)
    {
        Assert.Null(PaymentRequestedMessage.TryParse(payload));
        Assert.Equal(PaymentProcessingResult.Invalid, await Process(payload));
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Reports_a_null_payload()
    {
        var processor = new PaymentProcessor(_store, _bank, new CheckoutFlowSettings([], InquiryDelay), new FixedClock());

        Assert.Equal(PaymentProcessingResult.Invalid, await processor.ProcessAsync(null, CancellationToken.None));
        Assert.Empty(_bank.Requests);
    }

    [Fact]
    public async Task Ignores_account_and_amount_supplied_in_the_payload()
    {
        await Process("""{"messageId":"ob_1","paymentId":"ps_1","accountNo":"1000000002","amount":1}""");

        Assert.Equal(new BankDebitRequest("ps_1", "1000000001", 15000), Assert.Single(_bank.Requests));
    }

    private Task<PaymentProcessingResult> Process(string? payload = null, CancellationToken cancellationToken = default)
    {
        var processor = new PaymentProcessor(
            _store,
            _bank,
            new CheckoutFlowSettings(["1000000001"], InquiryDelay),
            new FixedClock());
        return processor.ProcessAsync(payload ?? PaymentRequestedMessage.CreateOutbox("ps_1", Now).Payload, cancellationToken);
    }

    private static PaymentSession NewSession(
        PaymentStatus status = PaymentStatus.PROCESSING,
        string? payerAccount = "1000000001",
        DateTimeOffset? nextInquiryAt = null) => PaymentSession.Rehydrate(
        "ps_1",
        "mch_a",
        "order-1",
        15000,
        "THB",
        status,
        "token",
        "http://localhost:4000/result",
        payerAccount,
        Now.AddMinutes(15),
        nextInquiryAt,
        0,
        Now);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeBank : IBankClient
    {
        public List<BankDebitRequest> Requests { get; } = [];

        public BankDebitOutcome Outcome { get; set; } = BankDebitOutcome.Succeeded;

        public Action? OnDebit { get; set; }

        public Task<BankDebitOutcome> DebitAsync(BankDebitRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            OnDebit?.Invoke();
            return Task.FromResult(Outcome);
        }
    }

    private sealed class FakeStore : ICheckoutStore
    {
        public PaymentSession? Stored { get; set; } = NewSession();

        public List<PaymentEvent> Events { get; } = [];

        public Task<PaymentSession?> GetByIdAsync(string sessionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Stored?.Id == sessionId
                ? NewSession(Stored.Status, Stored.PayerAccount, Stored.NextInquiryAt)
                : null);
        }

        public Task<bool> TrySaveResultAsync(PaymentSession session, PaymentEvent paymentEvent, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stored!.Status != PaymentStatus.PROCESSING)
            {
                return Task.FromResult(false);
            }

            Stored = session;
            Events.Add(paymentEvent);
            return Task.FromResult(true);
        }

        public Task<bool> TryScheduleInquiryAsync(PaymentSession session, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stored!.Status != PaymentStatus.PROCESSING)
            {
                return Task.FromResult(false);
            }

            Stored = session;
            return Task.FromResult(true);
        }

        public Task<PaymentSession?> GetByTokenAsync(string checkoutToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string> GetMerchantNameAsync(string merchantId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TryStartProcessingAsync(
            PaymentSession session,
            DateTimeOffset now,
            PaymentEvent paymentEvent,
            OutboxMessage outboxMessage,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
