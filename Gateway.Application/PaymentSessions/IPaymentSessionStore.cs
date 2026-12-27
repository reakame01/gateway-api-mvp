using Gateway.Domain;

namespace Gateway.Application.PaymentSessions;

public interface IPaymentSessionStore
{
    Task AddCreatedAsync(
        PaymentSession session,
        PaymentEvent createdEvent,
        IdempotencyKey? idempotencyKey,
        CancellationToken cancellationToken);

    Task<PaymentSession?> GetByIdAsync(string id, CancellationToken cancellationToken);

    Task<bool> TrySaveStatusChangeAsync(
        string sessionId,
        PaymentStatus fromStatus,
        PaymentStatus toStatus,
        DateTimeOffset now,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken);

    Task<IdempotencyKey?> GetIdempotencyKeyAsync(
        string merchantId,
        string key,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PaymentEvent>> ListEventsAsync(string paymentId, CancellationToken cancellationToken);
}
