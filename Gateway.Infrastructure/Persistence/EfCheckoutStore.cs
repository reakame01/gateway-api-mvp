using Gateway.Application.Checkout;
using Gateway.Domain;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Infrastructure.Persistence;

public sealed class EfCheckoutStore(GatewayDbContext db) : ICheckoutStore
{
    public Task<PaymentSession?> GetByTokenAsync(string checkoutToken, CancellationToken cancellationToken)
    {
        // Load detached rows so a concurrent winner is visible on the next read.
        return db.PaymentSessions
            .AsNoTracking()
            .SingleOrDefaultAsync(session => session.CheckoutToken == checkoutToken, cancellationToken);
    }

    public Task<PaymentSession?> GetByIdAsync(string sessionId, CancellationToken cancellationToken)
    {
        // Detached so each delivery sees the latest committed state.
        return db.PaymentSessions
            .AsNoTracking()
            .SingleOrDefaultAsync(session => session.Id == sessionId, cancellationToken);
    }

    public Task<string> GetMerchantNameAsync(string merchantId, CancellationToken cancellationToken)
    {
        return db.Merchants
            .Where(merchant => merchant.Id == merchantId)
            .Select(merchant => merchant.Name)
            .SingleAsync(cancellationToken);
    }

    public Task<bool> TryStartProcessingAsync(
        PaymentSession session,
        DateTimeOffset now,
        PaymentEvent paymentEvent,
        OutboxMessage outboxMessage,
        CancellationToken cancellationToken)
    {
        // Only one confirm may leave CREATED, and only while the session is still unexpired.
        return SaveWithEventAsync(
            () => db.PaymentSessions
                .Where(row =>
                    row.Id == session.Id
                    && row.Status == PaymentStatus.CREATED
                    && row.ExpiresAt > now)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(row => row.Status, session.Status)
                        .SetProperty(row => row.PayerAccount, session.PayerAccount),
                    cancellationToken),
            paymentEvent,
            cancellationToken,
            outboxMessage);
    }

    public Task<bool> TrySaveResultAsync(
        PaymentSession session,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken)
    {
        // Only a PROCESSING row accepts a result, so a later writer cannot overwrite a settled payment.
        return SaveWithEventAsync(
            () => db.PaymentSessions
                .Where(row => row.Id == session.Id && row.Status == PaymentStatus.PROCESSING)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.Status, session.Status),
                    cancellationToken),
            paymentEvent,
            cancellationToken,
            outcomeSession: session);
    }

    public async Task<bool> TryScheduleInquiryAsync(PaymentSession session, CancellationToken cancellationToken)
    {
        // Schedule inquiry only while the outcome is still open, and never overwrite a schedule
        // the inquiry job has already claimed.
        var updated = await db.PaymentSessions
            .Where(row =>
                row.Id == session.Id
                && row.Status == PaymentStatus.PROCESSING
                && row.NextInquiryAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.NextInquiryAt, session.NextInquiryAt),
                cancellationToken);

        return updated == 1;
    }

    internal async Task<bool> SaveWithEventAsync(
        Func<Task<int>> update,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken,
        OutboxMessage? outboxMessage = null,
        PaymentSession? outcomeSession = null)
    {
        // The status change, its event, and any outbox message commit together,
        // so a PROCESSING payment always has the message that will settle it.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await update() == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        db.PaymentEvents.Add(paymentEvent);
        if (outboxMessage is not null)
        {
            db.OutboxMessages.Add(outboxMessage);
        }

        if (outcomeSession is not null)
        {
            // Ledger and webhook rows join this transaction only after the status update won.
            var writer = new PaymentOutcomeWriter(db);
            var stored = await writer.LoadAsync(outcomeSession.Id, cancellationToken);
            await writer.WriteAsync(stored, paymentEvent.CreatedAt, cancellationToken);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            // Drop the failed inserts so a later save on this context cannot write them alone.
            db.ChangeTracker.Clear();
            throw;
        }

        return true;
    }
}
