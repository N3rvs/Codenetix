namespace CodeNetix.Ingestion.Features.WatchCi;

/// <summary>
/// Opciones de vigilancia del CI de GitHub Actions (historia 9.4). Los repositorios vigilados viven en SQLite
/// (<c>ing_ci_watched_repos</c>, marcados desde el Panel); aquí solo se ajustan el intervalo, el tope diario y los eventos.
/// </summary>
public sealed class CiWatchOptions
{
    public const int DefaultIntervalSeconds = 300;
    public const int MinIntervalSeconds = 60;
    public const int MaxIntervalSeconds = 86_400;

    public const int DefaultDailyLimitPerRepo = 3;
    public const int MaxDailyLimitPerRepo = 1000;

    /// <summary>32 KiB por trabajo fallido.</summary>
    public const int MaxJobLogBytes = 32 * 1024;

    /// <summary>64 KiB en total entre todos los trabajos fallidos de la ejecución.</summary>
    public const int MaxTotalLogBytes = 64 * 1024;

    public static readonly IReadOnlyList<string> DefaultEvents = ["push", "schedule", "workflow_dispatch"];

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(DefaultIntervalSeconds);

    public int DailyLimitPerRepo { get; set; } = DefaultDailyLimitPerRepo;

    /// <summary>Eventos de GitHub Actions que se vigilan en la rama principal (<c>push</c>, <c>schedule</c>, <c>workflow_dispatch</c>).</summary>
    public List<string> Events { get; set; } = [.. DefaultEvents];

    /// <summary>Plazo total para descargar los trabajos y colas de registros de una ejecución fallida.</summary>
    public TimeSpan ContextTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public static bool IsAllowedEventName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return trimmed.Length is >= 1 and <= 40
            && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }
}
