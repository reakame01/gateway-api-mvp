using Confluent.Kafka;
using Gateway.Application.Outbox;
using Gateway.Application.Webhooks;
using Gateway.Domain;
using Gateway.Infrastructure.Messaging;

namespace Gateway.Worker;

public sealed class WebhookConsumerService(
    IServiceScopeFactory scopeFactory,
    KafkaSettings kafka,
    WebhookSettings settings,
    PaymentWorkerSettings paymentSettings,
    KafkaTopicInitializer topics,
    TimeProvider clock,
    ILogger<WebhookConsumerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        await RetryAsync(() => topics.EnsureTopicsAsync(stoppingToken), "create Kafka topics", stoppingToken);

        var loops = WebhookSettings.ConsumeTopics.Select(topic => ConsumeTopicAsync(topic, stoppingToken));
        await Task.WhenAll(loops);
    }

    private async Task ConsumeTopicAsync(string topic, CancellationToken stoppingToken)
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = kafka.BootstrapServers,
            GroupId = $"{settings.ConsumerGroupId}-{topic}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            // Offsets advance only after delivery or the next topic is acknowledged.
            EnableAutoCommit = false
        }).Build();

        try
        {
            consumer.Subscribe(topic);
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? record;
                try
                {
                    record = consumer.Consume(stoppingToken);
                }
                catch (ConsumeException ex) when (!ex.Error.IsFatal)
                {
                    logger.LogWarning("Kafka consume failed on {Topic}: {Reason}", topic, ex.Error.Reason);
                    await Task.Delay(paymentSettings.RetryDelay, stoppingToken);
                    continue;
                }

                var message = WebhookSendMessage.TryParse(record.Message.Value);
                if (message is not null && clock.GetUtcNow() < message.NotBefore)
                {
                    await WaitUntilAsync(consumer, record, message.NotBefore, stoppingToken);
                    continue;
                }

                await HandleAsync(consumer, record, topic, stoppingToken);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Leave any in-flight offset uncommitted for the next start.
        }
        finally
        {
            consumer.Close();
        }
    }

    private async Task WaitUntilAsync(
        IConsumer<string, string> consumer,
        ConsumeResult<string, string> record,
        DateTimeOffset notBefore,
        CancellationToken stoppingToken)
    {
        // Seek back and pause so this consumer stays in the group without delivering early.
        consumer.Seek(record.TopicPartitionOffset);
        consumer.Pause([record.TopicPartition]);
        try
        {
            while (!stoppingToken.IsCancellationRequested && clock.GetUtcNow() < notBefore)
            {
                consumer.Consume(TimeSpan.FromMilliseconds(200));
            }
        }
        finally
        {
            consumer.Resume([record.TopicPartition]);
        }

        await Task.CompletedTask;
    }

    private async Task HandleAsync(
        IConsumer<string, string> consumer,
        ConsumeResult<string, string> record,
        string topic,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<WebhookProcessor>();

        // Load and send may fail before the merchant is contacted; retry that step only.
        WebhookProcessResult? processed = null;
        await RetryAsync(
            async () => processed = await processor.ProcessAsync(record.Message.Value, topic, cancellationToken),
            $"process {topic} offset {record.Offset}",
            cancellationToken);
        var result = processed!;

        if (result.Outcome is WebhookProcessOutcome.Invalid)
        {
            logger.LogError("Skipped invalid webhook message on {Topic} at offset {Offset}.", topic, record.Offset);
        }
        else if (result.Outcome is WebhookProcessOutcome.Failed)
        {
            await ForwardFailureAsync(scope.ServiceProvider, result, cancellationToken);
        }
        else
        {
            logger.LogInformation(
                "Handled webhook {EventId} from {Topic}: {Result}.",
                result.EventId,
                topic,
                result.Outcome);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await RetryAsync(
            () =>
            {
                consumer.Commit(record);
                return Task.CompletedTask;
            },
            $"commit {topic} offset {record.Offset}",
            cancellationToken);
    }

    private async Task ForwardFailureAsync(
        IServiceProvider services,
        WebhookProcessResult result,
        CancellationToken cancellationToken)
    {
        if (result.NextTopic is null || result.EventId is null)
        {
            throw new InvalidOperationException("Webhook failure is missing the next topic.");
        }

        var publisher = services.GetRequiredService<IMessagePublisher>();
        var payload = result.NextTopic == OutboxTopics.WebhookDlq
            ? WebhookMessages.SerializeDeadLetter(result.EventId, result.FailedAt ?? clock.GetUtcNow(), result.LastError ?? "NETWORK_ERROR")
            : WebhookMessages.SerializeSend(result.EventId, result.NotBefore ?? clock.GetUtcNow());

        // Retry only the produce in this process so a broker blip does not post the webhook again.
        await RetryAsync(
            () => publisher.PublishAsync(result.NextTopic, result.EventId, payload, cancellationToken),
            $"produce {result.NextTopic}",
            cancellationToken);

        if (result.NextTopic == OutboxTopics.WebhookDlq)
        {
            await RetryAsync(
                () => services.GetRequiredService<IWebhookStore>().MarkDeadLetteredAsync(result.EventId, cancellationToken),
                $"mark {result.EventId} dead-lettered",
                cancellationToken);
        }
    }

    private async Task RetryAsync(Func<Task> action, string description, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Failed to {Action}; retrying in {Delay}.", description, paymentSettings.RetryDelay);
                await Task.Delay(paymentSettings.RetryDelay, cancellationToken);
            }
        }
    }
}
