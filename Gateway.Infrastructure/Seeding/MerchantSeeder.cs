using Gateway.Domain;
using Gateway.Infrastructure.Persistence;
using Gateway.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Gateway.Infrastructure.Seeding;

public sealed class MerchantSeeder(
    GatewayDbContext db,
    WebhookSecretProtector secretProtector,
    IConfiguration configuration)
{
    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        var merchants = configuration.GetSection("MerchantSeed:Merchants").GetChildren().ToList();
        if (merchants.Count == 0)
        {
            return;
        }

        foreach (var merchant in merchants)
        {
            var id = merchant["Id"] ?? throw new InvalidOperationException("Merchant seed Id is missing.");
            var webhookUrl = merchant["WebhookUrl"] ?? throw new InvalidOperationException("Merchant seed WebhookUrl is missing.");
            var existing = await db.Merchants.SingleOrDefaultAsync(row => row.Id == id, cancellationToken);
            if (existing is not null)
            {
                if (!string.Equals(existing.WebhookUrl, webhookUrl, StringComparison.Ordinal))
                {
                    // Compose and local runs share the database but not the merchant host name.
                    await db.Merchants
                        .Where(row => row.Id == id)
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(row => row.WebhookUrl, webhookUrl),
                            cancellationToken);
                }

                continue;
            }

            var apiKey = merchant["ApiKey"] ?? throw new InvalidOperationException("Merchant seed ApiKey is missing.");
            var webhookSecret = merchant["WebhookSecret"] ?? throw new InvalidOperationException("Merchant seed WebhookSecret is missing.");

            db.Merchants.Add(new Merchant
            {
                Id = id,
                Name = merchant["Name"] ?? id,
                ApiKeyHash = ApiKeyHasher.Hash(apiKey),
                WebhookUrl = webhookUrl,
                WebhookSecretEncrypted = secretProtector.Protect(webhookSecret),
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
