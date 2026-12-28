extern alias GatewayWorker;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gateway.Application.Checkout;
using Gateway.Application.Outbox;
using Gateway.Domain;
using Gateway.Infrastructure.Bank;
using Gateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MockBank.Infrastructure.Persistence;

namespace Gateway.IntegrationTests;

[Collection(PaymentWorkerCollection.Name)]
public sealed class PaymentWorkerTests(PaymentWorkerFixture fixture) : IAsyncLifetime
{
    private const string Funded = "1000000001";

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => fixture.ResetAsync();

    [Fact]
    public async Task Kafka_delivers_a_produced_message()
    {
        var key = $"probe-{Guid.NewGuid():N}";

        await fixture.ProduceAsync(key, "hello");

        Assert.Equal("hello", Assert.Single(fixture.ReadTopic(), message => message.Key == key).Value);
    }

    [Fact]
    public async Task Worker_debits_the_stored_payment_and_records_success()
    {
        var before = await fixture.BalanceAsync(Funded);
        await fixture.StartWorkerAsync();

        var (id, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);

        await using var scope = fixture.Gateway.Bank.Services.CreateAsyncScope();
        var debit = await scope.ServiceProvider.GetRequiredService<MockBankDbContext>()
            .BankTransactions.SingleAsync(row => row.GatewayReference == id);
        Assert.Equal(Funded, debit.AccountNo);
        Assert.Equal(PaymentWorkerFixture.Amount, debit.Amount);
        Assert.Equal(before - PaymentWorkerFixture.Amount, await fixture.BalanceAsync(Funded));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>SUCCEEDED"], await fixture.TransitionsAsync(id));
        Assert.NotNull(Assert.Single(await fixture.LoadOutboxAsync(id)).PublishedAt);
    }

    [Theory]
    [InlineData("1000000002")]
    [InlineData("1000000005")]
    public async Task Rejected_debit_fails_the_payment(string accountNo)
    {
        var before = await fixture.BalanceAsync(accountNo);
        await fixture.StartWorkerAsync();

        var (id, _) = await fixture.ConfirmNewSessionAsync(accountNo);
        await fixture.WaitForStatusAsync(id, PaymentStatus.FAILED);

        Assert.Equal(before, await fixture.BalanceAsync(accountNo));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>FAILED"], await fixture.TransitionsAsync(id));
    }

    [Theory]
    [InlineData("1000000003")]
    [InlineData("1000000004")]
    public async Task Unknown_outcome_schedules_inquiry_and_the_next_payment_proceeds(string accountNo)
    {
        await fixture.StartWorkerAsync();

        var (unknown, _) = await fixture.ConfirmNewSessionAsync(accountNo);
        var (next, _) = await fixture.ConfirmNewSessionAsync(Funded);
        await fixture.WaitForStatusAsync(next, PaymentStatus.SUCCEEDED);

        var session = await fixture.LoadSessionAsync(unknown);
        Assert.Equal(PaymentStatus.PROCESSING, session.Status);
        Assert.NotNull(session.NextInquiryAt);
        Assert.Equal(["CREATED>PROCESSING"], await fixture.TransitionsAsync(unknown));

        var duplicate = await RedeliverAsync(unknown);
        await fixture.WaitForCommitAsync(duplicate);

        Assert.Equal(1, fixture.BankCalls[unknown]);
        Assert.Equal(session.NextInquiryAt, (await fixture.LoadSessionAsync(unknown)).NextInquiryAt);
    }

