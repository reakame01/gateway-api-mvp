using System.Text.Json;
using Gateway.Domain;

namespace Gateway.Application.Outbox;

// Carries only identifiers; the worker reads the amount and account from gateway_db.
public sealed record PaymentRequestedMessage(string MessageId, string PaymentId, DateTimeOffset OccurredAt)
{
    public static OutboxMessage CreateOutbox(string paymentId, DateTimeOffset now)
    {
        var message = new PaymentRequestedMessage($"ob_{Guid.NewGuid():N}", paymentId, now);
        return new OutboxMessage
        {
            Id = message.MessageId,
            Topic = OutboxTopics.PaymentRequested,
            MessageKey = paymentId,
            Payload = JsonSerializer.Serialize(message, JsonSerializerOptions.Web),
            CreatedAt = now
        };
    }

    public static PaymentRequestedMessage? TryParse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            var message = JsonSerializer.Deserialize<PaymentRequestedMessage>(payload, JsonSerializerOptions.Web);
            // PostgreSQL rejects NUL in text, which would otherwise be retried forever as a DB failure.
            return string.IsNullOrWhiteSpace(message?.PaymentId) || message.PaymentId.Contains('\0')
                ? null
                : message;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
