using Gateway.Application.Inquiry;
using Gateway.Domain;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Infrastructure.Persistence;

public sealed class EfInquiryStore(GatewayDbContext db) : IInquiryStore
{
    public async Task<IReadOnlyList<PaymentSession>> ListDueAsync(
        DateTimeOffset now,
        DateTimeOffset staleBefore,
        int limit,
        CancellationToken cancellationToken)
    {
        return await Due(now, staleBefore)
            .AsNoTracking()
            .OrderBy(session => session.NextInquiryAt ?? session.CreatedAt)
            .ThenBy(session => session.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> TryClaimAsync(
        PaymentSession session,
        DateTimeOffset now,
        DateTimeOffset staleBefore,
        CancellationToken cancellationToken)
    {
        var previousCount = session.InquiryCount - 1;

        // One conditional update picks a single claimer. The new next_inquiry_at doubles as a lease,
        // so a crashed worker's claim becomes due again on its own.
        var updated = await Due(now, staleBefore)
            .Where(row => row.Id == session.Id && row.InquiryCount == previousCount)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(row => row.InquiryCount, session.InquiryCount)
                    .SetProperty(row => row.NextInquiryAt, session.NextInquiryAt),
                cancellationToken);

        return updated == 1;
    }

    public Task<bool> TrySaveResultAsync(
        PaymentSession session,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken)
    {
        // Matching inquiry_count keeps a slow, outdated round from overwriting a newer one.
        return new EfCheckoutStore(db).SaveWithEventAsync(
            () => db.PaymentSessions
                .Where(row =>
                    row.Id == session.Id
                    && row.Status == PaymentStatus.PROCESSING
                    && row.InquiryCount == session.InquiryCount)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.Status, session.Status),
                    cancellationToken),
            paymentEvent,
            cancellationToken,
            outcomeSession: session);
    }

    private IQueryable<PaymentSession> Due(DateTimeOffset now, DateTimeOffset staleBefore)
    {
        return db.PaymentSessions.Where(session =>
            session.Status == PaymentStatus.PROCESSING
            && (session.NextInquiryAt != null
                ? session.NextInquiryAt <= now
                : (db.PaymentEvents
                    .Where(row => row.PaymentId == session.Id && row.ToStatus == PaymentStatus.PROCESSING)
                    .Max(row => (DateTimeOffset?)row.CreatedAt) ?? session.CreatedAt) <= staleBefore));
    }
}
