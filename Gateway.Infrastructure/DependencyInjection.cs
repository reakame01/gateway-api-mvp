using Gateway.Application.PaymentSessions;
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
        services.AddSingleton(new CheckoutSettings(configuration["Checkout:PublicBaseUrl"] ?? string.Empty));

        return services;
    }
}
