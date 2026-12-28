using Gateway.Application.Inquiry;
using Gateway.Domain;

namespace Gateway.Worker;

public sealed class InquiryService(
    IServiceScopeFactory scopeFactory,
    InquirySettings settings,
    ILogger<InquiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var session in await ListDueAsync(stoppingToken))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await ProcessAsync(session, stoppingToken);
                }
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Keep the loop alive; due sessions stay in gateway_db for the next round.
                logger.LogWarning(ex, "Listing due inquiries failed and will retry.");
            }

            try
            {
                await Task.Delay(settings.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<IReadOnlyList<PaymentSession>> ListDueAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<InquiryProcessor>().ListDueAsync(cancellationToken);
    }

    private async Task ProcessAsync(PaymentSession session, CancellationToken cancellationToken)
    {
        try
        {
            // A scope per session keeps a failed DbContext from affecting the next one.
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<InquiryProcessor>()
                .ProcessAsync(session, cancellationToken);

            // Log only the payment id; the session also carries the checkout token.
            logger.LogInformation(
                "Inquiry {Attempt} for payment {PaymentId}: {Result}.",
                session.InquiryCount,
                session.Id,
                result);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The claim's next_inquiry_at brings this session back later, so move on to the others.
            logger.LogWarning(ex, "Inquiry for payment {PaymentId} failed and will retry.", session.Id);
        }
    }
}
