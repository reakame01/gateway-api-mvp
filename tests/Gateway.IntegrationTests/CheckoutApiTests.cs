using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Gateway.Application.Checkout;
using Gateway.Domain;
using Gateway.Infrastructure.Bank;
using Gateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MockBank.Infrastructure.Persistence;

namespace Gateway.IntegrationTests;

public sealed class CheckoutApiTests : IClassFixture<CheckoutApiFactory>
{
    private readonly CheckoutApiFactory _factory;

    public CheckoutApiTests(CheckoutApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Get_checkout_is_anonymous_and_returns_only_public_fields()
    {
        var (_, token) = await CreateSessionAsync();

        var response = await _factory.CreateClient().GetAsync($"/v1/checkout/{token}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            ["amount", "currency", "expiresAt", "merchantName", "returnUrl", "status", "testAccounts"],
            document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        var body = JsonSerializer.Deserialize<CheckoutBody>(json, JsonSerializerOptions.Web)!;
        Assert.Equal("Merchant A", body.MerchantName);
        Assert.Equal(15000, body.Amount);
        Assert.Equal("THB", body.Currency);
        Assert.Equal("CREATED", body.Status);
        Assert.Equal("http://localhost:4000/result", body.ReturnUrl);
        Assert.Equal(["1000000001", "1000000002", "1000000003", "1000000004", "1000000005"], body.TestAccounts);
        Assert.DoesNotContain(token, json);
        Assert.DoesNotContain("mch_a", json);
        Assert.DoesNotContain("sk_test", json);
        Assert.DoesNotContain("whsec", json);
    }

    [Fact]
    public async Task Unknown_checkout_token_returns_404_on_both_endpoints()
    {
        var client = _factory.CreateClient();

        await AssertErrorAsync(await client.GetAsync("/v1/checkout/missing"), HttpStatusCode.NotFound, "CHECKOUT_NOT_FOUND");
        await AssertErrorAsync(await ConfirmAsync("missing"), HttpStatusCode.NotFound, "CHECKOUT_NOT_FOUND");
    }

    [Fact]
    public async Task Confirm_with_wrong_or_missing_otp_returns_400()
    {
        var (id, token) = await CreateSessionAsync();

        await AssertErrorAsync(await ConfirmAsync(token, otp: "000000"), HttpStatusCode.BadRequest, "INVALID_OTP");
        await AssertErrorAsync(
            await ConfirmRawAsync(token, """{"accountNo":"1000000001"}"""),
            HttpStatusCode.BadRequest,
            "INVALID_OTP");

        Assert.Equal(PaymentStatus.CREATED, (await LoadSessionAsync(id)).Status);
    }

    [Fact]
    public async Task Get_after_expiry_returns_expired_and_writes_one_event()
    {
        var (id, token) = await CreateSessionAsync();
        await ExpireAsync(id);

        var body = await GetCheckoutAsync(token);
        await GetCheckoutAsync(token);

        Assert.Equal("EXPIRED", body.Status);
        Assert.Equal(["CREATED>EXPIRED"], await TransitionsAsync(id));
    }

    [Fact]
    public async Task Confirm_after_expiry_returns_409_without_calling_the_bank()
    {
        var (id, token) = await CreateSessionAsync();
        await ExpireAsync(id);

        await AssertErrorAsync(await ConfirmAsync(token), HttpStatusCode.Conflict, "CHECKOUT_NOT_CONFIRMABLE");

        Assert.Equal(PaymentStatus.EXPIRED, (await LoadSessionAsync(id)).Status);
        Assert.False(_factory.BankCalls.ContainsKey(id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("9999999999")]
    public async Task Confirm_with_invalid_account_returns_400(string accountNo)
    {
        var (id, token) = await CreateSessionAsync();

        await AssertErrorAsync(await ConfirmAsync(token, accountNo), HttpStatusCode.BadRequest, "INVALID_ACCOUNT_NO");

        Assert.Equal(PaymentStatus.CREATED, (await LoadSessionAsync(id)).Status);
    }

    [Fact]
    public async Task Successful_confirm_debits_the_bank_and_records_events()
    {
        var (id, token) = await CreateSessionAsync();
        var before = await BalanceAsync("1000000001");

        var body = await ReadCheckoutAsync(await ConfirmAsync(token));

        Assert.Equal("SUCCEEDED", body.Status);
        Assert.Equal("1000000001", (await LoadSessionAsync(id)).PayerAccount);
        Assert.Equal(before - 15000, await BalanceAsync("1000000001"));
        var debit = await BankDebitAsync(id);
        Assert.Equal(15000, debit.Amount);
        Assert.Equal("1000000001", debit.AccountNo);
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>SUCCEEDED"], await TransitionsAsync(id));
    }

    [Theory]
    [InlineData("1000000002")]
    [InlineData("1000000005")]
    public async Task Rejected_confirm_fails_and_leaves_the_balance(string accountNo)
    {
        var (id, token) = await CreateSessionAsync();
        var before = await BalanceAsync(accountNo);

        var body = await ReadCheckoutAsync(await ConfirmAsync(token, accountNo));

        Assert.Equal("FAILED", body.Status);
        Assert.Equal(before, await BalanceAsync(accountNo));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>FAILED"], await TransitionsAsync(id));
    }

    [Theory]
    [InlineData("1000000003")]
    [InlineData("1000000004")]
    public async Task Unknown_bank_outcome_stays_processing_with_an_inquiry_time(string accountNo)
    {
        var (id, token) = await CreateSessionAsync();

        var body = await ReadCheckoutAsync(await ConfirmAsync(token, accountNo));

        Assert.Equal("PROCESSING", body.Status);
        var session = await LoadSessionAsync(id);
        Assert.Equal(PaymentStatus.PROCESSING, session.Status);
        Assert.NotNull(session.NextInquiryAt);
        Assert.Equal(1, _factory.BankCalls[id]);
        Assert.Equal(["CREATED>PROCESSING"], await TransitionsAsync(id));
    }

    [Fact]
    public async Task Concurrent_confirms_debit_once()
    {
        var (id, token) = await CreateSessionAsync();
        var before = await BalanceAsync("1000000001");

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ConfirmAsync(token)));

        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        foreach (var loser in responses.Where(response => response.StatusCode != HttpStatusCode.OK))
        {
            await AssertErrorAsync(loser, HttpStatusCode.Conflict, "CHECKOUT_NOT_CONFIRMABLE");
        }

        Assert.Equal(1, _factory.BankCalls[id]);
        Assert.Equal(before - 15000, await BalanceAsync("1000000001"));
        Assert.Equal(["CREATED>PROCESSING", "PROCESSING>SUCCEEDED"], await TransitionsAsync(id));
    }

    [Fact]
    public async Task Confirm_of_a_cancelled_session_returns_409()
    {
        var (id, token) = await CreateSessionAsync();
        var merchant = _factory.CreateClient();
        merchant.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "sk_test_merchant_a");
        await merchant.PostAsync($"/v1/payment-sessions/{id}/cancel", null);

        await AssertErrorAsync(await ConfirmAsync(token), HttpStatusCode.Conflict, "CHECKOUT_NOT_CONFIRMABLE");

        Assert.Equal(PaymentStatus.CANCELLED, (await LoadSessionAsync(id)).Status);
        Assert.False(_factory.BankCalls.ContainsKey(id));
    }

    [Fact]
    public async Task Forged_amount_and_status_are_ignored()
    {
        var (id, token) = await CreateSessionAsync();

        var body = await ReadCheckoutAsync(await ConfirmRawAsync(
            token,
            """{"accountNo":"1000000001","otp":"123456","amount":1,"status":"FAILED"}"""));
        var polled = await GetCheckoutAsync(token, "?amount=1&status=FAILED");

        Assert.Equal(15000, (await BankDebitAsync(id)).Amount);
        Assert.Equal("SUCCEEDED", body.Status);
        Assert.Equal(15000, body.Amount);
        Assert.Equal("SUCCEEDED", polled.Status);
        Assert.Equal(15000, polled.Amount);
    }

    [Fact]
    public async Task Confirm_finishes_after_the_client_disconnects()
    {
        var (id, token) = await CreateSessionAsync();
        using var caller = new CancellationTokenSource();
        var request = _factory.CreateClient().PostAsJsonAsync(
            $"/v1/checkout/{token}/confirm",
            new { accountNo = "1000000003", otp = "123456" },
            caller.Token);

        await WaitUntilAsync(() => Task.FromResult(_factory.BankCalls.ContainsKey(id)));
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        await WaitUntilAsync(async () => (await LoadSessionAsync(id)).NextInquiryAt is not null);
        Assert.Equal(PaymentStatus.PROCESSING, (await LoadSessionAsync(id)).Status);
    }

    [Fact]
    public async Task Otp_is_not_logged_or_stored()
    {
        const string wrongOtp = "987654";
        var (id, token) = await CreateSessionAsync();

        await ConfirmAsync(token, otp: wrongOtp);
        var response = await ConfirmAsync(token);
        var json = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEmpty(_factory.Logs);
        // Match a standalone value so random ids and timestamps cannot trip the check.
        var otpPattern = new System.Text.RegularExpressions.Regex($@"(?<![0-9A-Za-z.])({wrongOtp}|123456)(?![0-9A-Za-z])");
        Assert.DoesNotContain(_factory.Logs, line => otpPattern.IsMatch(line));
        Assert.DoesNotMatch(otpPattern, json);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var rows = await db.Database.SqlQueryRaw<string>(
            """
            SELECT row_to_json(s)::text AS "Value" FROM payment_sessions s WHERE s.id = {0}
            UNION ALL SELECT row_to_json(e)::text FROM payment_events e WHERE e.payment_id = {0}
            UNION ALL SELECT row_to_json(k)::text FROM idempotency_keys k WHERE k.payment_session_id = {0}
            """,
            id).ToListAsync();
        Assert.NotEmpty(rows);
        Assert.DoesNotContain(rows, row => otpPattern.IsMatch(row));
    }

    [Fact]
    public void Gateway_reaches_the_bank_only_over_http()
    {
        _ = _factory.CreateClient();
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();

        Assert.False(string.IsNullOrWhiteSpace(configuration["Bank:BaseUrl"]));
        Assert.Null(configuration.GetConnectionString("BankDb"));
        Assert.DoesNotContain(
            configuration.GetSection("ConnectionStrings").GetChildren(),
            child => child.Value?.Contains("bank_db", StringComparison.OrdinalIgnoreCase) == true);
        Assert.DoesNotContain(
            typeof(HttpBankClient).Assembly.GetReferencedAssemblies(),
            assembly => assembly.Name!.StartsWith("MockBank", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Confirm_with_an_empty_object_returns_invalid_account()
    {
        var (_, token) = await CreateSessionAsync();

        await AssertErrorAsync(await ConfirmRawAsync(token, "{}"), HttpStatusCode.BadRequest, "INVALID_ACCOUNT_NO");
    }

    [Fact]
    public async Task Confirm_with_non_string_fields_returns_400_and_keeps_the_session()
    {
        var (id, token) = await CreateSessionAsync();

        var response = await ConfirmRawAsync(token, """{"accountNo":1000000001,"otp":123456}""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(PaymentStatus.CREATED, (await LoadSessionAsync(id)).Status);
    }

    [Theory]
    [InlineData("application/json; charset=bogus", "{}")]
    [InlineData("text/html", "<html></html>")]
    [InlineData("application/json", "null")]
    [InlineData("application/json", "[]")]
    [InlineData("application/json", """{"amount":"abc"}""")]
    public async Task Bank_client_treats_unreadable_success_bodies_as_unknown(string contentType, string body)
    {
        var handler = new StubHandler((_, _) =>
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        var client = new HttpBankClient(new HttpClient(handler) { BaseAddress = new Uri("http://bank.test") });

        var outcome = await client.DebitAsync(new BankDebitRequest("ps_1", "1000000001", 15000), CancellationToken.None);

        Assert.Equal(BankDebitOutcome.Unknown, outcome);
    }

    [Fact]
    public async Task Bank_client_without_a_base_url_returns_unknown()
    {
        var client = new HttpBankClient(new HttpClient());

        var outcome = await client.DebitAsync(new BankDebitRequest("ps_1", "1000000001", 15000), CancellationToken.None);

        Assert.Equal(BankDebitOutcome.Unknown, outcome);
    }

    [Fact]
    public async Task Checkout_store_lets_one_confirm_start_and_saves_the_result_once()
    {
        _ = _factory.CreateClient();
        var now = DateTimeOffset.UtcNow;
        var session = PaymentSession.Create(
            $"ps_{Guid.NewGuid():N}",
            "mch_a",
            "order-store",
            15000,
            "THB",
            Guid.NewGuid().ToString("N"),
            "http://localhost:4000/result",
            now.AddMinutes(15),
            now);
        await using (var seedScope = _factory.Services.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<GatewayDbContext>();
            db.PaymentSessions.Add(session);
            await db.SaveChangesAsync();
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICheckoutStore>();
        var loaded = await store.GetByTokenAsync(session.CheckoutToken, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("Merchant A", await store.GetMerchantNameAsync("mch_a", CancellationToken.None));

        loaded.StartProcessing("1000000001");
        Assert.True(await store.TryStartProcessingAsync(
            loaded, now, NewEvent(loaded.Id, PaymentStatus.CREATED, PaymentStatus.PROCESSING), CancellationToken.None));
        Assert.False(await store.TryStartProcessingAsync(
            loaded, now, NewEvent(loaded.Id, PaymentStatus.CREATED, PaymentStatus.PROCESSING), CancellationToken.None));

        loaded.ScheduleInquiry(now.AddSeconds(5));
        Assert.True(await store.TryScheduleInquiryAsync(loaded, CancellationToken.None));

        loaded.Succeed();
        Assert.True(await store.TrySaveResultAsync(
            loaded, NewEvent(loaded.Id, PaymentStatus.PROCESSING, PaymentStatus.SUCCEEDED), CancellationToken.None));
        Assert.False(await store.TrySaveResultAsync(
            loaded, NewEvent(loaded.Id, PaymentStatus.PROCESSING, PaymentStatus.SUCCEEDED), CancellationToken.None));
        Assert.False(await store.TryScheduleInquiryAsync(loaded, CancellationToken.None));

        var stored = await store.GetByTokenAsync(session.CheckoutToken, CancellationToken.None);
        Assert.Equal(PaymentStatus.SUCCEEDED, stored!.Status);
        Assert.Equal("1000000001", stored.PayerAccount);
        Assert.NotNull(stored.NextInquiryAt);
        var verifyDb = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        Assert.Equal(2, await verifyDb.PaymentEvents.CountAsync(row => row.PaymentId == session.Id));
    }

    [Theory]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000001","amount":15000,"status":"SUCCEEDED"}""", BankDebitOutcome.Succeeded)]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000001","amount":1,"status":"SUCCEEDED"}""", BankDebitOutcome.Unknown)]
    [InlineData(200, """{"gatewayReference":"ps_2","accountNo":"1000000001","amount":15000,"status":"SUCCEEDED"}""", BankDebitOutcome.Unknown)]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000002","amount":15000,"status":"SUCCEEDED"}""", BankDebitOutcome.Unknown)]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000001","amount":15000,"status":"PENDING"}""", BankDebitOutcome.Unknown)]
    [InlineData(200, "not json", BankDebitOutcome.Unknown)]
    [InlineData(422, """{"code":"INSUFFICIENT_FUNDS","message":"x"}""", BankDebitOutcome.Rejected)]
    [InlineData(422, """{"code":"ACCOUNT_SUSPENDED","message":"x"}""", BankDebitOutcome.Rejected)]
    [InlineData(422, """{"code":"OTHER","message":"x"}""", BankDebitOutcome.Unknown)]
    [InlineData(404, """{"code":"ACCOUNT_NOT_FOUND","message":"x"}""", BankDebitOutcome.Rejected)]
    [InlineData(404, "", BankDebitOutcome.Unknown)]
    [InlineData(409, """{"code":"GATEWAY_REFERENCE_CONFLICT","message":"x"}""", BankDebitOutcome.Unknown)]
    [InlineData(503, """{"code":"BANK_UNAVAILABLE","message":"x"}""", BankDebitOutcome.Unknown)]
    public async Task Bank_client_maps_each_bank_response(int statusCode, string body, BankDebitOutcome expected)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        var client = new HttpBankClient(new HttpClient(handler) { BaseAddress = new Uri("http://bank.test") });

        var outcome = await client.DebitAsync(new BankDebitRequest("ps_1", "1000000001", 15000), CancellationToken.None);

        Assert.Equal(expected, outcome);
        Assert.Equal(1, handler.Calls);
        Assert.Equal("/bank/debits", handler.Path);
    }

    [Fact]
    public async Task Bank_client_treats_timeout_and_network_errors_as_unknown()
    {
        var request = new BankDebitRequest("ps_1", "1000000001", 15000);
        var slow = new StubHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var broken = new StubHandler((_, _) => throw new HttpRequestException("down"));

        var timedOut = await new HttpBankClient(new HttpClient(slow)
        {
            BaseAddress = new Uri("http://bank.test"),
            Timeout = TimeSpan.FromMilliseconds(50)
        }).DebitAsync(request, CancellationToken.None);
        var failed = await new HttpBankClient(new HttpClient(broken) { BaseAddress = new Uri("http://bank.test") })
            .DebitAsync(request, CancellationToken.None);

        Assert.Equal(BankDebitOutcome.Unknown, timedOut);
        Assert.Equal(BankDebitOutcome.Unknown, failed);
        Assert.Equal(1, slow.Calls);
        Assert.Equal(1, broken.Calls);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public string? Path { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Path = request.RequestUri?.AbsolutePath;
            return respond(request, cancellationToken);
        }
    }

    private async Task<(string Id, string Token)> CreateSessionAsync()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", $"key-{Guid.NewGuid():N}");
        var response = await client.PostAsJsonAsync("/v1/payment-sessions", new
        {
            merchantOrderId = "order-1001",
            amount = 15000L,
            currency = "THB",
            returnUrl = "http://localhost:4000/result"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreatedBody>())!;
        return (created.Id, created.CheckoutUrl.Split('/')[^1]);
    }

    private Task<HttpResponseMessage> ConfirmAsync(string token, string accountNo = "1000000001", string otp = "123456")
    {
        return _factory.CreateClient().PostAsJsonAsync($"/v1/checkout/{token}/confirm", new { accountNo, otp });
    }

    private Task<HttpResponseMessage> ConfirmRawAsync(string token, string json)
    {
        return _factory.CreateClient().PostAsync(
            $"/v1/checkout/{token}/confirm",
            new StringContent(json, Encoding.UTF8, "application/json"));
    }

    private async Task<CheckoutBody> GetCheckoutAsync(string token, string query = "")
    {
        return await ReadCheckoutAsync(await _factory.CreateClient().GetAsync($"/v1/checkout/{token}{query}"));
    }

    private static async Task<CheckoutBody> ReadCheckoutAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CheckoutBody>())!;
    }

    private async Task ExpireAsync(string id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        await db.PaymentSessions
            .Where(session => session.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                session => session.ExpiresAt,
                DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    private async Task<string[]> TransitionsAsync(string id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var events = await db.PaymentEvents
            .Where(row => row.PaymentId == id && row.FromStatus != null)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync();
        return events.Select(row => $"{row.FromStatus}>{row.ToStatus}").ToArray();
    }

    private async Task<long> BalanceAsync(string accountNo)
    {
        await using var scope = _factory.Bank.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
        return await db.Accounts.Where(account => account.AccountNo == accountNo).Select(account => account.Balance).SingleAsync();
    }

    private async Task<MockBank.Domain.BankTransaction> BankDebitAsync(string id)
    {
        await using var scope = _factory.Bank.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
        return await db.BankTransactions.AsNoTracking().SingleAsync(row => row.GatewayReference == id);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the expected state.");
            await Task.Delay(20);
        }
    }

    private async Task<PaymentSession> LoadSessionAsync(string id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        return await db.PaymentSessions.AsNoTracking().SingleAsync(session => session.Id == id);
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ErrorBody>();
        Assert.Equal(code, error?.Code);
    }

    private sealed record CreatedBody(string Id, string CheckoutUrl);

    private sealed record ErrorBody(string Code, string Message);

    private sealed record CheckoutBody(
        string MerchantName,
        long Amount,
        string Currency,
        string Status,
        DateTimeOffset ExpiresAt,
        string ReturnUrl,
        string[] TestAccounts);

    private static PaymentEvent NewEvent(string paymentId, PaymentStatus from, PaymentStatus to)
    {
        return PaymentEvent.Transitioned($"pe_{Guid.NewGuid():N}", paymentId, from, to, DateTimeOffset.UtcNow);
    }
}
