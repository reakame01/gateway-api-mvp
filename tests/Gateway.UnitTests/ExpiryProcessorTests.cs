using Gateway.Application.Expiry;
using Gateway.Application.PaymentSessions;
using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class ExpiryProcessorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Overdue_created_session_is_expired()
    {
        var session = Created(Now.AddMinutes(-1));
        var store = new FakeExpiryStore(session);
        var sessions = new FakeSessionStore(session);
        var processor = new ExpiryProcessor(store, sessions, new ExpirySettings(true, TimeSpan.FromSeconds(5), 50), new FixedClock(Now));

        var expired = await processor.ExpireDueAsync(CancellationToken.None);

        Assert.Equal(1, expired);
        Assert.Equal(PaymentStatus.EXPIRED, sessions.SavedStatus);
        Assert.Equal(PaymentStatus.CREATED, sessions.SavedFrom);
    }

    [Fact]
    public async Task Session_that_is_not_due_is_left_alone()
    {
        var session = Created(Now.AddMinutes(5));
        var store = new FakeExpiryStore();
        var sessions = new FakeSessionStore(session);
        var processor = new ExpiryProcessor(store, sessions, new ExpirySettings(true, TimeSpan.FromSeconds(5), 50), new FixedClock(Now));

        Assert.Equal(0, await processor.ExpireDueAsync(CancellationToken.None));
        Assert.Null(sessions.SavedStatus);
    }

    private static PaymentSession Created(DateTimeOffset expiresAt)
    {
        return PaymentSession.Rehydrate(
            "ps_expire",
            "mch_a",
            "order-expire",
            15000,
            "THB",
            PaymentStatus.CREATED,
            "token-expire",
            "http://localhost:4000/result",
            null,
            expiresAt,
            null,
            0,
            Now.AddMinutes(-20));
    }

    private sealed class FakeExpiryStore(params PaymentSession[] sessions) : IExpiryStore
    {
        public Task<IReadOnlyList<PaymentSession>> ListOverdueAsync(
            DateTimeOffset now,
            int limit,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<PaymentSession> due = sessions
                .Where(session => session.Status == PaymentStatus.CREATED && session.ExpiresAt <= now)
                .Take(limit)
                .ToList();
            return Task.FromResult(due);
        }
    }

    private sealed class FakeSessionStore(PaymentSession session) : IPaymentSessionStore
    {
        public PaymentStatus? SavedFrom { get; private set; }

        public PaymentStatus? SavedStatus { get; private set; }

        public Task AddCreatedAsync(PaymentSession created, PaymentEvent createdEvent, IdempotencyKey? idempotencyKey, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task<PaymentSession?> GetByIdAsync(string id, CancellationToken cancellationToken)
            => Task.FromResult<PaymentSession?>(session);

        public Task<bool> TrySaveStatusChangeAsync(
            string sessionId,
            PaymentStatus fromStatus,
            PaymentStatus toStatus,
            DateTimeOffset now,
            PaymentEvent paymentEvent,
            CancellationToken cancellationToken)
        {
            SavedFrom = fromStatus;
            SavedStatus = toStatus;
            return Task.FromResult(true);
        }

        public Task<IdempotencyKey?> GetIdempotencyKeyAsync(string merchantId, string key, CancellationToken cancellationToken)
            => Task.FromResult<IdempotencyKey?>(null);

        public Task<IReadOnlyList<PaymentEvent>> ListEventsAsync(string paymentId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PaymentEvent>>([]);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
