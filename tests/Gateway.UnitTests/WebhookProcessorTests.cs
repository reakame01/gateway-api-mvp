using Gateway.Application.Webhooks;
using Gateway.Domain;

namespace Gateway.UnitTests;

public sealed class WebhookProcessorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly WebhookSettings Settings = new(
        true,
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        "webhook-worker");

    [Fact]
    public void Signature_is_lowercase_hex_of_timestamp_and_raw_body()
    {
        var signature = WebhookSignature.Compute("whsec_merchant_a", "1790000000", """{"id":"evt_1"}""");

        Assert.Equal(64, signature.Length);
        Assert.Equal(signature, signature.ToLowerInvariant());
        Assert.True(WebhookSignature.Matches("whsec_merchant_a", "1790000000", """{"id":"evt_1"}""", signature));
        Assert.False(WebhookSignature.Matches("whsec_merchant_a", "1790000000", """{"id":"evt_2"}""", signature));
    }

    [Fact]
    public async Task Successful_delivery_records_attempt_and_marks_delivered()
    {
        var store = new FakeStore();
        var sender = new FakeSender { Result = new WebhookSendResult(true, 200, null) };
        var processor = Processor(store, sender);

        var result = await processor.ProcessAsync(Payload(), OutboxTopics.WebhookSend, CancellationToken.None);

        Assert.Equal(WebhookProcessOutcome.Delivered, result.Outcome);
        Assert.True(store.Delivered);
        Assert.Equal(200, Assert.Single(store.Attempts).HttpStatus);
        Assert.Equal(Now.ToUnixTimeSeconds().ToString(), sender.Last!.Timestamp);
        Assert.True(WebhookSignature.Matches("whsec_merchant_a", sender.Last.Timestamp, store.Delivery.Payload, sender.Last.Signature));
    }

    [Fact]
    public async Task Failed_delivery_from_send_topic_goes_to_retry_10s()
    {
        var store = new FakeStore();
        var sender = new FakeSender { Result = new WebhookSendResult(false, 503, "HTTP_503") };
        var processor = Processor(store, sender);

        var result = await processor.ProcessAsync(Payload(), OutboxTopics.WebhookSend, CancellationToken.None);

        Assert.Equal(WebhookProcessOutcome.Failed, result.Outcome);
        Assert.Equal(OutboxTopics.WebhookRetry10s, result.NextTopic);
        Assert.Equal(Now.AddSeconds(10), result.NotBefore);
        Assert.False(store.Delivered);
        Assert.Equal("HTTP_503", Assert.Single(store.Attempts).Error);
    }

    [Theory]
    [InlineData(OutboxTopics.WebhookRetry10s, OutboxTopics.WebhookRetry1m, 60)]
    [InlineData(OutboxTopics.WebhookRetry1m, OutboxTopics.WebhookRetry5m, 300)]
    public async Task Later_failures_use_the_next_retry_topic(string current, string next, int delaySeconds)
    {
        var processor = Processor(new FakeStore(), new FakeSender { Result = new WebhookSendResult(false, null, "TIMEOUT") });

        var result = await processor.ProcessAsync(Payload(), current, CancellationToken.None);

        Assert.Equal(next, result.NextTopic);
        Assert.Equal(Now.AddSeconds(delaySeconds), result.NotBefore);
    }

    [Fact]
    public async Task Failure_on_the_last_retry_goes_to_the_dlq()
    {
        var processor = Processor(new FakeStore(), new FakeSender { Result = new WebhookSendResult(false, null, "NETWORK_ERROR") });

        var result = await processor.ProcessAsync(Payload(), OutboxTopics.WebhookRetry5m, CancellationToken.None);

        Assert.Equal(OutboxTopics.WebhookDlq, result.NextTopic);
        Assert.Null(result.NotBefore);
        Assert.Equal("NETWORK_ERROR", result.LastError);
    }

    [Theory]
    [InlineData(WebhookEventStatus.DELIVERED)]
    [InlineData(WebhookEventStatus.DEAD_LETTERED)]
    public async Task Finished_event_is_skipped(WebhookEventStatus status)
    {
        var store = new FakeStore { Status = status };
        var sender = new FakeSender();
        var processor = Processor(store, sender);

        var result = await processor.ProcessAsync(Payload(), OutboxTopics.WebhookSend, CancellationToken.None);

        Assert.Equal(WebhookProcessOutcome.Skipped, result.Outcome);
        Assert.Null(sender.Last);
        Assert.Empty(store.Attempts);
    }

    [Fact]
    public async Task Missing_event_is_invalid()
    {
        var store = new FakeStore { Missing = true };
        var processor = Processor(store, new FakeSender());

        var result = await processor.ProcessAsync(Payload(), OutboxTopics.WebhookSend, CancellationToken.None);

        Assert.Equal(WebhookProcessOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task Unreadable_payload_is_invalid()
    {
        var processor = Processor(new FakeStore(), new FakeSender());

        var result = await processor.ProcessAsync("{", OutboxTopics.WebhookSend, CancellationToken.None);

        Assert.Equal(WebhookProcessOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task Resend_accepts_finished_owned_event()
    {
        var store = new FakeStore { Status = WebhookEventStatus.DELIVERED };
        var service = new WebhookResendService(store, new FixedClock(Now));

        var result = await service.ResendAsync("mch_a", "evt_1", CancellationToken.None);

        Assert.Equal(202, result.StatusCode);
        Assert.Contains("\"status\":\"PENDING\"", result.Body);
        Assert.Equal(1, store.ResendCalls);
    }

    [Fact]
    public async Task Resend_hides_another_merchant_event()
    {
        var store = new FakeStore { Status = WebhookEventStatus.DELIVERED };
        var service = new WebhookResendService(store, new FixedClock(Now));

        var result = await service.ResendAsync("mch_b", "evt_1", CancellationToken.None);

        Assert.Equal(404, result.StatusCode);
        Assert.Equal("WEBHOOK_EVENT_NOT_FOUND", result.Code);
        Assert.Equal(0, store.ResendCalls);
    }

    [Fact]
    public async Task Resend_rejects_pending_event()
    {
        var store = new FakeStore { Status = WebhookEventStatus.PENDING, ResendSucceeds = false };
        var service = new WebhookResendService(store, new FixedClock(Now));

        var result = await service.ResendAsync("mch_a", "evt_1", CancellationToken.None);

        Assert.Equal(409, result.StatusCode);
        Assert.Equal("WEBHOOK_EVENT_IN_PROGRESS", result.Code);
    }

    private static WebhookProcessor Processor(FakeStore store, FakeSender sender)
    {
        return new WebhookProcessor(store, sender, Settings, new FixedClock(Now));
    }

    private static string Payload() => WebhookMessages.SerializeSend("evt_1", Now);

    private sealed class FakeStore : IWebhookStore
    {
        public WebhookDelivery Delivery { get; } = new(
            "evt_1",
            "ps_1",
            WebhookEventStatus.PENDING,
            """{"id":"evt_1","type":"payment.succeeded"}""",
            "http://merchant.test/webhooks",
            "whsec_merchant_a");

        public WebhookEventStatus Status { get; set; } = WebhookEventStatus.PENDING;

        public List<WebhookAttemptRecord> Attempts { get; } = [];

        public bool Delivered { get; private set; }

        public int ResendCalls { get; private set; }

        public bool ResendSucceeds { get; set; } = true;

        public bool Missing { get; set; }

        public Task<WebhookDelivery?> GetDeliveryAsync(string eventId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Missing ? null : Delivery with { Status = Status });
        }

        public Task RecordAttemptAsync(
            string eventId,
            WebhookAttemptRecord attempt,
            bool delivered,
            DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            Attempts.Add(attempt);
            Delivered = delivered;
            if (delivered)
            {
                Status = WebhookEventStatus.DELIVERED;
            }

            return Task.CompletedTask;
        }

        public Task MarkDeadLetteredAsync(string eventId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<WebhookEventSnapshot?> FindOwnedAsync(string merchantId, string eventId, CancellationToken cancellationToken)
        {
            if (merchantId != "mch_a" || eventId != "evt_1")
            {
                return Task.FromResult<WebhookEventSnapshot?>(null);
            }

            return Task.FromResult<WebhookEventSnapshot?>(new WebhookEventSnapshot("evt_1", "ps_1", "payment.succeeded", Status));
        }

        public Task<bool> TryResendAsync(string eventId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            ResendCalls++;
            return Task.FromResult(ResendSucceeds);
        }
    }

    private sealed class FakeSender : IWebhookSender
    {
        public WebhookSendResult Result { get; set; } = new(true, 200, null);

        public WebhookSendRequest? Last { get; private set; }

        public Task<WebhookSendResult> SendAsync(WebhookSendRequest request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(Result);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
