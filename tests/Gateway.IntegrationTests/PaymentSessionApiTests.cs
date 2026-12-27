using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Gateway.Domain;
using Gateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.IntegrationTests;

public sealed class PaymentSessionApiTests : IClassFixture<GatewayApiFactory>
{
    private readonly GatewayApiFactory _factory;

    public PaymentSessionApiTests(GatewayApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Create_without_api_key_returns_401_and_does_not_create_session()
    {
        var client = _factory.CreateClient();
        var before = await CountSessionsAsync();

        var response = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("UNAUTHORIZED", error?.Code);
        Assert.Equal(before, await CountSessionsAsync());
    }

    [Fact]
    public async Task Create_with_wrong_api_key_returns_401()
    {
        var client = AuthorizedClient("sk_test_wrong");

        var response = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Create_and_get_return_created_session_for_the_owner()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());

        var created = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<CreateBody>();
        Assert.NotNull(createdBody);
        Assert.Equal("CREATED", createdBody.Status);
        Assert.Contains("/checkout/", createdBody.CheckoutUrl);
        Assert.DoesNotContain(createdBody.Id, createdBody.CheckoutUrl);

        var fetched = await client.GetAsync($"/v1/payment-sessions/{createdBody.Id}");
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        var fetchedBody = await fetched.Content.ReadFromJsonAsync<DetailBody>();
        Assert.Equal(15000, fetchedBody?.Amount);
        Assert.Equal("order-1001", fetchedBody?.MerchantOrderId);
        Assert.DoesNotContain("checkout_token", await fetched.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Merchant_b_cannot_read_or_cancel_merchant_a_session()
    {
        var merchantA = AuthorizedClient("sk_test_merchant_a");
        merchantA.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());
        var created = await merchantA.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        var createdBody = await created.Content.ReadFromJsonAsync<CreateBody>();

        var merchantB = AuthorizedClient("sk_test_merchant_b");
        var get = await merchantB.GetAsync($"/v1/payment-sessions/{createdBody!.Id}");
        var cancel = await merchantB.PostAsync($"/v1/payment-sessions/{createdBody.Id}/cancel", null);

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, cancel.StatusCode);
    }

