namespace Gateway.Infrastructure.Messaging;

public sealed record KafkaSettings(string BootstrapServers, string ConsumerGroupId);

public sealed record PaymentWorkerSettings(TimeSpan RetryDelay);
