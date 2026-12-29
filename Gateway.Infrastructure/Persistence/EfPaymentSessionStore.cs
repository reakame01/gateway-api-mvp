using Gateway.Application.PaymentSessions;
using Gateway.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gateway.Infrastructure.Persistence;

public sealed class EfPaymentSessionStore(GatewayDbContext db) : IPaymentSessionStore
{
    public async Task AddCreatedAsync(
        PaymentSession session,
        PaymentEvent createdEvent,
        IdempotencyKey? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.PaymentSessions.Add(session);
        db.PaymentEvents.Add(createdEvent);
        if (idempotencyKey is not null)
        {
            db.IdempotencyKeys.Add(idempotencyKey);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw new IdempotencyConflictException();
        }
    }

    public Task<PaymentSession?> GetByIdAsync(string id, CancellationToken cancellationToken)
    {
        // Load detached rows so a concurrent winner is visible on the next read.
        return db.PaymentSessions
            .AsNoTracking()
            .SingleOrDefaultAsync(session => session.Id == id, cancellationToken);
    }

    public async Task<bool> TrySaveStatusChangeAsync(
        string sessionId,
        PaymentStatus fromStatus,
        PaymentStatus toStatus,
        DateTimeOffset now,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Only one request may leave CREATED. Cancel also requires the session to still be unexpired.
        var updated = toStatus == PaymentStatus.CANCELLED
            ? await db.PaymentSessions
                .Where(session =>
                    session.Id == sessionId
                    && session.Status == fromStatus
                    && session.ExpiresAt > now)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(session => session.Status, toStatus),
                    cancellationToken)
            : await db.PaymentSessions
                .Where(session =>
                    session.Id == sessionId
                    && session.Status == fromStatus
                    && session.ExpiresAt <= now)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(session => session.Status, toStatus),
                    cancellationToken);

        if (updated == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        db.PaymentEvents.Add(paymentEvent);
        if (toStatus == PaymentStatus.EXPIRED)
        {
            // Expiry writes the webhook in the same transaction as the status change.
            var writer = new PaymentOutcomeWriter(db);
            var stored = await writer.LoadAsync(sessionId, cancellationToken);
            await writer.WriteAsync(stored, paymentEvent.CreatedAt, cancellationToken);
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

        return true;
    }

    public Task<IdempotencyKey?> GetIdempotencyKeyAsync(
        string merchantId,
        string key,
        CancellationToken cancellationToken)
    {
        return db.IdempotencyKeys.SingleOrDefaultAsync(
            row => row.MerchantId == merchantId && row.Key == key,
            cancellationToken);
    }

    public async Task<IReadOnlyList<PaymentEvent>> ListEventsAsync(string paymentId, CancellationToken cancellationToken)
    {
        return await db.PaymentEvents
            .Where(paymentEvent => paymentEvent.PaymentId == paymentId)
            .OrderBy(paymentEvent => paymentEvent.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException postgres
            && postgres.SqlState == PostgresErrorCodes.UniqueViolation;
    }
}
