using EagleEyes.Core;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Events;

/// <summary>
/// Runs the consumer for as long as the service runs: read from the bus, screen, store, count.
/// </summary>
public sealed class EventConsumerService(
    IAiEventSource source,
    EventIngestor ingestor,
    EventCounters counters,
    IOptions<EventBusOptions> options,
    ILogger<EventConsumerService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation(
                "The AI event consumer is switched off ({Section}:Enabled is false); no subscription will be made.",
                EventBusOptions.SectionName);
            return;
        }

        SeamCompatibility.EnsureSupported(source, IAiEventSource.CurrentVersion);
        using var reporter = new Timer(
            _ => logger.LogInformation("AI event bus counters: {Counters}", counters.ToString()),
            null,
            options.Value.CounterReportInterval,
            options.Value.CounterReportInterval);

        // The loop restarts the subscription if the source itself fails, because the service must
        // not quietly stop consuming while continuing to answer /health.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await foreach (var aiEvent in source.ReadEventsAsync(stoppingToken))
                {
                    await ingestor.IngestAsync(aiEvent, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "The AI event subscription stopped with an error. Counters so far: {Counters}. Restarting it in {Delay}.",
                    counters.ToString(),
                    options.Value.ReconnectDelay);
                try
                {
                    await Task.Delay(options.Value.ReconnectDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        logger.LogInformation("The AI event consumer stopped. Final counters: {Counters}", counters.ToString());
    }
}