    [Fact]
    public async Task Replay_same_idempotency_key_returns_the_same_session()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        var key = UniqueKey();
        client.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var first = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        var second = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        var firstBody = await first.Content.ReadAsStringAsync();
        var secondBody = await second.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(firstBody, secondBody);
    }

    [Fact]
    public async Task Reused_idempotency_key_with_different_amount_returns_409()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());
        await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());

        var conflict = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody() with { Amount = 16000 });

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var error = await conflict.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", error?.Code);
    }

    [Fact]
    public async Task Twenty_concurrent_creates_with_the_same_key_create_one_session()
    {
        var key = UniqueKey();
        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            var client = AuthorizedClient("sk_test_merchant_a");
            client.DefaultRequestHeaders.Add("Idempotency-Key", key);
            var response = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
            var body = await response.Content.ReadFromJsonAsync<CreateBody>();
            return body!.Id;
        });

        var ids = await Task.WhenAll(tasks);

        Assert.Single(ids.Distinct());
        Assert.Equal(1, await CountSessionsByIdAsync(ids[0]));
    }

    [Fact]
    public async Task Cancel_created_session_and_reject_second_cancel()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());
        var created = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        var createdBody = await created.Content.ReadFromJsonAsync<CreateBody>();

        var cancelled = await client.PostAsync($"/v1/payment-sessions/{createdBody!.Id}/cancel", null);
        var cancelledBody = await cancelled.Content.ReadFromJsonAsync<DetailBody>();
        var second = await client.PostAsync($"/v1/payment-sessions/{createdBody.Id}/cancel", null);

        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal("CANCELLED", cancelledBody?.Status);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var events = await db.PaymentEvents
            .Where(paymentEvent => paymentEvent.PaymentId == createdBody.Id)
            .OrderBy(paymentEvent => paymentEvent.CreatedAt)
            .ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.Null(events[0].FromStatus);
        Assert.Equal("CREATED", events[1].FromStatus?.ToString());
        Assert.Equal("CANCELLED", events[1].ToStatus.ToString());
    }

    [Fact]
    public async Task Create_ignores_webhook_url_from_the_request()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());

        var response = await client.PostAsync(
            "/v1/payment-sessions",
            new StringContent(
                """
                {
                  "merchantOrderId": "order-1001",
                  "amount": 15000,
                  "currency": "THB",
                  "returnUrl": "http://localhost:4000/result",
                  "webhookUrl": "http://evil.example/hook"
                }
                """,
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var merchant = await db.Merchants.SingleAsync(row => row.Id == "mch_a");
        Assert.Equal("http://localhost:4000/webhooks", merchant.WebhookUrl);
    }

    [Fact]
    public async Task Create_without_idempotency_key_returns_400()
    {
        var client = AuthorizedClient("sk_test_merchant_a");

        var response = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", error?.Code);
    }

    [Fact]
    public async Task Get_expires_created_session_after_expires_at()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());
        var created = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        var createdBody = await created.Content.ReadFromJsonAsync<CreateBody>();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
            await db.PaymentSessions
                .Where(session => session.Id == createdBody!.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    session => session.ExpiresAt,
                    DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        var fetched = await client.GetAsync($"/v1/payment-sessions/{createdBody!.Id}");
        var fetchedBody = await fetched.Content.ReadFromJsonAsync<DetailBody>();
        var cancel = await client.PostAsync($"/v1/payment-sessions/{createdBody.Id}/cancel", null);

        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        Assert.Equal("EXPIRED", fetchedBody?.Status);
        Assert.Equal(HttpStatusCode.Conflict, cancel.StatusCode);
    }

    [Fact]
    public async Task Concurrent_cancels_succeed_once_and_write_one_cancelled_event()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());
        var created = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        var createdBody = await created.Content.ReadFromJsonAsync<CreateBody>();
        Assert.NotNull(createdBody);

        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            var cancelClient = AuthorizedClient("sk_test_merchant_a");
            return await cancelClient.PostAsync($"/v1/payment-sessions/{createdBody.Id}/cancel", null);
        });
        var responses = await Task.WhenAll(tasks);

        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.Equal(19, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var session = await db.PaymentSessions.SingleAsync(row => row.Id == createdBody!.Id);
        var cancelledEvents = await db.PaymentEvents.CountAsync(paymentEvent =>
            paymentEvent.PaymentId == createdBody.Id && paymentEvent.ToStatus == PaymentStatus.CANCELLED);

        Assert.Equal(PaymentStatus.CANCELLED, session.Status);
        Assert.Equal(1, cancelledEvents);
    }

    [Fact]
    public async Task Concurrent_gets_after_expiry_write_one_expired_event()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());
        var created = await client.PostAsJsonAsync("/v1/payment-sessions", ValidBody());
        var createdBody = await created.Content.ReadFromJsonAsync<CreateBody>();
        Assert.NotNull(createdBody);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
            await db.PaymentSessions
                .Where(session => session.Id == createdBody.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(
                    session => session.ExpiresAt,
                    DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            var getClient = AuthorizedClient("sk_test_merchant_a");
            var response = await getClient.GetAsync($"/v1/payment-sessions/{createdBody.Id}");
            var body = await response.Content.ReadFromJsonAsync<DetailBody>();
            return (response.StatusCode, body?.Status);
        });
        var results = await Task.WhenAll(tasks);

        Assert.All(results, result =>
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("EXPIRED", result.Status);
        });

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var expiredEvents = await verifyDb.PaymentEvents.CountAsync(paymentEvent =>
            paymentEvent.PaymentId == createdBody.Id && paymentEvent.ToStatus == PaymentStatus.EXPIRED);

        Assert.Equal(1, expiredEvents);
    }

    [Fact]
    public async Task Create_rejects_decimal_amount()
    {
        var client = AuthorizedClient("sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", UniqueKey());

        var response = await client.PostAsync(
            "/v1/payment-sessions",
            new StringContent(
                """
                {
                  "merchantOrderId": "order-1001",
                  "amount": 15000.5,
                  "currency": "THB",
                  "returnUrl": "http://localhost:4000/result"
                }
                """,
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal("INVALID_AMOUNT", error?.Code);
    }

    private HttpClient AuthorizedClient(string apiKey)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private async Task<int> CountSessionsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        return await db.PaymentSessions.CountAsync();
    }

    private async Task<int> CountSessionsByIdAsync(string id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        return await db.PaymentSessions.CountAsync(session => session.Id == id);
    }

    private static string UniqueKey() => $"key-{Guid.NewGuid():N}";

    private static CreateRequest ValidBody() => new("order-1001", 15000, "THB", "http://localhost:4000/result");

    private sealed record CreateRequest(string MerchantOrderId, long Amount, string Currency, string ReturnUrl);

    private sealed record CreateBody(string Id, string Status, string CheckoutUrl, DateTimeOffset ExpiresAt);

    private sealed record DetailBody(string Id, string Status, string MerchantOrderId, long Amount);

    private sealed record ErrorBody(string Code, string Message);
}
