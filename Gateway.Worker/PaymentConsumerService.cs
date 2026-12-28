using Confluent.Kafka;
using Gateway.Application.Outbox;
using Gateway.Application.Payments;
using Gateway.Domain;
using Gateway.Infrastructure.Messaging;

namespace Gateway.Worker;

public sealed class PaymentConsumerService(
    IServiceScopeFactory scopeFactory,
    KafkaSettings kafka,
    PaymentWorkerSettings settings,
    KafkaTopicInitializer topics,
    ILogger<PaymentConsumerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Consume blocks, so yield first to let the host finish starting.
        await Task.Yield();

        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = kafka.BootstrapServers,
            GroupId = kafka.ConsumerGroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            // Offsets advance only after the outcome is stored, so a crash redelivers the message.
            EnableAutoCommit = false
        }).Build();

        try
        {
            await RetryAsync(() => topics.EnsureTopicsAsync(stoppingToken), "create Kafka topics", stoppingToken);
            consumer.Subscribe(OutboxTopics.PaymentRequested);

            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string> record;
                try
                {
                    record = consumer.Consume(stoppingToken);
                }
                catch (ConsumeException ex) when (!ex.Error.IsFatal)
                {
                    logger.LogWarning("Kafka consume failed: {Reason}", ex.Error.Reason);
                    await Task.Delay(settings.RetryDelay, stoppingToken);
                    continue;
                }

                // Retry this same record in place so a later offset is never committed past it.
                await RetryAsync(() => HandleAsync(record, stoppingToken), $"process offset {record.Offset}", stoppingToken);

                stoppingToken.ThrowIfCancellationRequested();
                try
                {
                    consumer.Commit(record);
                }
                catch (KafkaException ex)
                {
                    // A lost commit only causes a redelivery, which PaymentProcessor skips safely.
                    logger.LogWarning("Could not commit offset {Offset}: {Reason}", record.Offset, ex.Error.Reason);
                }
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

    private async Task HandleAsync(ConsumeResult<string, string> record, CancellationToken cancellationToken)
    {
        var payload = record.Message.Value;
        await using var scope = scopeFactory.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<PaymentProcessor>();
        var result = await processor.ProcessAsync(payload, cancellationToken);

        var message = PaymentRequestedMessage.TryParse(payload);
        if (result == PaymentProcessingResult.Invalid)
        {
            // Log only identifiers; the raw payload is untrusted.
            logger.LogError(
                "Skipped invalid payment.requested at offset {Offset} (message {MessageId}, payment {PaymentId}).",
                record.Offset,
                message?.MessageId,
                message?.PaymentId);
            return;
        }

        logger.LogInformation(
            "Handled payment.requested {MessageId} for payment {PaymentId}: {Result}.",
            message?.MessageId,
            message?.PaymentId,
            result);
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
                // Transient failures such as an unavailable gateway_db must not drop the work.
                logger.LogWarning(ex, "Failed to {Action}; retrying in {Delay}.", description, settings.RetryDelay);
                await Task.Delay(settings.RetryDelay, cancellationToken);
            }
        }
    }
}
