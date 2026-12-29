using Gateway.Application.PaymentSessions;
using Gateway.Domain;

namespace Gateway.Application.Expiry;

public sealed class ExpiryProcessor(
    IExpiryStore store,
    IPaymentSessionStore sessions,
    ExpirySettings settings,
    TimeProvider clock)
{
    public async Task<int> ExpireDueAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var expired = 0;
        foreach (var session in await store.ListOverdueAsync(now, settings.BatchSize, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = session.Status;
            // The state machine is the only path that may leave CREATED for EXPIRED.
            session.Expire();
            var paymentEvent = PaymentEvent.Transitioned(
                $"pe_{Guid.NewGuid():N}",
                session.Id,
                from,
                session.Status,
                now);

            if (await sessions.TrySaveStatusChangeAsync(
                    session.Id,
                    from,
                    session.Status,
                    now,
                    paymentEvent,
                    cancellationToken))
            {
                expired++;
            }
        }

        return expired;
    }
}
