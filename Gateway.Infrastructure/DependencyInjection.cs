using Gateway.Application.Checkout;
using Gateway.Application.Expiry;
using Gateway.Application.Inquiry;
using Gateway.Application.Outbox;
using Gateway.Application.PaymentSessions;
using Gateway.Application.Webhooks;
using Gateway.Infrastructure.Bank;
using Gateway.Infrastructure.Webhooks;
using Gateway.Infrastructure.Messaging;
using Gateway.Infrastructure.Persistence;
using Gateway.Infrastructure.Security;
using Gateway.Infrastructure.Seeding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.Infrastructure;

public static class DependencyInjection
{
    private const string DefaultConsumerGroupId = "payment-worker";
    private const int DefaultOutboxBatchSize = 50;

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("GatewayDb")
            ?? throw new InvalidOperationException("Connection string 'GatewayDb' is missing.");

        services.AddDbContext<GatewayDbContext>(options => options.UseNpgsql(connectionString));
        services.AddSingleton<WebhookSecretProtector>();
        services.AddScoped<MerchantSeeder>();
        services.AddScoped<IPaymentSessionStore, EfPaymentSessionStore>();
        services.AddScoped<ICheckoutStore, EfCheckoutStore>();
        services.AddSingleton(new CheckoutSettings(configuration["Checkout:PublicBaseUrl"] ?? string.Empty));

        var testAccounts = configuration.GetSection("Checkout:TestAccounts")
            .GetChildren()
            .Select(child => child.Value)
            .OfType<string>()
            .ToArray();
        services.AddSingleton(new CheckoutFlowSettings(
            testAccounts,
            ReadDuration(configuration["Bank:InquiryDelay"], TimeSpan.FromSeconds(5))));

        services.AddScoped<IOutboxStore, EfOutboxStore>();
        services.AddScoped<IWebhookStore, EfWebhookStore>();

        // Gateway.Api shares this registration without a bank address; AddWorkerMessaging requires one.
        services.AddHttpClient<IBankClient, HttpBankClient>(client => ConfigureBankClient(client, configuration));

        return services;
    }

    private static void ConfigureBankClient(HttpClient client, IConfiguration configuration)
    {
        var bankBaseUrl = configuration["Bank:BaseUrl"];
        if (!string.IsNullOrWhiteSpace(bankBaseUrl))
        {
            client.BaseAddress = new Uri(bankBaseUrl.TrimEnd('/') + "/");
        }

        client.Timeout = ReadBankTimeout(configuration);
    }

    private static TimeSpan ReadBankTimeout(IConfiguration configuration)
    {
        return ReadDuration(configuration["Bank:Timeout"], TimeSpan.FromSeconds(3));
    }

    public static IServiceCollection AddWorkerMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        var bootstrapServers = Require(configuration, "Kafka:BootstrapServers");
        Require(configuration, "Bank:BaseUrl");

        var groupId = configuration["Kafka:ConsumerGroupId"];
        services.AddSingleton(new KafkaSettings(
            bootstrapServers,
            string.IsNullOrWhiteSpace(groupId) ? DefaultConsumerGroupId : groupId));

        var batchSize = int.TryParse(configuration["Outbox:BatchSize"], out var parsed) && parsed > 0
            ? parsed
            : DefaultOutboxBatchSize;
        services.AddSingleton(new OutboxSettings(
            ReadDuration(configuration["Outbox:PollInterval"], TimeSpan.FromSeconds(1)),
            batchSize,
            ReadDuration(configuration["Outbox:PublishTimeout"], TimeSpan.FromSeconds(10))));
        services.AddSingleton(new PaymentWorkerSettings(
            ReadDuration(configuration["PaymentWorker:RetryDelay"], TimeSpan.FromSeconds(2))));

        services.AddSingleton(ReadInquirySettings(configuration));
        services.AddSingleton(ReadExpirySettings(configuration));
        services.AddScoped<IInquiryStore, EfInquiryStore>();
        services.AddScoped<IExpiryStore, EfExpiryStore>();
        services.AddSingleton(ReadWebhookSettings(configuration));
        services.AddHttpClient<IWebhookSender, HttpWebhookSender>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<IBankInquiryClient, HttpBankInquiryClient>(client => ConfigureBankClient(client, configuration));
        services.AddSingleton<IMessagePublisher, KafkaMessagePublisher>();
        services.AddSingleton<KafkaTopicInitializer>();
        return services;
    }

    // GetValue keeps out-of-range values so InquirySettings.Validate can reject them at startup.
    public static InquirySettings ReadInquirySettings(IConfiguration configuration)
    {
        return new InquirySettings(
            configuration.GetValue("Inquiry:Enabled", true),
            configuration.GetValue("Inquiry:PollInterval", TimeSpan.FromSeconds(1)),
            configuration.GetValue("Inquiry:BatchSize", 20),
            configuration.GetValue("Inquiry:MaxAttempts", 5),
            configuration.GetValue("Inquiry:BaseDelay", TimeSpan.FromSeconds(10)),
            configuration.GetValue("Inquiry:MaxDelay", TimeSpan.FromMinutes(1)),
            configuration.GetValue("Inquiry:StaleAfter", TimeSpan.FromMinutes(1)),
            ReadBankTimeout(configuration));
    }

    public static WebhookSettings ReadWebhookSettings(IConfiguration configuration)
    {
        var groupId = configuration["Webhook:ConsumerGroupId"];
        return new WebhookSettings(
            configuration.GetValue("Webhook:Enabled", true),
            configuration.GetValue("Webhook:Timeout", TimeSpan.FromSeconds(5)),
            configuration.GetValue("Webhook:RetryDelays:10s", TimeSpan.FromSeconds(10)),
            configuration.GetValue("Webhook:RetryDelays:1m", TimeSpan.FromMinutes(1)),
            configuration.GetValue("Webhook:RetryDelays:5m", TimeSpan.FromMinutes(5)),
            string.IsNullOrWhiteSpace(groupId) ? "webhook-worker" : groupId);
    }

    public static ExpirySettings ReadExpirySettings(IConfiguration configuration)
    {
        return new ExpirySettings(
            configuration.GetValue("Expiry:Enabled", true),
            configuration.GetValue("Expiry:PollInterval", TimeSpan.FromSeconds(5)),
            configuration.GetValue("Expiry:BatchSize", 50));
    }

    private static string Require(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"Configuration '{key}' is missing.")
            : value;
    }

    private static TimeSpan ReadDuration(string? value, TimeSpan fallback)
    {
        return TimeSpan.TryParse(value, out var parsed) && parsed > TimeSpan.Zero ? parsed : fallback;
    }
}
