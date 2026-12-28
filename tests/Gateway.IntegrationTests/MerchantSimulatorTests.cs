extern alias MerchantSim;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Gateway.IntegrationTests;

public sealed class MerchantSimulatorTests : IClassFixture<WebApplicationFactory<MerchantSim::Program>>
{
    private readonly WebApplicationFactory<MerchantSim::Program> _factory;

    public MerchantSimulatorTests(WebApplicationFactory<MerchantSim::Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Result_returns_a_static_html_page()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/result");
        var forged = await client.GetStringAsync("/result?status=SUCCEEDED");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("merchant simulator", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(html, forged);
    }
}
