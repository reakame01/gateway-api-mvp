using Gateway.Application.Checkout;
using Gateway.Application.Outbox;
using Gateway.Application.PaymentSessions;
using Gateway.Infrastructure.Bank;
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

        // Gateway.Api shares this registration without a bank address; AddWorkerMessaging requires one.
        var bankBaseUrl = configuration["Bank:BaseUrl"];
        var bankTimeout = ReadDuration(configuration["Bank:Timeout"], TimeSpan.FromSeconds(3));
        services.AddHttpClient<IBankClient, HttpBankClient>(client =>
        {
            if (!string.IsNullOrWhiteSpace(bankBaseUrl))
            {
                client.BaseAddress = new Uri(bankBaseUrl.TrimEnd('/') + "/");
            }

            client.Timeout = bankTimeout;
        });

        return services;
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

        services.AddSingleton<IMessagePublisher, KafkaMessagePublisher>();
        services.AddSingleton<KafkaTopicInitializer>();
        return services;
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
