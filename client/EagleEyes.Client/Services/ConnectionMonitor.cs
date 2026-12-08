using EagleEyes.Client.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EagleEyes.Client.Services;

/// <summary>Publishes the backend connection state.</summary>
public interface IConnectionMonitor
{
    ConnectionSnapshot Current { get; }

    /// <summary>Raised on a background thread whenever the snapshot changes. UI code must marshal.</summary>
    event Action<ConnectionSnapshot>? Changed;
}

/// <summary>
/// Polls the catalog forever. While healthy it polls every HealthPollSeconds; after a failure it retries
/// with exponential backoff plus jitter, capped at ReconnectMaxDelaySeconds. Never exits on errors.
/// </summary>
public sealed class ConnectionMonitor(
    ICameraCatalog catalog,
    IOptions<ClientSettings> options,
    ILogger<ConnectionMonitor> logger) : BackgroundService, IConnectionMonitor
{
    private readonly ClientSettings _s = options.Value;
    private ConnectionSnapshot _current = new(ConnectionState.Connecting, null, 0, null, null, []);

    public ConnectionSnapshot Current => Volatile.Read(ref _current);

    public event Action<ConnectionSnapshot>? Changed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var cameras = await catalog.ListCamerasAsync(stoppingToken).ConfigureAwait(false);
                if (failures > 0 || Current.State != ConnectionState.Connected)
                    logger.LogInformation("Connected to backend ({Count} cameras)", cameras.Count);
                failures = 0;
                Publish(new ConnectionSnapshot(ConnectionState.Connected, null, 0, null, DateTimeOffset.Now, cameras));
                delay = TimeSpan.FromSeconds(_s.HealthPollSeconds);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // CatalogUnavailableException is the expected case (it wraps RpcException); anything else is
                // a bug we still must survive, so it is logged with its stack trace.
                if (ex is CatalogUnavailableException)
                    logger.LogWarning("Backend call failed: {Message}", ex.Message);
                else
                    logger.LogError(ex, "Unexpected error while polling the backend");

                failures++;
                delay = ComputeBackoff(failures);
                var wasConnected = Current.LastConnectedAt is not null;
                Publish(Current with
                {
                    State = wasConnected ? ConnectionState.Reconnecting : ConnectionState.Disconnected,
                    LastError = ex.Message,
                    FailedAttempts = failures,
                    NextRetryAt = DateTimeOffset.Now + delay,
                });
            }

            try { await Task.Delay(delay, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private TimeSpan ComputeBackoff(int failures)
    {
        var seconds = _s.ReconnectInitialDelaySeconds * Math.Pow(_s.ReconnectBackoffFactor, failures - 1);
        seconds = Math.Min(seconds, _s.ReconnectMaxDelaySeconds);
        var jitter = 1 + (Random.Shared.NextDouble() * 2 - 1) * _s.ReconnectJitterFraction;
        return TimeSpan.FromSeconds(Math.Max(0.1, seconds * jitter));
    }

    private void Publish(ConnectionSnapshot snapshot)
    {
        Volatile.Write(ref _current, snapshot);
        try { Changed?.Invoke(snapshot); }
        catch (Exception ex) { logger.LogError(ex, "A connection listener threw"); }
    }
}
