using Gateway.Application.Checkout;
using Gateway.Application.Expiry;
using Gateway.Application.Inquiry;
using Gateway.Application.Outbox;
using Gateway.Application.Payments;
using Gateway.Application.PaymentSessions;
using Gateway.Application.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Gateway.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<PaymentSessionService>();
        services.AddScoped<CheckoutService>();
        services.AddScoped<WebhookResendService>();
        return services;
    }

    // Kept apart from AddApplication because Gateway.Api has no broker to publish to.
    public static IServiceCollection AddWorkerApplication(this IServiceCollection services)
    {
        services.AddScoped<OutboxPublisher>();
        services.AddScoped<PaymentProcessor>();
        services.AddScoped<InquiryProcessor>();
        services.AddScoped<ExpiryProcessor>();
        services.AddScoped<WebhookProcessor>();
        return services;
    }
}
