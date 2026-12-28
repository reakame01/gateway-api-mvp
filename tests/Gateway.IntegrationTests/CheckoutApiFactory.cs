extern alias MockBankApi;

using System.Collections.Concurrent;
using Gateway.Application.Checkout;
using Gateway.Infrastructure.Bank;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;

namespace Gateway.IntegrationTests;

public sealed class CheckoutApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _gatewayDb = NewDatabase("gateway_db");
    private readonly PostgreSqlContainer _bankDb = NewDatabase("bank_db");

    public WebApplicationFactory<MockBankApi::Program> Bank { get; private set; } = null!;

    public ConcurrentQueue<string> Logs { get; } = new();

    public ConcurrentDictionary<string, int> BankCalls { get; } = new();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_gatewayDb.StartAsync(), _bankDb.StartAsync());
        Bank = new BankFactory(_bankDb.GetConnectionString());
        _ = Bank.Server;
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await Bank.DisposeAsync();
        await Task.WhenAll(_gatewayDb.DisposeAsync().AsTask(), _bankDb.DisposeAsync().AsTask());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:GatewayDb", _gatewayDb.GetConnectionString());
        builder.UseSetting("Database:ApplyMigrationsOnStartup", "true");
        builder.UseSetting("Bank:BaseUrl", "http://mock-bank.test");
        builder.UseSetting("Bank:Timeout", "00:00:02");
        builder.ConfigureLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
            logging.AddProvider(new CapturingLoggerProvider(Logs));
        });
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<IBankClient, HttpBankClient>()
                .ConfigurePrimaryHttpMessageHandler(() => new CountingHandler(BankCalls)
                {
                    InnerHandler = Bank.Server.CreateHandler()
                });
        });
    }

    private static PostgreSqlContainer NewDatabase(string name) => new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase(name)
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private sealed class BankFactory(string connectionString) : WebApplicationFactory<MockBankApi::Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:BankDb", connectionString);
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "true");
            // Longer than the gateway's Bank:Timeout so the delayed account times out.
            builder.UseSetting("MockBank:SlowResponseDelay", "00:00:10");
        }
    }

    private sealed class CountingHandler(ConcurrentDictionary<string, int> calls) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = System.Text.Json.JsonDocument.Parse(body);
            var reference = json.RootElement.GetProperty("gatewayReference").GetString()!;
            calls.AddOrUpdate(reference, 1, (_, count) => count + 1);
            return await base.SendAsync(request, cancellationToken);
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
