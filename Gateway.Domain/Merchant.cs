namespace Gateway.Domain;

public sealed class Merchant
{
    public Merchant()
    {
    }

    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string ApiKeyHash { get; init; }

    public required string WebhookUrl { get; init; }

    public required string WebhookSecretEncrypted { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
