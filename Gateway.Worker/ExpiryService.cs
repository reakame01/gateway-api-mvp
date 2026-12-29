using Gateway.Application.Expiry;

namespace Gateway.Worker;

public sealed class ExpiryService(
    IServiceScopeFactory scopeFactory,
    ExpirySettings settings,
    ILogger<ExpiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var expired = await scope.ServiceProvider.GetRequiredService<ExpiryProcessor>()
                    .ExpireDueAsync(stoppingToken);
                if (expired > 0)
                {
                    logger.LogInformation("Expired {Count} overdue payment sessions.", expired);
                }
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Overdue CREATED rows stay in gateway_db for the next round.
                logger.LogWarning(ex, "Expiring overdue sessions failed and will retry.");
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
}
