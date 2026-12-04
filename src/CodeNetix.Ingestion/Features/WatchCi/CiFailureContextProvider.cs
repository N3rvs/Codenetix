using System.Globalization;
using System.Text;
using CodeNetix.Contracts;
using CodeNetix.Ingestion.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeNetix.Ingestion.Features.WatchCi;

/// <summary>
/// Obtiene los trabajos fallidos y las colas saneadas/redactadas de sus registros para el Analista (historia 9.4, AD-5):
/// 32 KiB máximo por trabajo fallido, 64 KiB máximo en total, sin colores ANSI ni marcas de tiempo, redactados con
/// <see cref="ISecretRedactor"/> y envueltos en <see cref="UntrustedText"/>.
/// </summary>
internal sealed partial class CiFailureContextProvider(
    IDbContextFactory<IngestionDbContext> contextFactory,
    IWorkflowRunSource workflowRuns,
    IOptions<CiWatchOptions> options,
    ISecretRedactor redactor,
    ILogger<CiFailureContextProvider> logger) : ICiFailureContextProvider
{
    public async Task<CiFailureContext> GetForEventAsync(Guid eventId, CancellationToken cancellationToken)
    {
        CiEventPayload? payload;
        CiFailureInfo? failureInfo;

        await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var eventRow = await context.Events
                .AsNoTracking()
                .Where(e => e.Id == eventId)
                .Select(e => new { e.Source, e.PayloadJson, e.RunId, e.ReceivedAt })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (eventRow is null || eventRow.Source != EventSource.GitHubActions)
            {
                return CiFailureContext.NotApplicable;
            }

            payload = CiEventPayload.TryDeserialize(eventRow.PayloadJson);
            if (payload is null)
            {
                return new CiFailureContext(
                    CiFailureContextStatus.Unavailable,
                    Reason: "el Evento de CI no contiene datos válidos");
            }

            var record = await context.CiFailures
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.EventId == eventId, cancellationToken)
                .ConfigureAwait(false);
            failureInfo = record?.ToInfo(eventRow.RunId) ?? new CiFailureInfo(
                eventId,
                payload.Repository,
                payload.WorkflowId,
                payload.Workflow,
                payload.WorkflowRunId,
                payload.RunNumber,
                payload.Branch,
                payload.HeadSha,
                payload.Event,
                payload.Conclusion,
                payload.RunUrl,
                payload.FailedAt,
                eventRow.ReceivedAt,
                CiFailureOutcome.RunLaunched,
                null,
                eventId,
                eventRow.RunId);
        }

        var parts = payload.Repository.Split('/', 2);
        if (parts.Length != 2 || !GitHubObjectKey.IsName(parts[0]) || !GitHubObjectKey.IsName(parts[1]))
        {
            return new CiFailureContext(
                CiFailureContextStatus.Unavailable,
                Failure: failureInfo,
                Reason: "el repositorio del Evento de CI no es válido");
        }

        var (owner, repo) = (parts[0], parts[1]);
        var baseTitle = UntrustedText.From(redactor.Redact(
            string.Create(CultureInfo.InvariantCulture, $"Fallo de CI en {payload.Workflow} (#{payload.RunNumber} en {payload.Branch})")));
        var baseSummary = BuildSummary(payload, [], redactor);

        var timeout = options.Value.ContextTimeout > TimeSpan.Zero ? options.Value.ContextTimeout : TimeSpan.FromSeconds(60);
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(timeout);

        try
        {
            var jobsResult = await workflowRuns.ListFailedJobsAsync(owner, repo, payload.WorkflowRunId, total.Token).ConfigureAwait(false);
            if (jobsResult.Status is WorkflowRunQueryStatus.Forbidden or WorkflowRunQueryStatus.Unavailable)
            {
                var reason = redactor.Redact(jobsResult.Failure?.Reason ?? "no se pudieron obtener los trabajos fallidos");
                LogUnavailable(payload.Repository, payload.WorkflowRunId, reason);
                return new CiFailureContext(
                    CiFailureContextStatus.Unavailable,
                    Failure: failureInfo,
                    Title: baseTitle,
                    Summary: baseSummary,
                    Reason: reason);
            }

            var summaryWithJobs = BuildSummary(payload, jobsResult.Jobs, redactor);
            if (jobsResult.Jobs.Count == 0)
            {
                const string NoJobsReason = "la ejecución fallida no expone trabajos con conclusión failure o timed_out";
                LogUnavailable(payload.Repository, payload.WorkflowRunId, NoJobsReason);
                return new CiFailureContext(
                    CiFailureContextStatus.Unavailable,
                    Failure: failureInfo,
                    Title: baseTitle,
                    Summary: summaryWithJobs,
                    Reason: NoJobsReason);
            }

            var combinedLogs = new StringBuilder();
            var usedBytes = 0;
            var attachedJobs = 0;
            var anyTruncated = false;
            string? firstError = null;

            foreach (var job in jobsResult.Jobs)
            {
                var remainingTotal = CiWatchOptions.MaxTotalLogBytes - usedBytes;
                if (remainingTotal <= 256)
                {
                    anyTruncated = true;
                    break;
                }

                var header = BuildJobHeader(job, redactor);
                var headerBytes = Encoding.UTF8.GetByteCount(header);
                if (headerBytes + 128 > remainingTotal)
                {
                    anyTruncated = true;
                    break;
                }

                var jobBudget = Math.Min(CiWatchOptions.MaxJobLogBytes, remainingTotal - headerBytes);
                var logResult = await workflowRuns.GetJobLogTailAsync(owner, repo, job.Id, CiWatchOptions.MaxJobLogBytes, total.Token).ConfigureAwait(false);
                if (logResult.Status != WorkflowRunQueryStatus.Ok || string.IsNullOrWhiteSpace(logResult.Text))
                {
                    firstError ??= logResult.Failure?.Reason;
                    continue;
                }

                var (cleanText, jobTruncated) = CiLogSanitizer.BuildJobExcerpt(
                    logResult.Text,
                    logResult.Truncated,
                    logResult.Highlights,
                    jobBudget,
                    redactor);
                if (string.IsNullOrWhiteSpace(cleanText))
                {
                    continue;
                }

                if (combinedLogs.Length > 0)
                {
                    combinedLogs.Append("\n\n");
                    usedBytes += 2;
                }

                combinedLogs.Append(header);
                combinedLogs.Append(cleanText);
                usedBytes += headerBytes + Encoding.UTF8.GetByteCount(cleanText);
                attachedJobs++;
                anyTruncated |= jobTruncated;
            }

            if (attachedJobs == 0)
            {
                var reason = redactor.Redact(firstError ?? "no se pudo descargar el registro de los trabajos fallidos");
                LogUnavailable(payload.Repository, payload.WorkflowRunId, reason);
                return new CiFailureContext(
                    CiFailureContextStatus.Unavailable,
                    Failure: failureInfo,
                    Title: baseTitle,
                    Summary: summaryWithJobs,
                    Reason: reason);
            }

            var finalLog = combinedLogs.ToString();
            var (boundedTotal, totalTruncated) = CiLogSanitizer.KeepUtf8Tail(finalLog, CiWatchOptions.MaxTotalLogBytes);
            anyTruncated |= totalTruncated;

            LogAttached(payload.Repository, payload.WorkflowRunId, attachedJobs, boundedTotal.Length, anyTruncated);
            return new CiFailureContext(
                CiFailureContextStatus.Attached,
                Failure: failureInfo,
                Title: baseTitle,
                Summary: summaryWithJobs,
                Log: UntrustedText.From(boundedTotal),
                Jobs: attachedJobs,
                Characters: boundedTotal.Length,
                Truncated: anyTruncated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = string.Create(CultureInfo.InvariantCulture, $"tiempo agotado al obtener el registro de Actions ({timeout.TotalSeconds:0} s)");
            LogUnavailable(payload.Repository, payload.WorkflowRunId, reason);
            return new CiFailureContext(
                CiFailureContextStatus.Unavailable,
                Failure: failureInfo,
                Title: baseTitle,
                Summary: baseSummary,
                Reason: reason);
        }
    }

    internal static UntrustedText BuildSummary(
        CiEventPayload payload,
        IReadOnlyList<WorkflowJobInfo> jobs,
        ISecretRedactor redactor)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Repositorio: {payload.Repository}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Workflow: {payload.Workflow} (ejecución #{payload.RunNumber}, id {payload.WorkflowRunId})"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Rama: {payload.Branch}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Commit: {payload.HeadSha}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Evento: {payload.Event} · Conclusión: {payload.Conclusion}"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Enlace a la ejecución: {payload.RunUrl}"));

        if (jobs.Count > 0)
        {
            sb.AppendLine("Trabajos fallidos:");
            foreach (var job in jobs)
            {
                var stepPart = string.IsNullOrWhiteSpace(job.FailedStep) ? string.Empty : $" — paso fallido: {job.FailedStep}";
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- {job.Name} ({job.Conclusion ?? "failure"}){stepPart}"));
            }
        }

        return UntrustedText.From(redactor.Redact(sb.ToString().TrimEnd()));
    }

    private static string BuildJobHeader(WorkflowJobInfo job, ISecretRedactor redactor)
    {
        var step = string.IsNullOrWhiteSpace(job.FailedStep) ? "sin paso identificado" : job.FailedStep;
        return redactor.Redact(string.Create(
            CultureInfo.InvariantCulture,
            $"=== Trabajo: {job.Name} ({job.Conclusion ?? "failure"}) · Paso fallido: {step} ===\n"));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Vigilar CI: registro adjunto de {Repository} (run {WorkflowRunId}): {Jobs} trabajo(s), {Characters} caracteres (truncado={Truncated}).")]
    private partial void LogAttached(string repository, long workflowRunId, int jobs, int characters, bool truncated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Vigilar CI: registro no disponible para {Repository} (run {WorkflowRunId}): {Reason}. El análisis sigue con el resumen.")]
    private partial void LogUnavailable(string repository, long workflowRunId, string reason);
}
