using CodeNetix.Contracts;

namespace CodeNetix.Host.Configuration;

/// <summary>
/// Implementación de <see cref="IInstanceHealth"/>. La publica <see cref="StartupReconciler"/> al arrancar y, desde la
/// historia 8.1, <see cref="PanelSecretsService"/> / <see cref="DiagnosticHealthMonitor"/> al resolverse los motivos
/// en vivo (solo <c>Diagnostic</c> → <c>Ready</c> o <c>Diagnostic</c>: una instancia <c>Ready</c> no se degrada).
/// </summary>
internal sealed class InstanceHealth : IInstanceHealth
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Snapshot _current = new(InstanceHealthStatus.Starting, [], []);
    private volatile IReadOnlyList<string> _startupReasons = [];

    public InstanceHealthStatus Status => _current.Status;

    public IReadOnlyList<string> Reasons => _current.Reasons;

    public IReadOnlyList<InstanceHealthReason> Details => _current.Details;

    /// <summary>
    /// Motivos del arranque que solo se resuelven reiniciando (p. ej. Ejecuciones que la reconciliación no pudo cerrar):
    /// una reevaluación posterior los conserva.
    /// </summary>
    public IReadOnlyList<string> StartupReasons => _startupReasons;

    public Task WhenReadyAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    /// <summary>Lectura atómica de estado y motivos (para puntos internos).</summary>
    public (InstanceHealthStatus Status, IReadOnlyList<string> Reasons) Read()
    {
        var current = _current;
        return (current.Status, current.Reasons);
    }

    /// <summary>Lectura atómica de estado, motivos y detalles estructurados (para <c>/api/health</c>).</summary>
    public (InstanceHealthStatus Status, IReadOnlyList<string> Reasons, IReadOnlyList<InstanceHealthReason> Details) ReadWithDetails()
    {
        var current = _current;
        return (current.Status, current.Reasons, current.Details);
    }

    public void RecordStartupReasons(IReadOnlyList<string> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        _startupReasons = [.. reasons];
    }

    public void MarkReady()
    {
        _current = new Snapshot(InstanceHealthStatus.Ready, [], []);
        _ready.TrySetResult();
    }

    public void MarkDiagnostic(IReadOnlyList<string> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        var copy = reasons.ToArray();
        var details = copy.Select(InstanceHealthClassifier.Classify).ToArray();
        _current = new Snapshot(InstanceHealthStatus.Diagnostic, copy, details);
    }

    private sealed record Snapshot(
        InstanceHealthStatus Status,
        IReadOnlyList<string> Reasons,
        IReadOnlyList<InstanceHealthReason> Details);
}
