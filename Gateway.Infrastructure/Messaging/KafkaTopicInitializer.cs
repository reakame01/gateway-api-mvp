using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Gateway.Domain;

namespace Gateway.Infrastructure.Messaging;

public sealed class KafkaTopicInitializer(KafkaSettings settings)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly string[] Topics =
    [
        OutboxTopics.PaymentRequested,
        OutboxTopics.WebhookSend,
        OutboxTopics.WebhookRetry10s,
        OutboxTopics.WebhookRetry1m,
        OutboxTopics.WebhookRetry5m,
        OutboxTopics.WebhookDlq
    ];

    public async Task EnsureTopicsAsync(CancellationToken cancellationToken)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = settings.BootstrapServers
        }).Build();

        try
        {
            await admin.CreateTopicsAsync(
                Topics.Select(name => new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1 }),
                new CreateTopicsOptions { RequestTimeout = Timeout, OperationTimeout = Timeout })
                .WaitAsync(cancellationToken);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(result =>
            result.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists))
        {
            // A previous start may already have created some of the topics.
        }
    }
}
