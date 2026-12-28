using Gateway.Application.Checkout;
using Gateway.Application.PaymentSessions;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<PaymentSessionService>();
        services.AddScoped<CheckoutService>();
        return services;
    }
}
