using Microsoft.Extensions.DependencyInjection;
using MockBank.Application.Debits;

namespace MockBank.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<DebitService>();
        return services;
    }
}
