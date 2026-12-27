using Gateway.Infrastructure.Persistence;
using Gateway.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.IntegrationTests;

public sealed class MerchantSeedTests : IClassFixture<GatewayApiFactory>
{
    private readonly GatewayApiFactory _factory;

    public MerchantSeedTests(GatewayApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Startup_seeds_two_merchants_without_plaintext_api_keys()
    {
        _ = _factory.CreateClient();

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var protector = scope.ServiceProvider.GetRequiredService<WebhookSecretProtector>();

        var merchants = db.Merchants.OrderBy(merchant => merchant.Id).ToList();

        Assert.True(merchants.Count >= 2);
        Assert.All(merchants, merchant =>
        {
            Assert.False(string.IsNullOrWhiteSpace(merchant.ApiKeyHash));
            Assert.False(string.IsNullOrWhiteSpace(merchant.WebhookUrl));
            Assert.False(string.IsNullOrWhiteSpace(merchant.WebhookSecretEncrypted));
            Assert.DoesNotContain("sk_test_", merchant.ApiKeyHash, StringComparison.Ordinal);
            Assert.DoesNotContain("sk_test_merchant_a", merchant.ApiKeyHash, StringComparison.Ordinal);
            Assert.DoesNotContain("sk_test_merchant_b", merchant.ApiKeyHash, StringComparison.Ordinal);
        });

        var merchantA = merchants.Single(merchant => merchant.Id == "mch_a");
        var merchantB = merchants.Single(merchant => merchant.Id == "mch_b");

        Assert.Equal(ApiKeyHasher.Hash("sk_test_merchant_a"), merchantA.ApiKeyHash);
        Assert.Equal(ApiKeyHasher.Hash("sk_test_merchant_b"), merchantB.ApiKeyHash);
        Assert.Equal("whsec_merchant_a", protector.Unprotect(merchantA.WebhookSecretEncrypted));
        Assert.Equal("whsec_merchant_b", protector.Unprotect(merchantB.WebhookSecretEncrypted));
        Assert.NotEqual("whsec_merchant_a", merchantA.WebhookSecretEncrypted);
        Assert.NotEqual("whsec_merchant_b", merchantB.WebhookSecretEncrypted);
    }
}
