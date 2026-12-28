using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MockBank.Application.Debits;
using MockBank.Infrastructure.Persistence;
using MockBank.Infrastructure.Seeding;

namespace MockBank.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("BankDb")
            ?? throw new InvalidOperationException("Connection string 'BankDb' is missing.");

        services.AddDbContext<MockBankDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<AccountSeeder>();
        services.AddScoped<IDebitStore, EfDebitStore>();

        var delayText = configuration["MockBank:SlowResponseDelay"];
        var delay = TimeSpan.TryParse(delayText, out var parsed) ? parsed : MockBankSettings.DefaultSlowResponseDelay;
        services.AddSingleton(new MockBankSettings(delay));

        return services;
    }
}
