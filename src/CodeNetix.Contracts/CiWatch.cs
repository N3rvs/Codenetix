using System.Globalization;
using System.Text.Json.Serialization;

namespace CodeNetix.Contracts;

/// <summary>
/// Objeto de trabajo de un fallo de CI (historia 9.4): <c>ci:&lt;owner&gt;/&lt;repo&gt;@&lt;workflowId&gt;</c>, en minúsculas. Hay
/// un objeto por workflow: el Dispatcher no crea una segunda Ejecución mientras otra del mismo workflow siga en curso.
/// </summary>
public static class CiObjectKey
{
    public const string Prefix = "ci:";

    public static string Format(string owner, string repo, long workflowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);
        return string.Create(CultureInfo.InvariantCulture, $"{Prefix}{owner.ToLowerInvariant()}/{repo.ToLowerInvariant()}@{workflowId}");
    }

    /// <summary><c>false</c> si <paramref name="objectKey"/> no es un objeto de CI.</summary>
    public static bool TryParse(string? objectKey, out string owner, out string repo, out long workflowId)
    {
        owner = string.Empty;
        repo = string.Empty;
        workflowId = 0;
        if (objectKey is null || !objectKey.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = objectKey.AsSpan(Prefix.Length);
        var slash = rest.IndexOf('/');
        var at = rest.LastIndexOf('@');
        if (slash <= 0 || at <= slash + 1 || at == rest.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(rest[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
        {
            return false;
        }

        var ownerSpan = rest[..slash];
        var repoSpan = rest[(slash + 1)..at];
        if (repoSpan.Contains('/') || !GitHubObjectKey.IsName(ownerSpan) || !GitHubObjectKey.IsName(repoSpan))
        {
            return false;
        }

        owner = ownerSpan.ToString();
        repo = repoSpan.ToString();
        workflowId = parsed;
        return true;
    }
}

/// <summary>Clave de deduplicación de un Evento de CI: un Evento por <c>(repo, workflow_id, head_sha)</c>.</summary>
public static class CiEventKey
{
    public static string Format(string owner, string repo, long workflowId, string headSha)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(headSha);
        return string.Create(CultureInfo.InvariantCulture, $"{CiObjectKey.Format(owner, repo, workflowId)}:{headSha.Trim().ToLowerInvariant()}");
    }
}

/// <summary>Repositorio de GitHub de una clave de objeto: issue (<c>github:</c>) o fallo de CI (<c>ci:</c>).</summary>
public static class WorkObjectKey
{
    public static bool TryGetRepository(string? objectKey, out string owner, out string repo)
    {
        if (GitHubObjectKey.TryParse(objectKey, out owner, out repo, out _))
        {
            return true;
        }

        return CiObjectKey.TryParse(objectKey, out owner, out repo, out _);
    }
}

/// <summary>
/// Identidad con la que CodeNetix firma sus commits (<c>RepositoryWorkspace</c>) y marca que deja en el mensaje: sirve
/// para reconocer, en el CI de la rama principal, un fallo causado por un commit de CodeNetix (antibucle, historia 9.4).
/// </summary>
public static class CodeNetixCommitIdentity
{
    public const string Name = "CodeNetix";

    public const string Email = "codenetix@users.noreply.github.com";

    /// <summary>Línea que <c>PullRequestBodyBuilder</c> añade a cada mensaje de commit.</summary>
    public const string RunTrailer = "CodeNetix-Run:";
}

// --- Puerto de GitHub Actions (solo lo implementa el módulo GitHub, AD-8) ---------------------------------------

/// <summary>Una ejecución de un workflow de GitHub Actions, con lo justo para decidir. Los textos vienen de GitHub (no confiables).</summary>
/// <param name="HeadCommitAuthorEmail">Correo del autor del commit (<c>head_commit.author.email</c>), si viene.</param>
/// <param name="HeadCommitCommitterEmail">Correo de quien hizo el commit, si viene.</param>
/// <param name="HeadCommitIsCodeNetix">El mensaje del commit lleva la marca de CodeNetix.</param>
public sealed record WorkflowRunInfo(
    long Id,
    long WorkflowId,
    string WorkflowName,
    long RunNumber,
    string HeadBranch,
    string HeadSha,
    string Event,
    string Status,
    string? Conclusion,
    string HtmlUrl,
    DateTimeOffset CreatedAt,
    string? Actor,
    string? HeadCommitAuthorEmail,
    string? HeadCommitCommitterEmail,
    bool HeadCommitIsCodeNetix);

public enum WorkflowRunQueryStatus
{
    Ok,

    /// <summary><c>304</c> al <c>ETag</c> enviado: nada ha cambiado.</summary>
    NotModified,

    /// <summary>GitHub responde 403 (o 404 en la API de Actions): a la credencial le falta permiso de Actions.</summary>
    Forbidden,

    Unavailable,
}

public sealed record WorkflowRunList(
    WorkflowRunQueryStatus Status,
    IReadOnlyList<WorkflowRunInfo> Runs,
    string? ETag,
    GitHubQueryFailure? Failure)
{
    public static WorkflowRunList NotModified(string? etag) => new(WorkflowRunQueryStatus.NotModified, [], etag, null);

    public static WorkflowRunList Forbidden(string reason) => new(WorkflowRunQueryStatus.Forbidden, [], null, new GitHubQueryFailure(reason, false, null));

    public static WorkflowRunList Unavailable(GitHubQueryFailure failure) => new(WorkflowRunQueryStatus.Unavailable, [], null, failure);
}

/// <summary>Trabajo fallido de una ejecución y su primer paso fallido.</summary>
public sealed record WorkflowJobInfo(long Id, string Name, string? Conclusion, string? FailedStep, string? HtmlUrl);

public sealed record WorkflowJobList(WorkflowRunQueryStatus Status, IReadOnlyList<WorkflowJobInfo> Jobs, GitHubQueryFailure? Failure);

/// <summary>
/// Cola del registro de un trabajo: texto crudo (no confiable) y si se ha recortado por el principio. <paramref name="Highlights"/>:
/// líneas de fallo (con contexto) halladas en todo el registro, también crudas; solo se rellena si el registro se ha recortado.
/// </summary>
public sealed record WorkflowJobLog(WorkflowRunQueryStatus Status, string? Text, bool Truncated, GitHubQueryFailure? Failure, string? Highlights = null);

/// <summary>
/// Lectura de GitHub Actions (historia 9.4). <b>Solo lectura</b>: nunca relanza, cancela ni aprueba ejecuciones. Nunca
/// lanza por errores de GitHub: los devuelve como <c>Forbidden</c> o <c>Unavailable</c>.
/// </summary>
public interface IWorkflowRunSource
{
    /// <summary>Rama por defecto del repositorio (<c>GET /repos/{o}/{r}</c>), o <c>null</c> si GitHub no responde.</summary>
    Task<string?> GetDefaultBranchAsync(string owner, string repo, CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /repos/{o}/{r}/actions/runs?branch=&amp;status=&amp;event=</c>, la primera página (las más recientes), condicional
    /// con <paramref name="etag"/>.
    /// </summary>
    Task<WorkflowRunList> ListRunsAsync(string owner, string repo, string branch, string status, string eventName, string? etag, CancellationToken cancellationToken);

    /// <summary>La ejecución completada más reciente de un workflow en una rama, o <c>null</c> en <see cref="WorkflowRunList.Runs"/> vacía.</summary>
    Task<WorkflowRunList> GetLatestCompletedRunAsync(string owner, string repo, long workflowId, string branch, CancellationToken cancellationToken);

    /// <summary><c>GET /repos/{o}/{r}/actions/runs/{id}/jobs</c>: solo los trabajos fallidos, con su paso fallido.</summary>
    Task<WorkflowJobList> ListFailedJobsAsync(string owner, string repo, long runId, CancellationToken cancellationToken);

    /// <summary>
    /// <c>GET /repos/{o}/{r}/actions/jobs/{id}/logs</c>: la redirección a la URL firmada se sigue <b>sin</b> <c>Authorization</c>
    /// y del registro solo se conservan los últimos <paramref name="maxBytes"/> bytes.
    /// </summary>
    Task<WorkflowJobLog> GetJobLogTailAsync(string owner, string repo, long jobId, int maxBytes, CancellationToken cancellationToken);

    /// <summary>¿Sigue abierta la PR <paramref name="number"/>? <c>null</c> si no se sabe.</summary>
    Task<bool?> IsPullRequestOpenAsync(string owner, string repo, long number, CancellationToken cancellationToken);
}

// --- Comprobaciones (checks) de un commit -------------------------------------------------------------------------

[JsonConverter(typeof(JsonStringEnumConverter<CommitChecksState>))]
public enum CommitChecksState
{
    /// <summary>Alguna comprobación sigue en cola o en curso (y ninguna ha fallado).</summary>
    Pending,

    Success,

    Failure,

    /// <summary>El commit no tiene comprobaciones.</summary>
    None,

    /// <summary>No se ha podido consultar (sin permiso de Checks, GitHub no responde…).</summary>
    Unavailable,
}

/// <param name="Name">Nombre (texto de GitHub, ya acotado).</param>
/// <param name="State">Estado de esta comprobación.</param>
public sealed record CommitCheck(string Name, CommitChecksState State, string? Url);

/// <param name="MissingPermission">GitHub ha respondido 403: a la credencial le falta permiso de Checks/Statuses.</param>
public sealed record CommitChecks(
    CommitChecksState State,
    int Total,
    int Succeeded,
    int Failed,
    int Pending,
    IReadOnlyList<CommitCheck> Checks,
    bool MissingPermission = false,
    string? Reason = null);

/// <summary>
/// Estado combinado de las comprobaciones de un commit (<c>check-runs</c> y <c>status</c>). Solo lectura; nunca lanza por
/// errores de GitHub (devuelve <see cref="CommitChecksState.Unavailable"/>).
/// </summary>
public interface ICommitChecksReader
{
    Task<CommitChecks> GetAsync(string owner, string repo, string sha, CancellationToken cancellationToken);
}

// --- Vigilancia de CI (la implementa Ingestion) --------------------------------------------------------------------

/// <summary>Qué hizo CodeNetix con un fallo de CI detectado.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CiFailureOutcome>))]
public enum CiFailureOutcome
{
    /// <summary>Evento aceptado: el Dispatcher crea la Ejecución.</summary>
    RunLaunched,

    /// <summary>Ya había un Evento para ese commit y workflow, o una Ejecución (o PR) de CodeNetix abierta para el workflow.</summary>
    Duplicate,

    /// <summary>La ejecución más reciente del workflow en la rama ya está en verde.</summary>
    AlreadyFixed,

    /// <summary>Se ha alcanzado el máximo de Eventos de CI del repo para hoy.</summary>
    DailyLimit,

    /// <summary>El commit que falla es de CodeNetix (antibucle).</summary>
    SelfCaused,
}

[JsonConverter(typeof(JsonStringEnumConverter<CiRepositoryStatus>))]
public enum CiRepositoryStatus
{
    /// <summary>Todavía no se ha comprobado.</summary>
    Pending,

    Ok,

    /// <summary>A la credencial le falta permiso de lectura de Actions.</summary>
    MissingPermission,

    /// <summary>GitHub no responde o ha limitado las peticiones.</summary>
    Unavailable,
}

/// <summary>Repo marcado como «Vigilar CI» y cómo fue la última comprobación.</summary>
public sealed record CiWatchedRepository(
    string FullName,
    DateTimeOffset WatchedSince,
    CiRepositoryStatus Status,
    string? Branch,
    string? Message,
    DateTimeOffset? LastCheckedAt);

/// <summary>Fallo de CI detectado y qué se hizo con él. Los textos de GitHub ya vienen acotados y sin caracteres de control.</summary>
public sealed record CiFailureInfo(
    Guid Id,
    string Repository,
    long WorkflowId,
    string Workflow,
    long WorkflowRunId,
    long RunNumber,
    string Branch,
    string HeadSha,
    string Event,
    string Conclusion,
    string RunUrl,
    DateTimeOffset FailedAt,
    DateTimeOffset DetectedAt,
    CiFailureOutcome Outcome,
    string? Detail,
    Guid? EventId,
    Guid? RunId);

/// <summary>Repos vigilados y fallos detectados (historia 9.4). Lo implementa Ingestion; lo usa Host para el Panel.</summary>
public interface ICiWatchService
{
    Task<IReadOnlyList<CiWatchedRepository>> ListWatchedAsync(CancellationToken cancellationToken);

    /// <summary>Marca o desmarca <paramref name="owner"/>/<paramref name="repo"/> (idempotente). Al marcarlo se comprueba enseguida.</summary>
    Task SetWatchedAsync(string owner, string repo, bool watched, CancellationToken cancellationToken);

    /// <summary>Hasta <paramref name="max"/> fallos, del más reciente al más antiguo.</summary>
    Task<IReadOnlyList<CiFailureInfo>> ListFailuresAsync(int max, CancellationToken cancellationToken);
}

// --- Contexto del fallo de CI para el Analista --------------------------------------------------------------------

public enum CiFailureContextStatus
{
    /// <summary>El Evento de la Ejecución no es un fallo de CI.</summary>
    NotApplicable,

    /// <summary>Fallo y registro disponibles.</summary>
    Attached,

    /// <summary>Hay fallo (del Evento) pero no registro: el análisis sigue con el resumen.</summary>
    Unavailable,
}

/// <summary>
/// Fallo de CI de una Ejecución (historia 9.4). <see cref="Title"/>, <see cref="Summary"/> y <see cref="Log"/> son texto no
/// confiable ya redactado (<see cref="UntrustedText.RenderAsDataBlock"/>); <see cref="Log"/> son las colas de los registros
/// de los trabajos fallidos, sin colores ni marcas de tiempo. <see cref="Reason"/> no lleva secretos ni texto del registro.
/// </summary>
public sealed record CiFailureContext(
    CiFailureContextStatus Status,
    CiFailureInfo? Failure = null,
    UntrustedText? Title = null,
    UntrustedText? Summary = null,
    UntrustedText? Log = null,
    int Jobs = 0,
    int Characters = 0,
    bool Truncated = false,
    string? Reason = null)
{
    public static readonly CiFailureContext NotApplicable = new(CiFailureContextStatus.NotApplicable);
}

/// <summary>Contexto del fallo de CI del Evento de una Ejecución. Lo implementa Ingestion; nunca lanza por errores de GitHub.</summary>
public interface ICiFailureContextProvider
{
    Task<CiFailureContext> GetForEventAsync(Guid eventId, CancellationToken cancellationToken);
}
