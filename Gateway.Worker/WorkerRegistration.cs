using Gateway.Application;
using Gateway.Infrastructure;

namespace Gateway.Worker;

public static class WorkerRegistration
{
    public static IServiceCollection AddGatewayWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddApplication();
        services.AddWorkerApplication();
        services.AddInfrastructure(configuration);
        services.AddWorkerMessaging(configuration);
        services.AddHostedService<OutboxPublisherService>();
        services.AddHostedService<PaymentConsumerService>();

        var inquiry = Infrastructure.DependencyInjection.ReadInquirySettings(configuration);
        inquiry.Validate();
        if (inquiry.Enabled)
        {
            services.AddHostedService<InquiryService>();
        }

        return services;
    }
}
