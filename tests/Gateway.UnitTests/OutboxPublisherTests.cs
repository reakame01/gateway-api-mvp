using Gateway.Application.Outbox;
using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class OutboxPublisherTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);

    private readonly FakeStore _store = new();
    private readonly FakePublisher _broker = new();

    [Fact]
    public async Task Publishes_pending_messages_in_order_and_marks_them()
    {
        var first = Add("ps_1");
        var second = Add("ps_2");

        var result = await Create().PublishPendingAsync(CancellationToken.None);

        Assert.Equal(2, result.Published);
        Assert.Null(result.Failure);
        Assert.Equal(["ps_1", "ps_2"], _broker.Sent.Select(message => message.Key));
        Assert.Equal((OutboxTopics.PaymentRequested, "ps_1", first.Payload), _broker.Sent[0]);
        Assert.Equal(Now, first.PublishedAt);
        Assert.Equal(Now, second.PublishedAt);
        Assert.Equal(1, _store.Commits);
    }

    [Fact]
    public async Task Stops_on_failure_and_keeps_earlier_successes()
    {
        var first = Add("ps_1");
        var second = Add("ps_2");
        var third = Add("ps_3");
        _broker.FailOn = "ps_2";

        var result = await Create().PublishPendingAsync(CancellationToken.None);

        Assert.Equal(1, result.Published);
        Assert.NotNull(result.Failure);
        Assert.NotNull(first.PublishedAt);
        Assert.Null(second.PublishedAt);
        Assert.Null(third.PublishedAt);
        Assert.Equal(1, _store.Commits);

        _broker.FailOn = null;
        var retry = await Create().PublishPendingAsync(CancellationToken.None);

        Assert.Equal(2, retry.Published);
        Assert.Equal(["ps_1", "ps_2", "ps_3"], _broker.Sent.Select(message => message.Key));
    }

    [Fact]
    public async Task Does_not_resend_published_messages()
    {
        Add("ps_1");
        await Create().PublishPendingAsync(CancellationToken.None);

        var result = await Create().PublishPendingAsync(CancellationToken.None);

        Assert.Equal(0, result.Published);
        Assert.Single(_broker.Sent);
    }

    [Fact]
    public async Task Publishes_at_most_one_batch_per_round()
    {
        Add("ps_1");
        Add("ps_2");
        var third = Add("ps_3");

        var result = await Create(batchSize: 2).PublishPendingAsync(CancellationToken.None);

        Assert.Equal(2, result.Published);
        Assert.Null(third.PublishedAt);
    }

    [Fact]
    public async Task Empty_outbox_publishes_nothing()
    {
        var result = await Create().PublishPendingAsync(CancellationToken.None);

        Assert.Equal(new OutboxPublishResult(0, null), result);
        Assert.Empty(_broker.Sent);
    }

    [Fact]
    public async Task Shutdown_during_publishing_leaves_the_message_pending()
    {
        var message = Add("ps_1");
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create().PublishPendingAsync(shutdown.Token));

        Assert.Null(message.PublishedAt);
        Assert.Equal(0, _store.Commits);
    }

    private OutboxPublisher Create(int batchSize = 50) => new(
        _store,
        _broker,
        new OutboxSettings(TimeSpan.FromSeconds(1), batchSize, TimeSpan.FromSeconds(10)),
        new FixedClock());

    private OutboxMessage Add(string paymentId)
    {
        var message = PaymentRequestedMessage.CreateOutbox(paymentId, Now.AddSeconds(-10 + _store.Messages.Count));
        _store.Messages.Add(message);
        return message;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeStore : IOutboxStore
    {
        public List<OutboxMessage> Messages { get; } = [];

        public int Commits { get; set; }

        public Task<IOutboxBatch> LockPendingAsync(int batchSize, CancellationToken cancellationToken)
        {
            var pending = Messages.Where(message => message.PublishedAt is null).Take(batchSize).ToList();
            return Task.FromResult<IOutboxBatch>(new Batch(this, pending));
        }

        private sealed class Batch(FakeStore store, IReadOnlyList<OutboxMessage> messages) : IOutboxBatch
        {
            public IReadOnlyList<OutboxMessage> Messages => messages;

            public Task CommitAsync(CancellationToken cancellationToken)
            {
                store.Commits++;
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakePublisher : IMessagePublisher
    {
        public List<(string Topic, string Key, string Payload)> Sent { get; } = [];

        public string? FailOn { get; set; }

        public Task PublishAsync(string topic, string key, string payload, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key == FailOn)
            {
                throw new TimeoutException("broker unavailable");
            }

            Sent.Add((topic, key, payload));
            return Task.CompletedTask;
        }
    }
}
