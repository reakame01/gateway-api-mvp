using System.Net;
using Gateway.Domain;
using Gateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Gateway.IntegrationTests;

[Collection(PaymentWorkerCollection.Name)]
public sealed class LedgerWebhookEventTests(PaymentWorkerFixture fixture) : IAsyncLifetime
{
    private const string Funded = "1000000001";
    private const string Rejected = "1000000002";

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => fixture.ResetAsync();

    [Fact]
    public async Task Succeeded_payment_writes_balanced_ledger_and_webhook()
    {
        await fixture.StartWorkerAsync();
        var (id, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);

        var ledger = await LoadLedgerAsync(id);
        Assert.Equal(2, ledger.Count);
        Assert.Contains(ledger, row => row.Account == LedgerAccounts.BankClearing && row.Direction == LedgerDirection.DEBIT && row.Amount == PaymentWorkerFixture.Amount);
        Assert.Contains(ledger, row => row.Account == LedgerAccounts.MerchantPayable && row.Direction == LedgerDirection.CREDIT && row.Amount == PaymentWorkerFixture.Amount);

        var webhook = Assert.Single(await LoadEventsAsync(id));
        Assert.Equal(WebhookEventTypes.PaymentSucceeded, webhook.Type);
        Assert.Equal(WebhookEventStatus.PENDING, webhook.Status);
        Assert.Contains(id, webhook.Payload);
        Assert.Contains("order-worker", webhook.Payload);
        var outbox = await fixture.WithDbAsync(db => db.OutboxMessages.AsNoTracking().SingleAsync(message => message.MessageKey == webhook.Id));
        Assert.Equal(OutboxTopics.WebhookSend, outbox.Topic);
    }

    [Fact]
    public async Task Failed_payment_writes_webhook_without_ledger()
    {
        await fixture.StartWorkerAsync();
        var (id, _) = await fixture.ConfirmNewSessionAsync(Rejected);
        await fixture.WaitForStatusAsync(id, PaymentStatus.FAILED);

        Assert.Empty(await LoadLedgerAsync(id));
        Assert.Equal(WebhookEventTypes.PaymentFailed, Assert.Single(await LoadEventsAsync(id)).Type);
    }

    [Fact]
    public async Task Cancelled_session_writes_no_webhook_or_ledger()
    {
        var client = fixture.Gateway.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "sk_test_merchant_a");
        var (id, _) = await fixture.CreateSessionAsync();

        var response = await client.PostAsync($"/v1/payment-sessions/{id}/cancel", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await LoadLedgerAsync(id));
        Assert.Empty(await LoadEventsAsync(id));
    }

    [Fact]
    public async Task Duplicate_settlement_does_not_change_ledger()
    {
        await fixture.StartWorkerAsync();
        var (id, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        var before = await LoadLedgerAsync(id);

        await fixture.ProduceAsync(id, $$"""{"messageId":"ob_dup","paymentId":"{{id}}","occurredAt":"2026-12-28T10:00:00Z"}""");
        await Task.Delay(500);

        var after = await LoadLedgerAsync(id);
        Assert.Equal(before.Select(row => row.Id).Order(), after.Select(row => row.Id).Order());
        Assert.Single(await LoadEventsAsync(id));
    }

    [Fact]
    public async Task Ledger_write_failure_rolls_back_the_status_change()
    {
        var (id, token) = await fixture.CreateSessionAsync();
        Assert.Equal(HttpStatusCode.OK, (await fixture.ConfirmAsync(token, Funded)).StatusCode);
        await fixture.WithDbAsync(async db =>
        {
            db.LedgerEntries.Add(new LedgerEntry
            {
                Id = $"le_{Guid.NewGuid():N}",
                PaymentId = id,
                Account = LedgerAccounts.BankClearing,
                Direction = LedgerDirection.DEBIT,
                Amount = PaymentWorkerFixture.Amount,
                CreatedAt = DateTimeOffset.UtcNow
            });
            return await db.SaveChangesAsync();
        });

        await fixture.StartWorkerAsync();
        await Task.Delay(1500);

        var session = await fixture.LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.PROCESSING, session.Status);
        Assert.DoesNotContain(await fixture.TransitionsAsync(id), row => row.Contains("SUCCEEDED"));
        Assert.Empty(await LoadEventsAsync(id));

        // The failed save leaves payment.requested uncommitted; skip it on the next worker start.
        await fixture.StopWorkerAsync();
        await fixture.WithDbAsync(db => db.PaymentSessions
            .Where(row => row.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Status, PaymentStatus.SUCCEEDED)));
    }

    [Fact]
    public async Task Expiry_job_expires_overdue_created_session()
    {
        var (id, _) = await fixture.CreateSessionAsync();
        await fixture.WithDbAsync(db => db.PaymentSessions
            .Where(session => session.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));

        await fixture.StartWebhookWorkerAsync();
        await fixture.WaitForStatusAsync(id, PaymentStatus.EXPIRED);

        Assert.Empty(await LoadLedgerAsync(id));
        var webhook = Assert.Single(await LoadEventsAsync(id));
        Assert.Equal(WebhookEventTypes.PaymentExpired, webhook.Type);
    }

    private Task<List<LedgerEntry>> LoadLedgerAsync(string paymentId) =>
        fixture.WithDbAsync(db => db.LedgerEntries.AsNoTracking().Where(row => row.PaymentId == paymentId).ToListAsync());

    private Task<List<WebhookEvent>> LoadEventsAsync(string paymentId) =>
        fixture.WithDbAsync(db => db.WebhookEvents.AsNoTracking().Where(row => row.PaymentId == paymentId).ToListAsync());
}