    [Fact]
    public async Task Duplicate_after_settlement_is_ignored()
    {
        await fixture.StartWorkerAsync();
        var (id, _) = await fixture.ConfirmNewSessionAsync();
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        var balance = await fixture.BalanceAsync(Funded);

        await fixture.WaitForCommitAsync(await RedeliverAsync(id));

        Assert.Equal(1, fixture.BankCalls[id]);
        Assert.Equal(balance, await fixture.BalanceAsync(Funded));
        Assert.Equal(PaymentStatus.SUCCEEDED, (await fixture.LoadSessionAsync(id)).Status);
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>SUCCEEDED"], await fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Redelivery_after_the_bank_already_debited_charges_once()
    {
        var before = await fixture.BalanceAsync(Funded);
        var (id, _) = await fixture.ConfirmNewSessionAsync();
        var debit = await fixture.Gateway.Bank.CreateClient().PostAsJsonAsync(
            "/bank/debits",
            new { gatewayReference = id, accountNo = Funded, amount = PaymentWorkerFixture.Amount });
        Assert.Equal(HttpStatusCode.OK, debit.StatusCode);

        await fixture.StartWorkerAsync();
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);

        Assert.Equal(before - PaymentWorkerFixture.Amount, await fixture.BalanceAsync(Funded));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>SUCCEEDED"], await fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Payment_confirmed_while_the_worker_is_off_is_settled_after_start()
    {
        var (id, _) = await fixture.ConfirmNewSessionAsync();
        await Task.Delay(500);
        Assert.Equal(PaymentStatus.PROCESSING, (await fixture.LoadSessionAsync(id)).Status);
        Assert.False(fixture.BankCalls.ContainsKey(id));

        await fixture.StartWorkerAsync();

        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
    }

    [Fact]
    public async Task Worker_stopped_after_the_debit_resumes_without_charging_twice()
    {
        var before = await fixture.BalanceAsync(Funded);
        var (id, _) = await fixture.ConfirmNewSessionAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.StartWorkerAsync(InterceptSave(id, async cancellationToken =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await fixture.StopWorkerAsync();

        var stopped = await fixture.LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.PROCESSING, stopped.Status);
        Assert.Null(stopped.NextInquiryAt);
        Assert.Equal(before - PaymentWorkerFixture.Amount, await fixture.BalanceAsync(Funded));

        await fixture.StartWorkerAsync();
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);

        Assert.Equal(2, fixture.BankCalls[id]);
        Assert.Equal(before - PaymentWorkerFixture.Amount, await fixture.BalanceAsync(Funded));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>SUCCEEDED"], await fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Transient_database_failure_retries_the_same_message_before_committing()
    {
        var (id, _) = await fixture.ConfirmNewSessionAsync();
        var (next, _) = await fixture.ConfirmNewSessionAsync();
        await PublishDirectlyAsync(id);
        var offset = await RedeliverAsync(id);
        await PublishDirectlyAsync(next);
        var nextOffset = await RedeliverAsync(next);

        var attempts = 0;
        var committedDuringRetry = new List<long>();
        var nextStartedEarly = false;
        await fixture.StartWorkerAsync(InterceptSave(id, _ =>
        {
            if (Interlocked.Increment(ref attempts) <= 2)
            {
                committedDuringRetry.Add(fixture.CommittedOffset());
                nextStartedEarly |= fixture.BankCalls.ContainsKey(next);
                throw new InvalidOperationException("gateway_db is unavailable");
            }

            return Task.CompletedTask;
        }));

        await fixture.WaitForCommitAsync(nextOffset);

        Assert.Equal(3, attempts);
        Assert.False(nextStartedEarly);
        Assert.All(committedDuringRetry, committed => Assert.True(committed <= offset));
        Assert.Equal(PaymentStatus.SUCCEEDED, (await fixture.LoadSessionAsync(id)).Status);
        Assert.Equal(PaymentStatus.SUCCEEDED, (await fixture.LoadSessionAsync(next)).Status);
    }

    [Fact]
    public async Task Invalid_messages_are_logged_and_skipped()
    {
        var unreadable = await fixture.ProduceAsync("bad", "not json");
        var empty = await fixture.ProduceAsync("empty", null);
        var missingId = $"ps_{Guid.NewGuid():N}";
        var missing = await fixture.ProduceAsync(missingId, PaymentRequestedMessage.CreateOutbox(missingId, DateTimeOffset.UtcNow).Payload);
        var (id, _) = await fixture.ConfirmNewSessionAsync();

        await fixture.StartWorkerAsync();
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);

        Assert.True(fixture.CommittedOffset() > missing);
        Assert.Contains(fixture.WorkerLogs, line => line.Contains($"Skipped invalid payment.requested at offset {unreadable} "));
        Assert.Contains(fixture.WorkerLogs, line => line.Contains($"Skipped invalid payment.requested at offset {empty} "));
        Assert.Contains(fixture.WorkerLogs, line => line.Contains(missingId));
    }

    [Fact]
    public async Task Outbox_payload_and_worker_logs_contain_no_secrets()
    {
        await fixture.StartWorkerAsync();
        var (id, token) = await fixture.ConfirmNewSessionAsync();
        await fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        await PaymentWorkerFixture.WaitUntilAsync(
            () => Task.FromResult(fixture.WorkerLogs.Any(line => line.Contains(id))),
            "worker log");

        var payload = Assert.Single(await fixture.LoadOutboxAsync(id)).Payload;
        using var document = JsonDocument.Parse(payload);
        Assert.Equal(
            ["messageId", "occurredAt", "paymentId"],
            document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

        var otp = new Regex("(?<![0-9A-Za-z.])123456(?![0-9A-Za-z])");
        foreach (var text in fixture.WorkerLogs.Append(payload))
        {
            Assert.DoesNotMatch(otp, text);
            Assert.DoesNotContain(token, text);
            Assert.DoesNotContain("sk_test_", text);
            Assert.DoesNotContain("whsec_", text);
        }
    }

    [Fact]
    public void Worker_reaches_the_bank_only_over_http()
    {
        using var host = fixture.BuildWorker();
        var apiDir = fixture.Gateway.Services.GetRequiredService<IHostEnvironment>().ContentRootPath;
        var workerDir = Path.GetFullPath(Path.Combine(apiDir, "..", "Gateway.Worker"));
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(workerDir, "appsettings.json"))
            .AddJsonFile(Path.Combine(workerDir, "appsettings.Development.json"))
            .Build();

        Assert.Equal("http://localhost:5081", configuration["Bank:BaseUrl"]);
        Assert.Equal(["GatewayDb"], configuration.GetSection("ConnectionStrings").GetChildren().Select(child => child.Key));
        Assert.IsType<HttpBankClient>(host.Services.GetRequiredService<IBankClient>());
        Assert.DoesNotContain(
            typeof(GatewayWorker::Gateway.Worker.WorkerRegistration).Assembly.GetReferencedAssemblies(),
            assembly => assembly.Name!.StartsWith("MockBank", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Kafka:BootstrapServers")]
    [InlineData("Bank:BaseUrl")]
    public void Worker_refuses_to_start_without_required_settings(string key)
    {
        var configuration = fixture.BuildConfiguration(new Dictionary<string, string?> { [key] = "" });

        var error = Assert.Throws<InvalidOperationException>(() =>
            GatewayWorker::Gateway.Worker.WorkerRegistration.AddGatewayWorker(new ServiceCollection(), configuration));

        Assert.Contains(key, error.Message);
    }

    [Fact]
    public async Task Bank_client_propagates_caller_cancellation()
    {
        using var host = fixture.BuildWorker();
        var bank = host.Services.GetRequiredService<IBankClient>();
        using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bank.DebitAsync(
            new BankDebitRequest($"ps_{Guid.NewGuid():N}", "1000000003", PaymentWorkerFixture.Amount),
            shutdown.Token));
    }

    [Fact]
    public async Task Worker_stopped_during_the_debit_does_not_schedule_inquiry()
    {
        var (id, _) = await fixture.ConfirmNewSessionAsync("1000000003");
        await fixture.StartWorkerAsync();
        await PaymentWorkerFixture.WaitUntilAsync(() => Task.FromResult(fixture.BankCalls.ContainsKey(id)), "bank call");

        await fixture.StopWorkerAsync();

        var session = await fixture.LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.PROCESSING, session.Status);
        Assert.Null(session.NextInquiryAt);
    }

    private async Task<long> RedeliverAsync(string id)
    {
        var message = Assert.Single(await fixture.LoadOutboxAsync(id));
        return await fixture.ProduceAsync(id, message.Payload);
    }

    private Task PublishDirectlyAsync(string id) => fixture.WithDbAsync(db => db.OutboxMessages
        .Where(message => message.MessageKey == id)
        .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.PublishedAt, DateTimeOffset.UtcNow)));

