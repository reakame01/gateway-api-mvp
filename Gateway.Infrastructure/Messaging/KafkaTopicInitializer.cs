using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Gateway.Domain;

namespace Gateway.Infrastructure.Messaging;

public sealed class KafkaTopicInitializer(KafkaSettings settings)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task EnsureTopicsAsync(CancellationToken cancellationToken)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = settings.BootstrapServers
        }).Build();

        try
        {
            await admin.CreateTopicsAsync(
                [new TopicSpecification { Name = OutboxTopics.PaymentRequested, NumPartitions = 1, ReplicationFactor = 1 }],
                new CreateTopicsOptions { RequestTimeout = Timeout, OperationTimeout = Timeout })
                .WaitAsync(cancellationToken);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(result => result.Error.Code == ErrorCode.TopicAlreadyExists))
        {
            // Another start already created the topic.
        }
    }
}
