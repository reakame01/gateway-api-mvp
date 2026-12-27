using Gateway.Application.PaymentSessions;
using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class PaymentSessionServiceTests
{
    private readonly FakePaymentSessionStore _store = new();
    private readonly MutableTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero));
    private readonly PaymentSessionService _service;

    public PaymentSessionServiceTests()
    {
        _service = new PaymentSessionService(
            _store,
            new CheckoutSettings("http://localhost:3000"),
            _clock);
    }

    [Fact]
    public async Task Create_returns_created_session_with_checkout_url_and_expiry()
    {
        var result = await _service.CreateAsync(ValidCreate());

        Assert.Equal(201, result.StatusCode);
        Assert.Equal("CREATED", result.Status);
        Assert.StartsWith("ps_", result.Id);
        Assert.StartsWith("http://localhost:3000/checkout/", result.CheckoutUrl);
        Assert.DoesNotContain(result.Id, result.CheckoutUrl);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(15), result.ExpiresAt);
        Assert.Equal(15000, _store.Sessions.Single().Amount);
        Assert.Null(_store.Events.Single().FromStatus);
        Assert.Equal(PaymentStatus.CREATED, _store.Events.Single().ToStatus);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task Create_rejects_non_positive_amount(long? amount)
    {
        var command = ValidCreate() with { Amount = amount };

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => _service.CreateAsync(command));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(PaymentSessionErrorCodes.InvalidAmount, error.Code);
        Assert.Empty(_store.Sessions);
    }

    [Fact]
    public async Task Create_rejects_decimal_amount()
    {
        var command = ValidCreate() with { Amount = 15000, AmountWasNonInteger = true };

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => _service.CreateAsync(command));

        Assert.Equal(PaymentSessionErrorCodes.InvalidAmount, error.Code);
        Assert.Empty(_store.Sessions);
    }

    [Fact]
    public async Task Create_rejects_non_thb_currency()
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.CreateAsync(ValidCreate() with { Currency = "USD" }));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(PaymentSessionErrorCodes.InvalidCurrency, error.Code);
    }

    [Fact]
    public async Task Create_rejects_relative_return_url()
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.CreateAsync(ValidCreate() with { ReturnUrl = "/result" }));

        Assert.Equal(PaymentSessionErrorCodes.InvalidReturnUrl, error.Code);
    }

    [Fact]
    public async Task Create_rejects_blank_merchant_order_id()
    {
        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.CreateAsync(ValidCreate() with { MerchantOrderId = " " }));

        Assert.Equal(PaymentSessionErrorCodes.InvalidMerchantOrderId, error.Code);
    }

    [Fact]
    public async Task Create_requires_idempotency_key()
    {
        var command = ValidCreate() with { IdempotencyKey = " " };

        var error = await Assert.ThrowsAsync<PaymentSessionException>(() => _service.CreateAsync(command));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(PaymentSessionErrorCodes.IdempotencyKeyRequired, error.Code);
    }

    [Fact]
    public async Task Replay_same_key_and_body_returns_stored_response()
    {
        var first = await _service.CreateAsync(ValidCreate());
        var replay = await _service.CreateAsync(ValidCreate());

        Assert.Equal(first.StatusCode, replay.StatusCode);
        Assert.Equal(first.Body, replay.Body);
        Assert.Single(_store.Sessions);
    }

    [Fact]
    public async Task Same_key_different_body_returns_conflict()
    {
        await _service.CreateAsync(ValidCreate());

        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.CreateAsync(ValidCreate() with { Amount = 16000 }));

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(PaymentSessionErrorCodes.IdempotencyKeyReused, error.Code);
        Assert.Single(_store.Sessions);
        Assert.Equal(15000, _store.Sessions.Single().Amount);
    }

    [Fact]
    public async Task Concurrent_creates_with_the_same_key_keep_one_session()
    {
        var tasks = Enumerable.Range(0, 20).Select(_ => _service.CreateAsync(ValidCreate()));
        var results = await Task.WhenAll(tasks);

        Assert.Single(_store.Sessions);
        Assert.All(results, result => Assert.Equal(results[0].Id, result.Id));
    }

    [Fact]
    public async Task Get_hides_another_merchant_session()
    {
        var created = await _service.CreateAsync(ValidCreate());

        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.GetAsync("mch_b", created.Id));

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(PaymentSessionErrorCodes.PaymentSessionNotFound, error.Code);
    }

    [Fact]
    public async Task Cancel_created_session_moves_to_cancelled()
    {
        var created = await _service.CreateAsync(ValidCreate());

        var cancelled = await _service.CancelAsync("mch_a", created.Id);

        Assert.Equal("CANCELLED", cancelled.Status);
        Assert.Equal(PaymentStatus.CANCELLED, _store.Sessions.Single().Status);
        Assert.Contains(_store.Events, paymentEvent => paymentEvent.ToStatus == PaymentStatus.CANCELLED);
    }

    [Fact]
    public async Task Cancel_non_created_session_returns_conflict()
    {
        var created = await _service.CreateAsync(ValidCreate());
        await _service.CancelAsync("mch_a", created.Id);

        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.CancelAsync("mch_a", created.Id));

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(PaymentSessionErrorCodes.PaymentSessionNotCancellable, error.Code);
        Assert.Equal(PaymentStatus.CANCELLED, _store.Sessions.Single().Status);
    }

    [Fact]
    public async Task Get_expires_created_session_after_expires_at()
    {
        var created = await _service.CreateAsync(ValidCreate());
        _clock.Advance(TimeSpan.FromMinutes(15));

        var result = await _service.GetAsync("mch_a", created.Id);

        Assert.Equal("EXPIRED", result.Status);
        Assert.Contains(_store.Events, paymentEvent => paymentEvent.ToStatus == PaymentStatus.EXPIRED);
    }

    [Fact]
    public async Task Cancel_after_expiry_returns_conflict_and_expires_session()
    {
        var created = await _service.CreateAsync(ValidCreate());
        _clock.Advance(TimeSpan.FromMinutes(16));

        var error = await Assert.ThrowsAsync<PaymentSessionException>(
            () => _service.CancelAsync("mch_a", created.Id));

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(PaymentSessionErrorCodes.PaymentSessionNotCancellable, error.Code);
        Assert.Equal(PaymentStatus.EXPIRED, _store.Sessions.Single().Status);
    }

    private static CreatePaymentSessionCommand ValidCreate()
    {
        return new CreatePaymentSessionCommand(
            "mch_a",
            "order-1001-attempt-1",
            "order-1001",
            15000,
            false,
            "THB",
            "http://localhost:4000/result");
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;
    }

    private sealed class FakePaymentSessionStore : IPaymentSessionStore
    {
        private readonly object _gate = new();

        public List<PaymentSession> Sessions { get; } = [];

        public List<PaymentEvent> Events { get; } = [];

        public List<IdempotencyKey> Keys { get; } = [];

        public Task AddCreatedAsync(
            PaymentSession session,
            PaymentEvent createdEvent,
            IdempotencyKey? idempotencyKey,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (idempotencyKey is not null
                    && Keys.Any(key => key.MerchantId == idempotencyKey.MerchantId && key.Key == idempotencyKey.Key))
                {
                    throw new IdempotencyConflictException();
                }

                Sessions.Add(session);
                Events.Add(createdEvent);
                if (idempotencyKey is not null)
                {
                    Keys.Add(idempotencyKey);
                }
            }

            return Task.CompletedTask;
        }

        public Task<PaymentSession?> GetByIdAsync(string id, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var session = Sessions.SingleOrDefault(row => row.Id == id);
                return Task.FromResult(session is null ? null : Clone(session));
            }
        }

        public Task<bool> TrySaveStatusChangeAsync(
            string sessionId,
            PaymentStatus fromStatus,
            PaymentStatus toStatus,
            DateTimeOffset now,
            PaymentEvent paymentEvent,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var index = Sessions.FindIndex(session => session.Id == sessionId);
                if (index < 0)
                {
                    return Task.FromResult(false);
                }

                var current = Sessions[index];
                var expiryAllowsChange = toStatus == PaymentStatus.CANCELLED
                    ? current.ExpiresAt > now
                    : current.ExpiresAt <= now;
                if (current.Status != fromStatus || !expiryAllowsChange)
                {
                    return Task.FromResult(false);
                }

                Sessions[index] = PaymentSession.Rehydrate(
                    current.Id,
                    current.MerchantId,
                    current.MerchantOrderId,
                    current.Amount,
                    current.Currency,
                    toStatus,
                    current.CheckoutToken,
                    current.ReturnUrl,
                    current.PayerAccount,
                    current.ExpiresAt,
                    current.NextInquiryAt,
                    current.InquiryCount,
                    current.CreatedAt);
                Events.Add(paymentEvent);
                return Task.FromResult(true);
            }
        }

        private static PaymentSession Clone(PaymentSession session)
        {
            return PaymentSession.Rehydrate(
                session.Id,
                session.MerchantId,
                session.MerchantOrderId,
                session.Amount,
                session.Currency,
                session.Status,
                session.CheckoutToken,
                session.ReturnUrl,
                session.PayerAccount,
                session.ExpiresAt,
                session.NextInquiryAt,
                session.InquiryCount,
                session.CreatedAt);
        }

        public Task<IdempotencyKey?> GetIdempotencyKeyAsync(
            string merchantId,
            string key,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(Keys.SingleOrDefault(row => row.MerchantId == merchantId && row.Key == key));
            }
        }

        public Task<IReadOnlyList<PaymentEvent>> ListEventsAsync(string paymentId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<PaymentEvent>>(
                    Events.Where(paymentEvent => paymentEvent.PaymentId == paymentId).ToList());
            }
        }
    }
}
