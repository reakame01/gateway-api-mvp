using Gateway.Application.Webhooks;
using Gateway.Domain;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Infrastructure.Persistence;

internal sealed class PaymentOutcomeWriter(GatewayDbContext db)
{
    public async Task WriteAsync(PaymentSession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (session.Status == PaymentStatus.SUCCEEDED)
        {
            var (debit, credit) = LedgerEntry.CreateSucceededPair(session.Id, session.Amount, now);
            db.LedgerEntries.Add(debit);
            db.LedgerEntries.Add(credit);
        }

        var type = WebhookEventTypes.ForStatus(session.Status);
        if (type is null)
        {
            return;
        }

        var eventId = $"evt_{Guid.NewGuid():N}";
        var draft = WebhookEvent.Create(eventId, session.Id, type, payload: "{}", now);
        // The signed body is stored once so every attempt sends the same bytes.
        var payload = WebhookMessages.CreatePayload(draft, session);
        db.WebhookEvents.Add(WebhookEvent.Create(eventId, session.Id, type, payload, now));
        db.OutboxMessages.Add(WebhookMessages.CreateSendOutbox(eventId, now));
        await Task.CompletedTask;
    }

    public Task<PaymentSession> LoadAsync(string paymentId, CancellationToken cancellationToken)
    {
        // Read the row after the conditional update so the payload sees the new status.
        return db.PaymentSessions
            .AsNoTracking()
            .SingleAsync(session => session.Id == paymentId, cancellationToken);
    }
}
