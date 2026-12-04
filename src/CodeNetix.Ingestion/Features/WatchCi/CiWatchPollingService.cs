using CodeNetix.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeNetix.Ingestion.Features.WatchCi;

/// <summary>
/// <c>BackgroundService</c> de vigilancia de CI (historia 9.4), solo en <c>serve</c>. Espera a que la instancia esté
/// <c>Ready</c> (en <c>Diagnostic</c> no ejecuta ciclos) y lanza ciclos cada intervalo (5 minutos por defecto) o al
/// activarse la vigilancia de un repositorio desde el Panel.
/// </summary>
internal sealed partial class CiWatchPollingService(
    CiWatchPoller poller,
    IOptions<CiWatchOptions> options,
    IInstanceHealth health,
    ILogger<CiWatchPollingService> logger) : BackgroundService
{
    public static readonly TimeSpan MaxRateLimitWait = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await health.WhenReadyAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = options.Value.Interval > TimeSpan.Zero
                ? options.Value.Interval
                : TimeSpan.FromSeconds(CiWatchOptions.DefaultIntervalSeconds);
            var nextDelay = interval;

            try
            {
                var result = await poller.RunCycleAsync(stoppingToken).ConfigureAwait(false);
                if (result.RateLimited)
                {
                    nextDelay = Backoff(interval, result.RetryAfter);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogCycleFailed(ex);
            }

            try
            {
                await poller.WaitForNextTickOrWakeAsync(nextDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal static TimeSpan Backoff(TimeSpan interval, TimeSpan? retryAfter)
    {
        var max = interval > MaxRateLimitWait ? interval : MaxRateLimitWait;
        if (retryAfter is not { } wait || wait <= interval)
        {
            return interval;
        }

        return wait > max ? max : wait;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Vigilar CI: fallo inesperado en el bucle de sondeo; se reintenta en el siguiente ciclo.")]
    private partial void LogCycleFailed(Exception exception);
}
