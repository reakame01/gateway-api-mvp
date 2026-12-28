namespace Gateway.Application.Outbox;

public sealed record OutboxSettings(TimeSpan PollInterval, int BatchSize, TimeSpan PublishTimeout);

public sealed record OutboxPublishResult(int Published, Exception? Failure);

public sealed class OutboxPublisher(
    IOutboxStore store,
    IMessagePublisher publisher,
    OutboxSettings settings,
    TimeProvider clock)
{
    public async Task<OutboxPublishResult> PublishPendingAsync(CancellationToken cancellationToken)
    {
        // The batch keeps its row locks until commit, so no other publisher can send the same rows meanwhile.
        await using var batch = await store.LockPendingAsync(settings.BatchSize, cancellationToken);
        var published = 0;
        Exception? failure = null;

        foreach (var message in batch.Messages)
        {
            try
            {
                await publisher.PublishAsync(message.Topic, message.MessageKey, message.Payload, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Stop here to preserve order; this and later messages stay pending for the next round.
                failure = ex;
                break;
            }

            message.MarkPublished(clock.GetUtcNow());
            published++;
        }

        // Commit even after a failure so the messages already acknowledged are not sent again.
        await batch.CommitAsync(cancellationToken);
        return new OutboxPublishResult(published, failure);
    }
}
