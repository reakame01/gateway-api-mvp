using Gateway.Application.Webhooks;
using Gateway.Domain;
using Gateway.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Infrastructure.Persistence;

public sealed class EfWebhookStore(GatewayDbContext db, WebhookSecretProtector secretProtector) : IWebhookStore
{
    public async Task<WebhookDelivery?> GetDeliveryAsync(string eventId, CancellationToken cancellationToken)
    {
        var row = await (
            from webhookEvent in db.WebhookEvents.AsNoTracking()
            join session in db.PaymentSessions.AsNoTracking() on webhookEvent.PaymentId equals session.Id
            join merchant in db.Merchants.AsNoTracking() on session.MerchantId equals merchant.Id
            where webhookEvent.Id == eventId
            select new
            {
                webhookEvent.Id,
                webhookEvent.PaymentId,
                webhookEvent.Status,
                webhookEvent.Payload,
                merchant.WebhookUrl,
                merchant.WebhookSecretEncrypted
            }).SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        return new WebhookDelivery(
            row.Id,
            row.PaymentId,
            row.Status,
            row.Payload,
            row.WebhookUrl,
            secretProtector.Unprotect(row.WebhookSecretEncrypted));
    }

    public async Task RecordAttemptAsync(
        string eventId,
        WebhookAttemptRecord attempt,
        bool delivered,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var webhookEvent = await db.WebhookEvents.SingleAsync(row => row.Id == eventId, cancellationToken);
        var nextAttempt = await db.WebhookAttempts
            .Where(row => row.EventId == eventId)
            .Select(row => (int?)row.AttemptNo)
            .MaxAsync(cancellationToken) ?? 0;

        db.WebhookAttempts.Add(new WebhookAttempt
        {
            Id = $"wa_{Guid.NewGuid():N}",
            EventId = eventId,
            AttemptNo = nextAttempt + 1,
            HttpStatus = attempt.HttpStatus,
            Error = attempt.Error,
            CreatedAt = now
        });

        if (delivered)
        {
            webhookEvent.MarkDelivered();
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task MarkDeadLetteredAsync(string eventId, CancellationToken cancellationToken)
    {
        await db.WebhookEvents
            .Where(row => row.Id == eventId && row.Status == WebhookEventStatus.PENDING)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.Status, WebhookEventStatus.DEAD_LETTERED),
                cancellationToken);
    }

    public async Task<WebhookEventSnapshot?> FindOwnedAsync(
        string merchantId,
        string eventId,
        CancellationToken cancellationToken)
    {
        return await (
            from webhookEvent in db.WebhookEvents.AsNoTracking()
            join session in db.PaymentSessions.AsNoTracking() on webhookEvent.PaymentId equals session.Id
            where webhookEvent.Id == eventId && session.MerchantId == merchantId
            select new WebhookEventSnapshot(
                webhookEvent.Id,
                webhookEvent.PaymentId,
                webhookEvent.Type,
                webhookEvent.Status)).SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> TryResendAsync(string eventId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Only a finished event may start a new send cycle; PENDING stays in progress.
        var updated = await db.WebhookEvents
            .Where(row =>
                row.Id == eventId
                && (row.Status == WebhookEventStatus.DELIVERED || row.Status == WebhookEventStatus.DEAD_LETTERED))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.Status, WebhookEventStatus.PENDING),
                cancellationToken);

        if (updated == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        db.OutboxMessages.Add(WebhookMessages.CreateSendOutbox(eventId, now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
