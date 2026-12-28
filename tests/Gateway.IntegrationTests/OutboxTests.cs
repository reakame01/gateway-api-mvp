using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gateway.Application.Checkout;
using Gateway.Application.Outbox;
using Gateway.Domain;
using Gateway.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.IntegrationTests;

[Collection(PaymentWorkerCollection.Name)]
public sealed class OutboxTests(PaymentWorkerFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => fixture.ResetAsync();

    [Fact]
    public async Task Outbox_table_has_the_expected_columns()
    {
        var columns = await fixture.WithDbAsync(db => db.Database.SqlQueryRaw<string>(
            """
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'outbox_messages'
            ORDER BY column_name
            """).ToListAsync());

        Assert.Equal(
            [
                "created_at:timestamp with time zone:NO",
                "id:character varying:NO",
                "message_key:character varying:NO",
                "payload:jsonb:NO",
                "published_at:timestamp with time zone:YES",
                "topic:character varying:NO"
            ],
            columns);
    }

    [Fact]
    public async Task Confirm_writes_one_pending_payment_requested_message()
    {
        var (id, token) = await fixture.CreateSessionAsync();

        var response = await fixture.ConfirmAsync(token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PROCESSING", body.GetProperty("status").GetString());
        var message = Assert.Single(await fixture.LoadOutboxAsync(id));
        Assert.Equal(OutboxTopics.PaymentRequested, message.Topic);
        Assert.Null(message.PublishedAt);
        var payload = PaymentRequestedMessage.TryParse(message.Payload)!;
        Assert.Equal(message.Id, payload.MessageId);
        Assert.Equal(id, payload.PaymentId);
        Assert.False(fixture.BankCalls.ContainsKey(id));
        Assert.False(fixture.Gateway.BankCalls.ContainsKey(id));
    }

    [Fact]
    public async Task Failed_outbox_write_rolls_back_the_confirm()
    {
        var (id, _) = await fixture.CreateSessionAsync();
        var now = DateTimeOffset.UtcNow;
        var message = PaymentRequestedMessage.CreateOutbox(id, now);
        await fixture.WithDbAsync(async db =>
        {
            db.OutboxMessages.Add(new OutboxMessage
            {
                Id = message.Id,
                Topic = message.Topic,
                MessageKey = message.MessageKey,
                Payload = message.Payload,
                CreatedAt = now
            });
            return await db.SaveChangesAsync();
        });

        await using var scope = fixture.Gateway.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICheckoutStore>();
        var session = (await store.GetByIdAsync(id, CancellationToken.None))!;
        session.StartProcessing("1000000001");
        var started = PaymentEvent.Transitioned($"pe_{Guid.NewGuid():N}", id, PaymentStatus.CREATED, PaymentStatus.PROCESSING, now);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            store.TryStartProcessingAsync(session, now, started, message, CancellationToken.None));

        var stored = await fixture.LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.CREATED, stored.Status);
        Assert.Null(stored.PayerAccount);
        Assert.Empty(await fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Concurrent_confirms_write_one_outbox_message()
    {
        var (id, token) = await fixture.CreateSessionAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => fixture.ConfirmAsync(token)));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(await fixture.LoadOutboxAsync(id));
    }

    [Fact]
    public async Task Rejected_confirms_write_no_outbox_message()
    {
        var (id, token) = await fixture.CreateSessionAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await fixture.ConfirmAsync(token, otp: "000000")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await fixture.ConfirmAsync(token, "9999999999")).StatusCode);
        await fixture.WithDbAsync(db => db.PaymentSessions
            .Where(session => session.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.Conflict, (await fixture.ConfirmAsync(token)).StatusCode);

        Assert.Empty(await fixture.LoadOutboxAsync(id));
    }

    [Fact]
    public async Task Publisher_sends_to_kafka_once_and_marks_the_message()
    {
        var (id, _) = await fixture.ConfirmNewSessionAsync();

        var first = await PublishAsync();
        var second = await PublishAsync();

        Assert.Equal(1, first.Published);
        Assert.Null(first.Failure);
        Assert.Equal(0, second.Published);
        Assert.NotNull(Assert.Single(await fixture.LoadOutboxAsync(id)).PublishedAt);
        var sent = Assert.Single(fixture.ReadTopic(), message => message.Key == id);
        Assert.Equal(id, PaymentRequestedMessage.TryParse(sent.Value)!.PaymentId);
    }

    [Fact]
    public async Task Unreachable_kafka_leaves_the_message_pending_until_the_next_round()
    {
        var (id, _) = await fixture.ConfirmNewSessionAsync();
        using var unreachable = new KafkaMessagePublisher(
            new KafkaSettings("127.0.0.1:1", PaymentWorkerFixture.ConsumerGroupId),
            new OutboxSettings(TimeSpan.FromSeconds(1), 50, TimeSpan.FromSeconds(1)));

        var failed = await PublishAsync(unreachable);

        Assert.Equal(0, failed.Published);
        Assert.NotNull(failed.Failure);
        Assert.Null(Assert.Single(await fixture.LoadOutboxAsync(id)).PublishedAt);

        var retried = await PublishAsync();

        Assert.Equal(1, retried.Published);
        Assert.NotNull(Assert.Single(await fixture.LoadOutboxAsync(id)).PublishedAt);
        Assert.Single(fixture.ReadTopic(), message => message.Key == id);
    }

    [Fact]
    public async Task Locked_messages_are_skipped_by_another_publisher()
    {
        var (firstId, _) = await fixture.ConfirmNewSessionAsync();
        var (secondId, _) = await fixture.ConfirmNewSessionAsync();
        await using var firstScope = fixture.Gateway.Services.CreateAsyncScope();
        await using var secondScope = fixture.Gateway.Services.CreateAsyncScope();

        await using var first = await firstScope.ServiceProvider.GetRequiredService<IOutboxStore>()
            .LockPendingAsync(1, CancellationToken.None);
        await using var second = await secondScope.ServiceProvider.GetRequiredService<IOutboxStore>()
            .LockPendingAsync(10, CancellationToken.None);

        Assert.Equal(firstId, Assert.Single(first.Messages).MessageKey);
        Assert.Equal(secondId, Assert.Single(second.Messages).MessageKey);
    }

    private async Task<OutboxPublishResult> PublishAsync(IMessagePublisher? broker = null)
    {
        using var host = fixture.BuildWorker();
        await using var scope = host.Services.CreateAsyncScope();
        var publisher = broker is null
            ? scope.ServiceProvider.GetRequiredService<OutboxPublisher>()
            : ActivatorUtilities.CreateInstance<OutboxPublisher>(scope.ServiceProvider, broker);
        return await publisher.PublishPendingAsync(CancellationToken.None);
    }
}
