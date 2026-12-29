namespace Gateway.Application.Webhooks;

public sealed record WebhookSendRequest(
    string Url,
    string EventId,
    string Timestamp,
    string Signature,
    string RawBody);

public sealed record WebhookSendResult(bool Delivered, int? HttpStatus, string? Error);

public interface IWebhookSender
{
    Task<WebhookSendResult> SendAsync(WebhookSendRequest request, CancellationToken cancellationToken);
}
