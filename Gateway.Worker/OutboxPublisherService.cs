using Gateway.Application.Outbox;
using Gateway.Infrastructure.Messaging;

namespace Gateway.Worker;

public sealed class OutboxPublisherService(
    IServiceScopeFactory scopeFactory,
    OutboxSettings settings,
    KafkaTopicInitializer topics,
    ILogger<OutboxPublisherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var topicsReady = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!topicsReady)
                {
                    await topics.EnsureTopicsAsync(stoppingToken);
                    topicsReady = true;
                }

                await using var scope = scopeFactory.CreateAsyncScope();
                var publisher = scope.ServiceProvider.GetRequiredService<OutboxPublisher>();
                var result = await publisher.PublishPendingAsync(stoppingToken);
                if (result.Published > 0)
                {
                    logger.LogInformation("Published {Count} outbox messages.", result.Published);
                }

                if (result.Failure is not null)
                {
                    logger.LogWarning(result.Failure, "Outbox publishing stopped early and will retry.");
                }
                else if (result.Published == settings.BatchSize)
                {
                    // A full batch suggests more backlog, so continue without waiting.
                    continue;
                }
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Keep the loop alive; pending rows remain in the outbox for the next round.
                logger.LogWarning(ex, "Outbox publishing failed and will retry.");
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