    private static Action<IServiceCollection> InterceptSave(string paymentId, Func<CancellationToken, Task> beforeSave) =>
        services => services.AddScoped<ICheckoutStore>(provider => new InterceptingStore(
            new EfCheckoutStore(provider.GetRequiredService<GatewayDbContext>()),
            paymentId,
            beforeSave));

    private sealed class InterceptingStore(
        ICheckoutStore inner,
        string paymentId,
        Func<CancellationToken, Task> beforeSave) : ICheckoutStore
    {
        public async Task<bool> TrySaveResultAsync(PaymentSession session, PaymentEvent paymentEvent, CancellationToken cancellationToken)
        {
            if (session.Id == paymentId)
            {
                await beforeSave(cancellationToken);
            }

            return await inner.TrySaveResultAsync(session, paymentEvent, cancellationToken);
        }

        public Task<PaymentSession?> GetByTokenAsync(string checkoutToken, CancellationToken cancellationToken) =>
            inner.GetByTokenAsync(checkoutToken, cancellationToken);

        public Task<PaymentSession?> GetByIdAsync(string sessionId, CancellationToken cancellationToken) =>
            inner.GetByIdAsync(sessionId, cancellationToken);

        public Task<string> GetMerchantNameAsync(string merchantId, CancellationToken cancellationToken) =>
            inner.GetMerchantNameAsync(merchantId, cancellationToken);

        public Task<bool> TryStartProcessingAsync(
            PaymentSession session,
            DateTimeOffset now,
            PaymentEvent paymentEvent,
            OutboxMessage outboxMessage,
            CancellationToken cancellationToken) =>
            inner.TryStartProcessingAsync(session, now, paymentEvent, outboxMessage, cancellationToken);

        public Task<bool> TryScheduleInquiryAsync(PaymentSession session, CancellationToken cancellationToken) =>
            inner.TryScheduleInquiryAsync(session, cancellationToken);
    }
}
