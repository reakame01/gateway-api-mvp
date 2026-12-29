using System.Text.Json;
using Gateway.Domain;

namespace Gateway.Application.Webhooks;

public sealed record WebhookSendMessage(string EventId, DateTimeOffset NotBefore)
{
    public static WebhookSendMessage? TryParse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            var message = JsonSerializer.Deserialize<WebhookSendMessage>(payload, JsonSerializerOptions.Web);
            return string.IsNullOrWhiteSpace(message?.EventId) || message.EventId.Contains('\0')
                ? null
                : message;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed record WebhookDeadLetterMessage(string EventId, DateTimeOffset FailedAt, string LastError);

public static class WebhookMessages
{
    public static string CreatePayload(WebhookEvent webhookEvent, PaymentSession session)
    {
        return JsonSerializer.Serialize(
            new
            {
                id = webhookEvent.Id,
                type = webhookEvent.Type,
                merchantId = session.MerchantId,
                createdAt = webhookEvent.CreatedAt.UtcDateTime,
                data = new
                {
                    paymentId = session.Id,
                    merchantOrderId = session.MerchantOrderId,
                    amount = session.Amount,
                    currency = session.Currency,
                    status = session.Status.ToString()
                }
            },
            JsonSerializerOptions.Web);
    }

    public static OutboxMessage CreateSendOutbox(string eventId, DateTimeOffset now)
    {
        var message = new WebhookSendMessage(eventId, now);
        return new OutboxMessage
        {
            Id = $"ob_{Guid.NewGuid():N}",
            Topic = OutboxTopics.WebhookSend,
            MessageKey = eventId,
            Payload = JsonSerializer.Serialize(message, JsonSerializerOptions.Web),
            CreatedAt = now
        };
    }

    public static string SerializeSend(string eventId, DateTimeOffset notBefore)
    {
        return JsonSerializer.Serialize(new WebhookSendMessage(eventId, notBefore), JsonSerializerOptions.Web);
    }

    public static string SerializeDeadLetter(string eventId, DateTimeOffset failedAt, string lastError)
    {
        return JsonSerializer.Serialize(
            new WebhookDeadLetterMessage(eventId, failedAt, lastError),
            JsonSerializerOptions.Web);
    }
}
