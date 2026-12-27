using System.Net;

namespace Gateway.IntegrationTests;

public sealed class HealthEndpointTests : IClassFixture<GatewayApiFactory>
{
    private readonly GatewayApiFactory _factory;

    public HealthEndpointTests(GatewayApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Health_returns_ok_when_gateway_database_is_ready()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
