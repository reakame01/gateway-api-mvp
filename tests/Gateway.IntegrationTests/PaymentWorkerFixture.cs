extern alias GatewayWorker;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Confluent.Kafka;
using Gateway.Application.Checkout;
using Gateway.Application.Inquiry;
using Gateway.Domain;
using Gateway.Infrastructure.Bank;
using Gateway.Infrastructure.Messaging;
using Gateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MockBank.Infrastructure.Persistence;
using Testcontainers.Kafka;

namespace Gateway.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class PaymentWorkerCollection : ICollectionFixture<PaymentWorkerFixture>
{
    public const string Name = "Payment worker";
}

public sealed class PaymentWorkerFixture : IAsyncLifetime
{
    public const string ConsumerGroupId = "payment-worker-tests";
    public const long Amount = 15000;

    private static readonly TopicPartition Partition = new(OutboxTopics.PaymentRequested, 0);

    private readonly KafkaContainer _kafka = new KafkaBuilder("apache/kafka:4.1.0").WithKRaft().Build();
    private IHost? _worker;

    public CheckoutApiFactory Gateway { get; } = new();

    public string BootstrapServers => _kafka.GetBootstrapAddress();

    public ConcurrentQueue<string> WorkerLogs { get; } = new();

    public ConcurrentDictionary<string, int> BankCalls { get; } = new();

