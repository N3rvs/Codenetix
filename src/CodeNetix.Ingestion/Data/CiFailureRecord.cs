using CodeNetix.Contracts;

namespace CodeNetix.Ingestion.Data;

/// <summary>Fila de <c>ing_ci_failures</c>: fallo de GitHub Actions detectado en un repositorio vigilado y su desenlace (historia 9.4).</summary>
internal sealed class CiFailureRecord
{
    public Guid Id { get; set; }

    /// <summary><c>owner/repo</c> en minúsculas.</summary>
    public string Repository { get; set; } = string.Empty;

    public long WorkflowId { get; set; }

    public string Workflow { get; set; } = string.Empty;

    public long WorkflowRunId { get; set; }

    public long RunNumber { get; set; }

    public string Branch { get; set; } = string.Empty;

    public string HeadSha { get; set; } = string.Empty;

    public string Event { get; set; } = string.Empty;

    public string Conclusion { get; set; } = string.Empty;

    public string RunUrl { get; set; } = string.Empty;

    public DateTimeOffset FailedAt { get; set; }

    public DateTimeOffset DetectedAt { get; set; }

    public CiFailureOutcome Outcome { get; set; }

    public string? Detail { get; set; }

    public Guid? EventId { get; set; }

    public CiFailureInfo ToInfo(Guid? runId) => new(
        Id,
        Repository,
        WorkflowId,
        Workflow,
        WorkflowRunId,
        RunNumber,
        Branch,
        HeadSha,
        Event,
        Conclusion,
        RunUrl,
        FailedAt,
        DetectedAt,
        Outcome,
        Detail,
        EventId,
        runId);
}
