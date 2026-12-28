using Gateway.Application.Outbox;
using Gateway.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gateway.Infrastructure.Persistence;

public sealed class EfOutboxStore(GatewayDbContext db) : IOutboxStore
{
    public async Task<IOutboxBatch> LockPendingAsync(int batchSize, CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // SKIP LOCKED keeps a second publisher from waiting on, or resending, rows already in flight.
            var messages = await db.OutboxMessages
                .FromSql($"""
                    SELECT * FROM public.outbox_messages
                    WHERE published_at IS NULL
                    ORDER BY created_at, id
                    LIMIT {batchSize}
                    FOR UPDATE SKIP LOCKED
                    """)
                .ToListAsync(cancellationToken);

            return new Batch(db, transaction, messages);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private sealed class Batch(
        GatewayDbContext db,
        IDbContextTransaction transaction,
        IReadOnlyList<OutboxMessage> messages) : IOutboxBatch
    {
        public IReadOnlyList<OutboxMessage> Messages => messages;

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            // Disposing an uncommitted transaction rolls it back and releases the locks.
            await transaction.DisposeAsync();
            db.ChangeTracker.Clear();
        }
    }
}
