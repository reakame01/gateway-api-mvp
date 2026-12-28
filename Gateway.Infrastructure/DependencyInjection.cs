using Gateway.Application.Checkout;
using Gateway.Application.PaymentSessions;
using Gateway.Infrastructure.Bank;
using Gateway.Infrastructure.Persistence;
using Gateway.Infrastructure.Security;
using Gateway.Infrastructure.Seeding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.Infrastructure;

public static class DependencyInjection
{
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

        // Gateway.Worker shares this registration without a bank address, so a missing BaseUrl is allowed here.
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

    private static TimeSpan ReadDuration(string? value, TimeSpan fallback)
    {
        return TimeSpan.TryParse(value, out var parsed) && parsed > TimeSpan.Zero ? parsed : fallback;
    }
}
