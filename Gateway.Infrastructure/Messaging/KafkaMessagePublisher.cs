using Confluent.Kafka;
using Gateway.Application.Outbox;

namespace Gateway.Infrastructure.Messaging;

public sealed class KafkaMessagePublisher : IMessagePublisher, IDisposable
{
    private readonly IProducer<string, string> _producer;

    public KafkaMessagePublisher(KafkaSettings kafka, OutboxSettings outbox)
    {
        _producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = kafka.BootstrapServers,
            Acks = Acks.All,
            // Idempotence keeps broker-side retries from reordering or duplicating within one producer session.
            EnableIdempotence = true,
            MessageTimeoutMs = (int)outbox.PublishTimeout.TotalMilliseconds
        }).Build();
    }

    public async Task PublishAsync(string topic, string key, string payload, CancellationToken cancellationToken)
    {
        var result = await _producer.ProduceAsync(
            topic,
            new Message<string, string> { Key = key, Value = payload },
            cancellationToken);

        if (result.Status != PersistenceStatus.Persisted)
        {
            throw new InvalidOperationException($"Kafka did not persist the message for topic '{topic}'.");
        }
    }

    public void Dispose()
    {
        _producer.Dispose();
    }
}
