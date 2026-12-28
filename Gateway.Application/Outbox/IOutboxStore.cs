using Gateway.Domain;

namespace Gateway.Application.Outbox;

public interface IOutboxStore
{
    Task<IOutboxBatch> LockPendingAsync(int batchSize, CancellationToken cancellationToken);
}

public interface IOutboxBatch : IAsyncDisposable
{
    IReadOnlyList<OutboxMessage> Messages { get; }

    Task CommitAsync(CancellationToken cancellationToken);
}
