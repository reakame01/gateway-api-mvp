namespace Gateway.Application.Outbox;

public interface IMessagePublisher
{
    // Completes only after the broker has acknowledged the message.
    Task PublishAsync(string topic, string key, string payload, CancellationToken cancellationToken);
}
