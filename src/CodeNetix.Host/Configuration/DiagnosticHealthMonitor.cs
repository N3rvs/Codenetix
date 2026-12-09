using CodeNetix.Contracts;

namespace CodeNetix.Host.Configuration;

/// <summary>
/// Mientras la instancia está en <see cref="InstanceHealthStatus.Diagnostic"/> (p. ej. Docker cerrado al arrancar),
/// vuelve a comprobar la salud en vivo cada 5 segundos para pasar a <c>Ready</c> sin reiniciar (historia 10.7).
/// </summary>
internal sealed class DiagnosticHealthMonitor(
    InstanceHealth health,
    PanelSecretsService secretsService,
    TimeProvider time) : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested && health.Status == InstanceHealthStatus.Starting)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), time, stoppingToken).ConfigureAwait(false);
        }

        while (!stoppingToken.IsCancellationRequested && health.Status == InstanceHealthStatus.Diagnostic)
        {
            await Task.Delay(PollInterval, time, stoppingToken).ConfigureAwait(false);
            if (stoppingToken.IsCancellationRequested || health.Status != InstanceHealthStatus.Diagnostic)
            {
                break;
            }

            try
            {
                await secretsService.ReevaluateHealthWithTimeoutAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Se reintentará en el siguiente ciclo.
            }
        }
    }
}
