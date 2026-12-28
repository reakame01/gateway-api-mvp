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
            cancellationToken);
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
            cancellationToken);
    }

    public async Task<bool> TryScheduleInquiryAsync(PaymentSession session, CancellationToken cancellationToken)
    {
        // Schedule inquiry only while the outcome is still open; a settled payment needs none.
        var updated = await db.PaymentSessions
            .Where(row => row.Id == session.Id && row.Status == PaymentStatus.PROCESSING)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.NextInquiryAt, session.NextInquiryAt),
                cancellationToken);

        return updated == 1;
    }

    private async Task<bool> SaveWithEventAsync(
        Func<Task<int>> update,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken)
    {
        // The status change and its event commit together so history never disagrees with the row.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await update() == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        db.PaymentEvents.Add(paymentEvent);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
