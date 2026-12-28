extern alias GatewayWorker;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gateway.Application.Checkout;
using Gateway.Application.Inquiry;
using Gateway.Domain;
using Gateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MockBank.Domain;
using MockBank.Infrastructure.Persistence;

namespace Gateway.IntegrationTests;

[Collection(PaymentWorkerCollection.Name)]
public sealed class InquiryTests : IAsyncLifetime
{
    private readonly PaymentWorkerFixture _fixture;

    public InquiryTests(PaymentWorkerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        // Park sessions left PROCESSING by other tests so each inquiry test sees only its own.
        await _fixture.WithDbAsync(db => db.PaymentSessions
            .Where(session => session.Status == PaymentStatus.PROCESSING)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                session => session.NextInquiryAt,
                DateTimeOffset.UtcNow.AddDays(1))));
    }

    public Task DisposeAsync() => _fixture.StopWorkerAsync();

    [Fact]
    public async Task Store_lists_only_due_and_stale_processing_sessions()
    {
        var now = DateTimeOffset.UtcNow;
        var due = await SeedAsync(nextInquiryAt: now.AddSeconds(-1));
        await SeedAsync(nextInquiryAt: now.AddMinutes(1));
        var stale = await SeedAsync(processingSince: now.AddMinutes(-2));
        await SeedAsync(processingSince: now.AddSeconds(-5));
        await SeedAsync(nextInquiryAt: now.AddSeconds(-1), status: PaymentStatus.REQUIRES_REVIEW);

        var listed = await _fixture.WithDbAsync(db =>
            new EfInquiryStore(db).ListDueAsync(now, now.AddMinutes(-1), 20, CancellationToken.None));

        Assert.Equal(new[] { due, stale }.Order(), listed.Select(session => session.Id).Order());
    }

    [Fact]
    public async Task Store_lets_one_job_claim_and_only_that_round_save()
    {
        var now = DateTimeOffset.UtcNow;
        var id = await SeedAsync(nextInquiryAt: now.AddSeconds(-1));
        var first = await _fixture.LoadSessionAsync(id);
        var second = await _fixture.LoadSessionAsync(id);
        first.BeginInquiry(now.AddSeconds(10));
        second.BeginInquiry(now.AddSeconds(10));

        var claims = await Task.WhenAll(new[] { first, second }.Select(session => _fixture.WithDbAsync(db =>
            new EfInquiryStore(db).TryClaimAsync(session, now, now.AddMinutes(-1), CancellationToken.None))));

        Assert.Single(claims, claimed => claimed);
        var stored = await _fixture.LoadSessionAsync(id);
        Assert.Equal(1, stored.InquiryCount);

        var later = now.AddSeconds(11);
        var next = await _fixture.LoadSessionAsync(id);
        next.BeginInquiry(later.AddSeconds(20));
        Assert.True(await _fixture.WithDbAsync(db =>
            new EfInquiryStore(db).TryClaimAsync(next, later, later.AddMinutes(-1), CancellationToken.None)));

        first.Succeed();
        Assert.False(await SaveAsync(first));

        next.RequireReview();
        Assert.True(await SaveAsync(next));
        Assert.False(await SaveAsync(next));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>REQUIRES_REVIEW"], await _fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Payment_worker_does_not_overwrite_a_claimed_inquiry()
    {
        var now = DateTimeOffset.UtcNow;
        var id = await SeedAsync(processingSince: now.AddMinutes(-2));
        var worker = await _fixture.LoadSessionAsync(id);
        var inquiry = await _fixture.LoadSessionAsync(id);
        inquiry.BeginInquiry(now.AddSeconds(10));
        Assert.True(await _fixture.WithDbAsync(db =>
            new EfInquiryStore(db).TryClaimAsync(inquiry, now, now.AddMinutes(-1), CancellationToken.None)));

        worker.ScheduleInquiry(now.AddSeconds(5));
        await using var scope = _fixture.Gateway.Services.CreateAsyncScope();
        var checkout = scope.ServiceProvider.GetRequiredService<ICheckoutStore>();

        Assert.False(await checkout.TryScheduleInquiryAsync(worker, CancellationToken.None));
    }

    [Fact]
    public async Task Inquiry_job_continues_after_an_unexpected_session_error()
    {
        var now = DateTimeOffset.UtcNow;
        var broken = await SeedAsync(nextInquiryAt: now.AddSeconds(-2));
        var healthy = await SeedAsync(nextInquiryAt: now.AddSeconds(-1));

        await _fixture.StartInquiryWorkerAsync(UseInquiry(request => request.GatewayReference == broken
            ? throw new InvalidOperationException("unexpected inquiry failure")
            : BankInquiryOutcome.Succeeded));

        await _fixture.WaitForStatusAsync(healthy, PaymentStatus.SUCCEEDED);
        await PaymentWorkerFixture.WaitUntilAsync(
            () => Task.FromResult(_fixture.WorkerLogs.Any(line => line.Contains($"Inquiry for payment {broken} failed"))),
            "inquiry error log");

        var later = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        await _fixture.WaitForStatusAsync(later, PaymentStatus.SUCCEEDED);
        Assert.Equal(PaymentStatus.PROCESSING, (await _fixture.LoadSessionAsync(broken)).Status);
    }

    [Theory]
    [InlineData("Inquiry:MaxAttempts", "0")]
    [InlineData("Inquiry:BatchSize", "0")]
    [InlineData("Inquiry:BaseDelay", "00:00:04")]
    [InlineData("Inquiry:MaxDelay", "00:00:05")]
    [InlineData("Inquiry:PollInterval", "00:00:00")]
    [InlineData("Inquiry:StaleAfter", "-00:00:01")]
    public void Worker_refuses_invalid_inquiry_settings(string key, string value)
    {
        var configuration = _fixture.BuildConfiguration(new Dictionary<string, string?>
        {
            ["Inquiry:Enabled"] = "true",
            [key] = value
        });

        var error = Assert.Throws<InvalidOperationException>(() =>
            GatewayWorker::Gateway.Worker.WorkerRegistration.AddGatewayWorker(new ServiceCollection(), configuration));

        Assert.Contains(key, error.Message);
    }

    [Fact]
    public void Inquiry_job_runs_only_when_enabled()
    {
        using var disabled = _fixture.BuildWorker();
        using var enabled = _fixture.BuildInquiryWorker();

        Assert.Empty(disabled.Services.GetServices<IHostedService>().OfType<GatewayWorker::Gateway.Worker.InquiryService>());
        Assert.Single(enabled.Services.GetServices<IHostedService>().OfType<GatewayWorker::Gateway.Worker.InquiryService>());
    }

    [Theory]
    [InlineData(TestAccounts.SucceedThenDelay)]
    [InlineData(TestAccounts.Unavailable)]
    public async Task Unknown_debit_is_scheduled_for_its_first_inquiry(string accountNo)
    {
        var id = await LeaveUnknownAsync(accountNo);

        var session = await _fixture.LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.PROCESSING, session.Status);
        Assert.NotNull(session.NextInquiryAt);
        Assert.Equal(0, session.InquiryCount);
    }

    [Fact]
    public async Task Slow_bank_payment_settles_through_inquiry_and_charges_once()
    {
        var before = await _fixture.BalanceAsync(TestAccounts.SucceedThenDelay);
        await _fixture.StartInquiryWorkerAsync();

        var (id, token) = await _fixture.ConfirmNewSessionAsync(TestAccounts.SucceedThenDelay);
        var session = await _fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);

        Assert.Equal("SUCCEEDED", await CheckoutStatusAsync(token));
        Assert.Equal(1, session.InquiryCount);
        Assert.Equal(1, _fixture.InquiryCalls[id]);
        Assert.Equal(1, _fixture.BankCalls[id]);
        Assert.Equal(1, await BankTransactionsAsync(id));
        Assert.Equal(before - PaymentWorkerFixture.Amount, await _fixture.BalanceAsync(TestAccounts.SucceedThenDelay));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>SUCCEEDED"], await _fixture.TransitionsAsync(id));

        await PaymentWorkerFixture.WaitUntilAsync(
            () => Task.FromResult(_fixture.WorkerLogs.Any(line => line.Contains($"Inquiry 1 for payment {id}: Settled."))),
            "inquiry log");
        var otp = new Regex("(?<![0-9A-Za-z.])123456(?![0-9A-Za-z])");
        foreach (var line in _fixture.WorkerLogs)
        {
            Assert.DoesNotMatch(otp, line);
            Assert.DoesNotContain(token, line);
            Assert.DoesNotContain("sk_test_", line);
            Assert.DoesNotContain("whsec_", line);
        }
    }

    [Fact]
    public async Task Failed_bank_debit_settles_the_payment_as_failed()
    {
        var id = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1), accountNo: TestAccounts.InsufficientFunds);
        await DebitDirectlyAsync(id, TestAccounts.InsufficientFunds);

        await _fixture.StartInquiryWorkerAsync();
        await _fixture.WaitForStatusAsync(id, PaymentStatus.FAILED);

        Assert.False(_fixture.BankCalls.ContainsKey(id));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>FAILED"], await _fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Recovered_bank_accepts_the_repeated_debit()
    {
        var before = await _fixture.BalanceAsync(TestAccounts.Unavailable);
        var id = await LeaveUnknownAsync(TestAccounts.Unavailable);
        Assert.Equal(0, await BankTransactionsAsync(id));

        await SetBehaviorAsync(TestAccounts.Unavailable, AccountBehavior.Succeed);
        try
        {
            await MakeDueAsync(id);
            await _fixture.StartInquiryWorkerAsync();
            await _fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        }
        finally
        {
            await _fixture.StopWorkerAsync();
            await SetBehaviorAsync(TestAccounts.Unavailable, AccountBehavior.Unavailable);
        }

        Assert.Equal(1, _fixture.InquiryCalls[id]);
        Assert.Equal(2, _fixture.BankCalls[id]);
        Assert.Equal(1, await BankTransactionsAsync(id));
        Assert.Equal(before - PaymentWorkerFixture.Amount, await _fixture.BalanceAsync(TestAccounts.Unavailable));
    }

    [Fact]
    public async Task Rejected_repeated_debit_fails_the_payment()
    {
        var id = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1), accountNo: TestAccounts.InsufficientFunds);

        await _fixture.StartInquiryWorkerAsync();
        await _fixture.WaitForStatusAsync(id, PaymentStatus.FAILED);

        Assert.Equal(1, _fixture.BankCalls[id]);
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>FAILED"], await _fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Unavailable_bank_ends_in_review_without_charging()
    {
        var before = await _fixture.BalanceAsync(TestAccounts.Unavailable);
        await _fixture.StartInquiryWorkerAsync();

        var (id, token) = await _fixture.ConfirmNewSessionAsync(TestAccounts.Unavailable);
        var pending = await _fixture.WaitForSessionAsync(id, session => session.InquiryCount == 1);
        Assert.Equal(PaymentStatus.PROCESSING, pending.Status);
        Assert.True(pending.NextInquiryAt > DateTimeOffset.UtcNow);

        var session = await _fixture.WaitForStatusAsync(id, PaymentStatus.REQUIRES_REVIEW);
        Assert.Equal(2, session.InquiryCount);
        Assert.Equal(2, _fixture.InquiryCalls[id]);
        Assert.Equal(3, _fixture.BankCalls[id]);
        Assert.Equal(0, await BankTransactionsAsync(id));
        Assert.Equal(before, await _fixture.BalanceAsync(TestAccounts.Unavailable));
        Assert.Equal("REQUIRES_REVIEW", await CheckoutStatusAsync(token));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>REQUIRES_REVIEW"], await _fixture.TransitionsAsync(id));

        await MakeDueAsync(id);
        var marker = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        await _fixture.WaitForStatusAsync(marker, PaymentStatus.SUCCEEDED);
        Assert.Equal(2, _fixture.InquiryCalls[id]);
    }

    [Fact]
    public async Task Only_due_and_stale_sessions_are_inquired()
    {
        var now = DateTimeOffset.UtcNow;
        var future = await SeedAsync(nextInquiryAt: now.AddMinutes(5));
        var fresh = await SeedAsync(processingSince: now);
        var stale = await SeedAsync(processingSince: now.AddMinutes(-2));

        await _fixture.StartInquiryWorkerAsync();
        await _fixture.WaitForStatusAsync(stale, PaymentStatus.SUCCEEDED);

        Assert.Equal(1, _fixture.InquiryCalls[stale]);
        foreach (var id in new[] { future, fresh })
        {
            Assert.False(_fixture.InquiryCalls.ContainsKey(id));
            var session = await _fixture.LoadSessionAsync(id);
            Assert.Equal(PaymentStatus.PROCESSING, session.Status);
            Assert.Equal(0, session.InquiryCount);
        }
    }

    [Fact]
    public async Task Unknown_inquiry_does_not_repeat_the_debit()
    {
        var id = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        using var host = _fixture.BuildInquiryWorker(UseInquiry(_ => BankInquiryOutcome.Unknown));
        await using var scope = host.Services.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<InquiryProcessor>();

        var due = Assert.Single(await processor.ListDueAsync(CancellationToken.None));
        Assert.Equal(InquiryResult.Pending, await processor.ProcessAsync(due, CancellationToken.None));

        var session = await _fixture.LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.PROCESSING, session.Status);
        Assert.Equal(1, session.InquiryCount);
        Assert.True(session.NextInquiryAt > DateTimeOffset.UtcNow);
        Assert.False(_fixture.BankCalls.ContainsKey(id));
    }

    [Fact]
    public async Task Concurrent_jobs_inquire_a_session_once()
    {
        var id = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        using var host = _fixture.BuildInquiryWorker();
        await using var first = host.Services.CreateAsyncScope();
        await using var second = host.Services.CreateAsyncScope();
        var processors = new[] { first, second }
            .Select(scope => scope.ServiceProvider.GetRequiredService<InquiryProcessor>())
            .ToArray();
        var copies = new[] { await _fixture.LoadSessionAsync(id), await _fixture.LoadSessionAsync(id) };

        var results = await Task.WhenAll(processors.Select((processor, index) =>
            processor.ProcessAsync(copies[index], CancellationToken.None)));

        Assert.Equal([InquiryResult.Settled, InquiryResult.Skipped], results.Order());
        Assert.Equal(1, _fixture.InquiryCalls[id]);
        Assert.Equal(1, await BankTransactionsAsync(id));
    }

    [Fact]
    public async Task Inquiry_interrupted_by_shutdown_resumes_after_restart()
    {
        var id = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _fixture.StartInquiryWorkerAsync(services =>
            services.AddSingleton<IBankInquiryClient>(new HangingInquiry(reached)));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await _fixture.StopWorkerAsync();

        var stopped = await _fixture.LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.PROCESSING, stopped.Status);
        Assert.Equal(1, stopped.InquiryCount);

        await _fixture.StartInquiryWorkerAsync();
        var resumed = await _fixture.WaitForStatusAsync(id, PaymentStatus.SUCCEEDED);
        Assert.Equal(2, resumed.InquiryCount);
    }

    [Fact]
    public async Task Inquiry_does_not_overwrite_a_concurrent_settlement()
    {
        var id = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        using var host = _fixture.BuildInquiryWorker(UseInquiry(_ =>
        {
            _fixture.WithDbAsync(db => db.PaymentSessions
                .Where(session => session.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.Status, PaymentStatus.FAILED)))
                .GetAwaiter().GetResult();
            return BankInquiryOutcome.Succeeded;
        }));
        await using var scope = host.Services.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<InquiryProcessor>();

        var due = Assert.Single(await processor.ListDueAsync(CancellationToken.None));
        Assert.Equal(InquiryResult.Skipped, await processor.ProcessAsync(due, CancellationToken.None));

        Assert.Equal(PaymentStatus.FAILED, (await _fixture.LoadSessionAsync(id)).Status);
        Assert.Equal(["CREATED>PROCESSING"], await _fixture.TransitionsAsync(id));
    }

    [Fact]
    public async Task Store_respects_the_batch_limit_and_the_due_boundary()
    {
        var now = new DateTimeOffset(DateTimeOffset.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);
        var first = await SeedAsync(nextInquiryAt: now.AddSeconds(-1));
        var second = await SeedAsync(nextInquiryAt: now);

        var limited = await _fixture.WithDbAsync(db =>
            new EfInquiryStore(db).ListDueAsync(now, now.AddMinutes(-1), 1, CancellationToken.None));
        var all = await _fixture.WithDbAsync(db =>
            new EfInquiryStore(db).ListDueAsync(now, now.AddMinutes(-1), 20, CancellationToken.None));

        Assert.Equal(first, Assert.Single(limited).Id);
        Assert.Equal([first, second], all.Select(session => session.Id));
    }

    [Fact]
    public async Task Stale_check_falls_back_to_the_session_creation_time()
    {
        var now = DateTimeOffset.UtcNow;
        var id = await SeedAsync(processingSince: now.AddMinutes(-2));
        await _fixture.WithDbAsync(db => db.PaymentEvents.Where(row => row.PaymentId == id).ExecuteDeleteAsync());

        var listed = await _fixture.WithDbAsync(db =>
            new EfInquiryStore(db).ListDueAsync(now, now.AddMinutes(-1), 20, CancellationToken.None));

        Assert.Equal(id, Assert.Single(listed).Id);
    }

    [Fact]
    public async Task Used_up_attempts_move_to_review_in_the_database()
    {
        var id = await SeedAsync(nextInquiryAt: DateTimeOffset.UtcNow.AddSeconds(-1), inquiryCount: 2);

        await _fixture.StartInquiryWorkerAsync();
        await _fixture.WaitForStatusAsync(id, PaymentStatus.REQUIRES_REVIEW);

        Assert.False(_fixture.InquiryCalls.ContainsKey(id));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>REQUIRES_REVIEW"], await _fixture.TransitionsAsync(id));
    }

    [Fact]
    public void Worker_refuses_unreadable_inquiry_settings()
    {
        var configuration = _fixture.BuildConfiguration(new Dictionary<string, string?>
        {
            ["Inquiry:MaxAttempts"] = "many"
        });

        Assert.Throws<InvalidOperationException>(() =>
            GatewayWorker::Gateway.Worker.WorkerRegistration.AddGatewayWorker(new ServiceCollection(), configuration));
    }

    private async Task<string> LeaveUnknownAsync(string accountNo)
    {
        await _fixture.StartWorkerAsync();
        var (id, _) = await _fixture.ConfirmNewSessionAsync(accountNo);
        await _fixture.WaitForSessionAsync(id, session => session.NextInquiryAt is not null);
        await _fixture.StopWorkerAsync();
        return id;
    }

    private Task MakeDueAsync(string id) => _fixture.WithDbAsync(db => db.PaymentSessions
        .Where(session => session.Id == id)
        .ExecuteUpdateAsync(setters => setters.SetProperty(
            session => session.NextInquiryAt,
            DateTimeOffset.UtcNow.AddSeconds(-1))));

    private async Task DebitDirectlyAsync(string id, string accountNo)
    {
        var response = await _fixture.Gateway.Bank.CreateClient().PostAsJsonAsync(
            "/bank/debits",
            new { gatewayReference = id, accountNo, amount = PaymentWorkerFixture.Amount });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    private async Task<string?> CheckoutStatusAsync(string token)
    {
        var body = await _fixture.Gateway.CreateClient().GetFromJsonAsync<JsonElement>($"/v1/checkout/{token}");
        return body.GetProperty("status").GetString();
    }

    private async Task<int> BankTransactionsAsync(string id)
    {
        await using var scope = _fixture.Gateway.Bank.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MockBankDbContext>()
            .BankTransactions.CountAsync(row => row.GatewayReference == id);
    }

    private async Task SetBehaviorAsync(string accountNo, string behavior)
    {
        await using var scope = _fixture.Gateway.Bank.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MockBankDbContext>().Accounts
            .Where(account => account.AccountNo == accountNo)
            .ExecuteUpdateAsync(setters => setters.SetProperty(account => account.Behavior, behavior));
    }

    private sealed class HangingInquiry(TaskCompletionSource reached) : IBankInquiryClient
    {
        public async Task<BankInquiryOutcome> InquireAsync(BankDebitRequest expected, CancellationToken cancellationToken)
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return BankInquiryOutcome.Unknown;
        }
    }

    private static Action<IServiceCollection> UseInquiry(Func<BankDebitRequest, BankInquiryOutcome> answer) =>
        services => services.AddSingleton<IBankInquiryClient>(new StubInquiry(answer));

    private sealed class StubInquiry(Func<BankDebitRequest, BankInquiryOutcome> answer) : IBankInquiryClient
    {
        public Task<BankInquiryOutcome> InquireAsync(BankDebitRequest expected, CancellationToken cancellationToken) =>
            Task.FromResult(answer(expected));
    }

    private Task<bool> SaveAsync(PaymentSession session)
    {
        var paymentEvent = PaymentEvent.Transitioned(
            $"pe_{Guid.NewGuid():N}", session.Id, PaymentStatus.PROCESSING, session.Status, DateTimeOffset.UtcNow);
        return _fixture.WithDbAsync(db => new EfInquiryStore(db).TrySaveResultAsync(session, paymentEvent, CancellationToken.None));
    }

    private async Task<string> SeedAsync(
        DateTimeOffset? nextInquiryAt = null,
        DateTimeOffset? processingSince = null,
        string? accountNo = "1000000001",
        int inquiryCount = 0,
        PaymentStatus status = PaymentStatus.PROCESSING)
    {
        var since = processingSince ?? DateTimeOffset.UtcNow;
        var id = $"ps_{Guid.NewGuid():N}";
        await _fixture.WithDbAsync(async db =>
        {
            db.PaymentSessions.Add(PaymentSession.Rehydrate(
                id,
                "mch_a",
                "order-inquiry",
                PaymentWorkerFixture.Amount,
                "THB",
                status,
                Guid.NewGuid().ToString("N"),
                "http://localhost:4000/result",
                accountNo,
                since.AddMinutes(15),
                nextInquiryAt,
                inquiryCount,
                since));
            db.PaymentEvents.Add(PaymentEvent.Transitioned(
                $"pe_{Guid.NewGuid():N}", id, PaymentStatus.CREATED, PaymentStatus.PROCESSING, since));
            return await db.SaveChangesAsync();
        });
        return id;
    }
}
