extern alias MerchantSim;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Gateway.Domain;
using Gateway.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Gateway.IntegrationTests;

[Collection(PaymentWorkerCollection.Name)]
public sealed class WebhookDeliveryTests(PaymentWorkerFixture fixture) : IAsyncLifetime
{
    private const string Funded = "1000000001";

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => fixture.ResetAsync();

    [Fact]
    public async Task Successful_payment_delivers_a_signed_webhook()
    {
        await using var merchant = await MerchantHost.StartAsync();
        await PointMerchantAsync(merchant.Url);
        await fixture.StartWebhookWorkerAsync();

        var (id, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        var webhook = await WaitForEventAsync(id, WebhookEventStatus.DELIVERED);

        var attempt = Assert.Single(await LoadAttemptsAsync(webhook.Id));
        Assert.Equal(200, attempt.HttpStatus);
        Assert.DoesNotContain(fixture.WorkerLogs, line => line.Contains("whsec_", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.WorkerLogs, line => line.Contains("sk_test_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Merchant_recovery_during_retry_delivers_the_event()
    {
        var port = MerchantHost.FreePort();
        await PointMerchantAsync($"http://127.0.0.1:{port}/webhooks");
        await fixture.StartWebhookWorkerAsync();

        var (id, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        await WaitForFailedAttemptAsync(id);

        await using var merchant = await MerchantHost.StartAsync(port);
        var webhook = await WaitForEventAsync(id, WebhookEventStatus.DELIVERED);
        var attempts = await LoadAttemptsAsync(webhook.Id);
        Assert.Contains(attempts, attempt => attempt.HttpStatus is null || attempt.HttpStatus >= 300);
        Assert.Contains(attempts, attempt => attempt.HttpStatus == 200);
    }

    [Fact]
    public async Task Exhausted_retries_dead_letter_the_event()
    {
        var port = MerchantHost.FreePort();
        await PointMerchantAsync($"http://127.0.0.1:{port}/webhooks");
        await fixture.StartWebhookWorkerAsync();

        var (id, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        var webhook = await WaitForEventAsync(id, WebhookEventStatus.DEAD_LETTERED);

        Assert.True((await LoadAttemptsAsync(webhook.Id)).Count >= 4);
        await Task.Delay(800);
        Assert.Equal(WebhookEventStatus.DEAD_LETTERED, (await LoadEventAsync(id)).Status);
    }

    [Fact]
    public async Task Resend_returns_202_404_409_and_401()
    {
        await using var merchant = await MerchantHost.StartAsync();
        await PointMerchantAsync(merchant.Url);
        await fixture.StartWebhookWorkerAsync();
        var (id, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        var webhook = await WaitForEventAsync(id, WebhookEventStatus.DELIVERED);

        var owner = MerchantClient("sk_test_merchant_a");
        var accepted = await owner.PostAsync($"/v1/webhook-events/{webhook.Id}/resend", null);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var body = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PENDING", body.GetProperty("status").GetString());

        var other = MerchantClient("sk_test_merchant_b");
        var missing = await other.PostAsync($"/v1/webhook-events/{webhook.Id}/resend", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        await fixture.WithDbAsync(db => db.WebhookEvents
            .Where(row => row.Id == webhook.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Status, WebhookEventStatus.PENDING)));
        var pending = await owner.PostAsync($"/v1/webhook-events/{webhook.Id}/resend", null);
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);

        var anonymous = await fixture.Gateway.CreateClient().PostAsync($"/v1/webhook-events/{webhook.Id}/resend", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var unknown = await owner.PostAsync("/v1/webhook-events/evt_missing/resend", null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    private HttpClient MerchantClient(string apiKey)
    {
        var client = fixture.Gateway.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private Task PointMerchantAsync(string url)
    {
        return fixture.WithDbAsync(db => db.Merchants
            .Where(merchant => merchant.Id == "mch_a")
            .ExecuteUpdateAsync(setters => setters.SetProperty(merchant => merchant.WebhookUrl, url)));
    }

    private async Task<WebhookEvent> WaitForEventAsync(string paymentId, WebhookEventStatus status)
    {
        WebhookEvent? webhook = null;
        await PaymentWorkerFixture.WaitUntilAsync(async () =>
        {
            webhook = await fixture.WithDbAsync(db => db.WebhookEvents.AsNoTracking()
                .SingleOrDefaultAsync(row => row.PaymentId == paymentId));
            return webhook?.Status == status;
        }, $"webhook {status} for {paymentId}");
        return webhook!;
    }

    private Task<WebhookEvent> LoadEventAsync(string paymentId) =>
        fixture.WithDbAsync(db => db.WebhookEvents.AsNoTracking().SingleAsync(row => row.PaymentId == paymentId));

    private Task<List<WebhookAttempt>> LoadAttemptsAsync(string eventId) =>
        fixture.WithDbAsync(db => db.WebhookAttempts.AsNoTracking()
            .Where(row => row.EventId == eventId)
            .OrderBy(row => row.AttemptNo)
            .ToListAsync());

    private async Task WaitForFailedAttemptAsync(string paymentId)
    {
        await PaymentWorkerFixture.WaitUntilAsync(async () =>
        {
            var webhook = await fixture.WithDbAsync(db => db.WebhookEvents.AsNoTracking()
                .SingleOrDefaultAsync(row => row.PaymentId == paymentId));
            if (webhook is null)
            {
                return false;
            }

            return await fixture.WithDbAsync(db => db.WebhookAttempts.AnyAsync(row => row.EventId == webhook.Id));
        }, $"failed webhook attempt for {paymentId}");
    }

    private sealed class MerchantHost : IAsyncDisposable
    {
        private readonly WebApplicationFactory<MerchantSim::Program> _factory;
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private MerchantHost(WebApplicationFactory<MerchantSim::Program> factory, HttpListener listener, string url)
        {
            _factory = factory;
            _listener = listener;
            Url = url;
            var client = factory.CreateClient();
            _loop = Task.Run(() => AcceptAsync(client, _stop.Token));
        }

        public string Url { get; }

        public static int FreePort()
        {
            var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public static Task<MerchantHost> StartAsync(int? port = null)
        {
            port ??= FreePort();
            var prefix = $"http://127.0.0.1:{port}/";
            var factory = new WebApplicationFactory<MerchantSim::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
            });
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            return Task.FromResult(new MerchantHost(factory, listener, prefix + "webhooks"));
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception)
            {
                // The accept loop ends when the listener stops.
            }

            await _factory.DisposeAsync();
            _stop.Dispose();
        }

        private async Task AcceptAsync(HttpClient client, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested || !_listener.IsListening)
                {
                    return;
                }

                using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), context.Request.Url!.PathAndQuery);
                if (context.Request.HasEntityBody)
                {
                    request.Content = new StreamContent(context.Request.InputStream);
                    if (context.Request.ContentType is not null)
                    {
                        request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType);
                    }
                }

                foreach (var key in context.Request.Headers.AllKeys)
                {
                    if (key is null || key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    request.Headers.TryAddWithoutValidation(key, context.Request.Headers[key]);
                }

                using var response = await client.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
                await context.Response.OutputStream.WriteAsync(body, cancellationToken);
                context.Response.Close();
            }
        }
    }
}