    public ConcurrentDictionary<string, int> InquiryCalls { get; } = new();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(Gateway.InitializeAsync(), _kafka.StartAsync());
        _ = Gateway.Server;
        await new KafkaTopicInitializer(new KafkaSettings(BootstrapServers, ConsumerGroupId))
            .EnsureTopicsAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await StopWorkerAsync();
        await Gateway.DisposeAsync();
        await _kafka.DisposeAsync();
    }

    public IConfiguration BuildConfiguration(IDictionary<string, string?>? overrides = null)
    {
        var gateway = Gateway.Services.GetRequiredService<IConfiguration>();
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:GatewayDb"] = gateway.GetConnectionString("GatewayDb"),
            ["Kafka:BootstrapServers"] = BootstrapServers,
            ["Kafka:ConsumerGroupId"] = ConsumerGroupId,
            ["Outbox:PollInterval"] = "00:00:00.100",
            ["Outbox:PublishTimeout"] = "00:00:05",
            ["PaymentWorker:RetryDelay"] = "00:00:00.200",
            ["Bank:BaseUrl"] = "http://mock-bank.test",
            ["Bank:Timeout"] = "00:00:02",
            ["Bank:InquiryDelay"] = "00:00:05",
            // Payment worker tests inspect sessions left PROCESSING, so inquiry is opt-in.
            ["Inquiry:Enabled"] = "false",
            // Existing worker tests do not host a merchant receiver.
            ["Webhook:Enabled"] = "false",
            ["Expiry:Enabled"] = "false",
            ["Secrets:WebhookEncryptionKey"] = "dev-only-32-byte-webhook-key!!"
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    public IHost BuildWorker(Action<IServiceCollection>? configure = null) => BuildWorker(null, configure);

    public IHost BuildInquiryWorker(Action<IServiceCollection>? configure = null)
    {
        return BuildWorker(new Dictionary<string, string?>
        {
            ["Bank:Timeout"] = "00:00:01",
            ["Bank:InquiryDelay"] = "00:00:00.200",
            ["Inquiry:Enabled"] = "true",
            ["Inquiry:PollInterval"] = "00:00:00.100",
            ["Inquiry:MaxAttempts"] = "2",
            // Must stay above twice Bank:Timeout.
            ["Inquiry:BaseDelay"] = "00:00:02.100",
            ["Inquiry:MaxDelay"] = "00:00:02.100",
            ["Inquiry:StaleAfter"] = "00:01:00"
        }, configure);
    }

    public async Task StartInquiryWorkerAsync(Action<IServiceCollection>? configure = null)
    {
        await StopWorkerAsync();
        _worker = BuildInquiryWorker(configure);
        await _worker.StartAsync();
    }

    public IHost BuildWebhookWorker(Action<IServiceCollection>? configure = null)
    {
        return BuildWorker(new Dictionary<string, string?>
        {
            ["Webhook:Enabled"] = "true",
            ["Webhook:Timeout"] = "00:00:01",
            ["Webhook:RetryDelays:10s"] = "00:00:00.400",
            ["Webhook:RetryDelays:1m"] = "00:00:00.400",
            ["Webhook:RetryDelays:5m"] = "00:00:00.400",
            ["Webhook:ConsumerGroupId"] = "webhook-worker-tests",
            ["Expiry:Enabled"] = "true",
            ["Expiry:PollInterval"] = "00:00:00.200",
            ["Expiry:BatchSize"] = "20"
        }, configure);
    }

    public async Task StartWebhookWorkerAsync(Action<IServiceCollection>? configure = null)
    {
        await StopWorkerAsync();
        _worker = BuildWebhookWorker(configure);
        await _worker.StartAsync();
    }

    private IHost BuildWorker(IDictionary<string, string?>? overrides, Action<IServiceCollection>? configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddConfiguration(BuildConfiguration(overrides));
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(new CapturingLoggerProvider(WorkerLogs));
        GatewayWorker::Gateway.Worker.WorkerRegistration.AddGatewayWorker(builder.Services, builder.Configuration);
        builder.Services.AddHttpClient<IBankClient, HttpBankClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new BankHandler(this)
            {
                InnerHandler = Gateway.Bank.Server.CreateHandler()
            });
        builder.Services.AddHttpClient<IBankInquiryClient, HttpBankInquiryClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new InquiryHandler(this)
            {
                InnerHandler = Gateway.Bank.Server.CreateHandler()
            });
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    public async Task StartWorkerAsync(Action<IServiceCollection>? configure = null)
    {
        await StopWorkerAsync();
        _worker = BuildWorker(configure);
        await _worker.StartAsync();
    }

    public async Task StopWorkerAsync()
    {
        if (_worker is null)
        {
            return;
        }

        await _worker.StopAsync();
        _worker.Dispose();
        _worker = null;
    }

    public async Task ResetAsync()
    {
        await StopWorkerAsync();
        await WithDbAsync(db => db.OutboxMessages
            .Where(message => message.PublishedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.PublishedAt, DateTimeOffset.UtcNow)));
    }

    public async Task<T> WithDbAsync<T>(Func<GatewayDbContext, Task<T>> action)
    {
        await using var scope = Gateway.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<GatewayDbContext>());
    }

    public async Task<(string Id, string Token)> CreateSessionAsync()
    {
        var client = Gateway.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "sk_test_merchant_a");
        client.DefaultRequestHeaders.Add("Idempotency-Key", $"key-{Guid.NewGuid():N}");
        var response = await client.PostAsJsonAsync("/v1/payment-sessions", new
        {
            merchantOrderId = "order-worker",
            amount = Amount,
            currency = "THB",
            returnUrl = "http://localhost:4000/result"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreatedBody>())!;
        return (created.Id, created.CheckoutUrl.Split('/')[^1]);
    }

    public Task<HttpResponseMessage> ConfirmAsync(string token, string accountNo = "1000000001", string otp = "123456")
    {
        return Gateway.CreateClient().PostAsJsonAsync($"/v1/checkout/{token}/confirm", new { accountNo, otp });
    }

    public async Task<(string Id, string Token)> ConfirmNewSessionAsync(string accountNo = "1000000001")
    {
        var session = await CreateSessionAsync();
        var response = await ConfirmAsync(session.Token, accountNo);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return session;
    }

    public Task<PaymentSession> LoadSessionAsync(string id) =>
        WithDbAsync(db => db.PaymentSessions.AsNoTracking().SingleAsync(session => session.Id == id));

    public Task<List<OutboxMessage>> LoadOutboxAsync(string id) =>
        WithDbAsync(db => db.OutboxMessages.AsNoTracking().Where(message => message.MessageKey == id).ToListAsync());

    public async Task<string[]> TransitionsAsync(string id)
    {
        var events = await WithDbAsync(db => db.PaymentEvents
            .Where(row => row.PaymentId == id && row.FromStatus != null)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync());
        return events.Select(row => $"{row.FromStatus}>{row.ToStatus}").ToArray();
    }

    public async Task<long> BalanceAsync(string accountNo)
    {
        await using var scope = Gateway.Bank.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
        return await db.Accounts.Where(account => account.AccountNo == accountNo).Select(account => account.Balance).SingleAsync();
    }

    public async Task<PaymentSession> WaitForSessionAsync(string id, Func<PaymentSession, bool> done)
    {
        PaymentSession? session = null;
        await WaitUntilAsync(async () => done(session = await LoadSessionAsync(id)), $"payment {id}");
        return session!;
    }

    public Task<PaymentSession> WaitForStatusAsync(string id, PaymentStatus status) =>
        WaitForSessionAsync(id, session => session.Status == status);

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(100);
        }
    }

    public async Task<long> ProduceAsync(string key, string? payload)
    {
        using var producer = new ProducerBuilder<string, string?>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build();
        var result = await producer.ProduceAsync(Partition, new Message<string, string?> { Key = key, Value = payload });
        return result.Offset.Value;
    }

    public long CommittedOffset()
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers,
            GroupId = ConsumerGroupId,
            EnableAutoCommit = false
        }).Build();
        return consumer.Committed([Partition], TimeSpan.FromSeconds(10)).Single().Offset.Value;
    }

    public Task WaitForCommitAsync(long offset) =>
        WaitUntilAsync(() => Task.FromResult(CommittedOffset() > offset), $"commit of offset {offset}");

    public List<Message<string, string>> ReadTopic()
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers,
            GroupId = $"reader-{Guid.NewGuid():N}",
            EnableAutoCommit = false
        }).Build();
        var end = consumer.QueryWatermarkOffsets(Partition, TimeSpan.FromSeconds(10)).High.Value;
        consumer.Assign(new TopicPartitionOffset(Partition, Offset.Beginning));
        var messages = new List<Message<string, string>>();
        while (messages.Count < end)
        {
            var record = consumer.Consume(TimeSpan.FromSeconds(10))
                ?? throw new TimeoutException("Timed out reading payment.requested.");
            messages.Add(record.Message);
        }

        return messages;
    }

    private sealed record CreatedBody(string Id, string CheckoutUrl);

    private sealed class BankHandler(PaymentWorkerFixture fixture) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var reference = json.RootElement.GetProperty("gatewayReference").GetString()!;
            fixture.BankCalls.AddOrUpdate(reference, 1, (_, count) => count + 1);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class InquiryHandler(PaymentWorkerFixture fixture) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var reference = request.RequestUri!.Segments[^1];
            fixture.InquiryCalls.AddOrUpdate(reference, 1, (_, count) => count + 1);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(logs);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(ConcurrentQueue<string> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            logs.Enqueue(formatter(state, exception));
            if (exception is not null)
            {
                logs.Enqueue(exception.ToString());
            }
        }
    }
}
