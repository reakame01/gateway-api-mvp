extern alias MerchantSim;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Gateway.IntegrationTests;

public sealed class MerchantWebhookTests : IClassFixture<WebApplicationFactory<MerchantSim::Program>>
{
    private readonly WebApplicationFactory<MerchantSim::Program> _factory;

    public MerchantWebhookTests(WebApplicationFactory<MerchantSim::Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
    }

    [Fact]
    public async Task Valid_webhook_is_accepted()
    {
        var response = await PostAsync(Body("evt_ok"), "evt_ok", DateTimeOffset.UtcNow, "whsec_merchant_a");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("received").GetBoolean());
    }

    [Fact]
    public async Task Wrong_signature_is_rejected()
    {
        var response = await PostAsync(Body("evt_bad_sig"), "evt_bad_sig", DateTimeOffset.UtcNow, "whsec_wrong");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("INVALID_SIGNATURE", await CodeAsync(response));
    }

    [Fact]
    public async Task Tampered_body_is_rejected()
    {
        var body = Body("evt_tamper");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var signature = Sign("whsec_merchant_a", timestamp, body);
        var response = await SendAsync(body.Replace("order-1001", "order-9999"), "evt_tamper", timestamp, signature);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("INVALID_SIGNATURE", await CodeAsync(response));
    }

    [Fact]
    public async Task Expired_timestamp_is_rejected()
    {
        var response = await PostAsync(Body("evt_old"), "evt_old", DateTimeOffset.UtcNow.AddMinutes(-6), "whsec_merchant_a");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("TIMESTAMP_EXPIRED", await CodeAsync(response));
    }

    [Fact]
    public async Task Duplicate_event_id_is_rejected()
    {
        var first = await PostAsync(Body("evt_dup"), "evt_dup", DateTimeOffset.UtcNow, "whsec_merchant_a");
        var second = await PostAsync(Body("evt_dup"), "evt_dup", DateTimeOffset.UtcNow, "whsec_merchant_a");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("DUPLICATE_EVENT_ID", await CodeAsync(second));
    }

    [Fact]
    public async Task Missing_headers_are_rejected()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/webhooks", new StringContent(Body("evt_missing"), Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_WEBHOOK_HEADERS", await CodeAsync(response));
    }

    private async Task<HttpResponseMessage> PostAsync(string body, string eventId, DateTimeOffset sentAt, string secret)
    {
        var timestamp = sentAt.ToUnixTimeSeconds().ToString();
        return await SendAsync(body, eventId, timestamp, Sign(secret, timestamp, body));
    }

    private async Task<HttpResponseMessage> SendAsync(string body, string eventId, string timestamp, string signature)
    {
        var client = _factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Event-Id", eventId);
        request.Headers.TryAddWithoutValidation("X-Timestamp", timestamp);
        request.Headers.TryAddWithoutValidation("X-Signature", signature);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await client.SendAsync(request);
    }

    private static string Body(string eventId)
    {
        return "{\"id\":\"" + eventId + "\",\"type\":\"payment.succeeded\",\"merchantId\":\"mch_a\",\"createdAt\":\"2026-12-28T10:00:00Z\",\"data\":{\"paymentId\":\"ps_1\",\"merchantOrderId\":\"order-1001\",\"amount\":15000,\"currency\":\"THB\",\"status\":\"SUCCEEDED\"}}";
    }

    private static string Sign(string secret, string timestamp, string body)
    {
        return Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body))).ToLowerInvariant();
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("code").GetString();
    }
}
