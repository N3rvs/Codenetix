using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;

namespace CodeNetix.GitHub.Features.WatchWorkflowRuns;

/// <summary>
/// Lectura de GitHub Actions y de las comprobaciones de un commit (historia 9.4) con la API REST de GitHub. <b>Solo
/// lectura</b>: solo hace <c>GET</c> (nunca relanza, cancela ni aprueba ejecuciones ni despliegues). Nunca lanza por errores
/// de GitHub: los devuelve como <c>Forbidden</c> (403/404: falta permiso de Actions o Checks) o <c>Unavailable</c>, con un
/// motivo fijo y sin el token. Los textos de GitHub (nombres de workflow, ramas, trabajos…) se acotan y se limpian de
/// caracteres de control: siguen siendo dato no confiable.
/// </summary>
internal sealed class WorkflowRunSource(GitHubApiClient client) : IWorkflowRunSource, ICommitChecksReader
{
    public const int RunsPageSize = 30;
    public const int MaxNameLength = 200;
    public const int MaxChecksListed = 50;

    public const string ActionsForbiddenReason =
        "a la credencial de GitHub le falta permiso de lectura de Actions en este repositorio";

    public const string ActionsNotFoundReason =
        "GitHub no deja ver las ejecuciones de Actions de este repositorio con la credencial actual";

    public const string ChecksForbiddenReason =
        "a la credencial de GitHub le falta permiso de lectura de Checks (o de estados de commit) en este repositorio";

    private const int MaxJobsPages = 3;

    public async Task<string?> GetDefaultBranchAsync(string owner, string repo, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.GetAsync(RepoPath(owner, repo), cancellationToken).ConfigureAwait(false);
            return response.Status == HttpStatusCode.OK && response.Body is { ValueKind: JsonValueKind.Object } body
                && Text(body, "default_branch") is { } branch && IsBranchName(branch)
                ? branch
                : null;
        }
        catch (GitHubUnavailableException)
        {
            return null;
        }
    }

    public async Task<WorkflowRunList> ListRunsAsync(string owner, string repo, string branch, string status, string eventName, string? etag, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"{RepoPath(owner, repo)}/actions/runs?branch={Uri.EscapeDataString(branch)}&status={Uri.EscapeDataString(status)}&event={Uri.EscapeDataString(eventName)}&per_page={RunsPageSize}");
        if (await IsMissingActionsPermissionAsync(owner, cancellationToken).ConfigureAwait(false))
        {
            return WorkflowRunList.Forbidden(ActionsForbiddenReason);
        }

        return await QueryRunsAsync(path, etag, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowRunList> GetLatestCompletedRunAsync(string owner, string repo, long workflowId, string branch, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"{RepoPath(owner, repo)}/actions/workflows/{workflowId}/runs?branch={Uri.EscapeDataString(branch)}&status=completed&per_page=1");
        if (await IsMissingActionsPermissionAsync(owner, cancellationToken).ConfigureAwait(false))
        {
            return WorkflowRunList.Forbidden(ActionsForbiddenReason);
        }

        return await QueryRunsAsync(path, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowJobList> ListFailedJobsAsync(string owner, string repo, long runId, CancellationToken cancellationToken)
    {
        if (await IsMissingActionsPermissionAsync(owner, cancellationToken).ConfigureAwait(false))
        {
            return new WorkflowJobList(WorkflowRunQueryStatus.Forbidden, [], new GitHubQueryFailure(ActionsForbiddenReason, false, null));
        }

        var jobs = new List<WorkflowJobInfo>();
        for (var page = 1; page <= MaxJobsPages; page++)
        {
            GitHubResponse response;
            try
            {
                response = await client.GetAsync(
                    string.Create(CultureInfo.InvariantCulture, $"{RepoPath(owner, repo)}/actions/runs/{runId}/jobs?filter=latest&per_page=100&page={page}"),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubUnavailableException ex)
            {
                return new WorkflowJobList(WorkflowRunQueryStatus.Unavailable, [], new GitHubQueryFailure(ex.Message, false, null));
            }

            if (IsForbidden(response, out var forbidden))
            {
                return new WorkflowJobList(WorkflowRunQueryStatus.Forbidden, [], forbidden);
            }

            if (response.Status != HttpStatusCode.OK || response.Body is not { ValueKind: JsonValueKind.Object } body
                || !body.TryGetProperty("jobs", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new WorkflowJobList(WorkflowRunQueryStatus.Unavailable, [], Failure(response));
            }

            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                if (ParseFailedJob(item) is { } job)
                {
                    jobs.Add(job);
                }
            }

            if (count < 100)
            {
                break;
            }
        }

        return new WorkflowJobList(WorkflowRunQueryStatus.Ok, jobs, null);
    }

    public async Task<WorkflowJobLog> GetJobLogTailAsync(string owner, string repo, long jobId, int maxBytes, CancellationToken cancellationToken)
    {
        if (await IsMissingActionsPermissionAsync(owner, cancellationToken).ConfigureAwait(false))
        {
            return new WorkflowJobLog(WorkflowRunQueryStatus.Forbidden, null, false, new GitHubQueryFailure(ActionsForbiddenReason, false, null));
        }

        GitHubLogResponse response;
        try
        {
            response = await client.GetLogTailAsync(
                string.Create(CultureInfo.InvariantCulture, $"{RepoPath(owner, repo)}/actions/jobs/{jobId}/logs"),
                maxBytes,
                cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubUnavailableException ex)
        {
            return new WorkflowJobLog(WorkflowRunQueryStatus.Unavailable, null, false, new GitHubQueryFailure(ex.Message, false, null));
        }

        if (response.Status == HttpStatusCode.OK && response.Text is not null)
        {
            return new WorkflowJobLog(WorkflowRunQueryStatus.Ok, response.Text, response.Truncated, null, response.Highlights);
        }

        if (!response.RateLimited && response.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return new WorkflowJobLog(
                WorkflowRunQueryStatus.Forbidden,
                null,
                false,
                new GitHubQueryFailure(response.Status == HttpStatusCode.Forbidden ? ActionsForbiddenReason : "el registro ya no está disponible en GitHub (caducado o borrado)", false, null));
        }

        return new WorkflowJobLog(
            WorkflowRunQueryStatus.Unavailable,
            null,
            false,
            new GitHubQueryFailure(
                string.Create(CultureInfo.InvariantCulture, $"{(response.RateLimited ? GitHubApiClient.RateLimitedReason : GitHubApiClient.NotRespondingReason)} (HTTP {(int)response.Status})"),
                response.RateLimited,
                response.RetryAfter));
    }

    public async Task<bool?> IsPullRequestOpenAsync(string owner, string repo, long number, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.GetAsync(string.Create(CultureInfo.InvariantCulture, $"{RepoPath(owner, repo)}/pulls/{number}"), cancellationToken).ConfigureAwait(false);
            if (response.Status == HttpStatusCode.NotFound)
            {
                return false;
            }

            return response.Status == HttpStatusCode.OK && response.Body is { ValueKind: JsonValueKind.Object } body
                ? string.Equals(Text(body, "state"), "open", StringComparison.OrdinalIgnoreCase)
                : null;
        }
        catch (GitHubUnavailableException)
        {
            return null;
        }
    }

    public async Task<CommitChecks> GetAsync(string owner, string repo, string sha, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha);
        if (!IsSha(sha))
        {
            return new CommitChecks(CommitChecksState.Unavailable, 0, 0, 0, 0, [], Reason: "el commit no es válido");
        }

        if (await IsMissingChecksPermissionAsync(owner, cancellationToken).ConfigureAwait(false))
        {
            return new CommitChecks(CommitChecksState.Unavailable, 0, 0, 0, 0, [], MissingPermission: true, Reason: ChecksForbiddenReason);
        }

        var commitPath = string.Create(CultureInfo.InvariantCulture, $"{RepoPath(owner, repo)}/commits/{sha.Trim()}");
        GitHubResponse checkRuns;
        GitHubResponse status;
        try
        {
            checkRuns = await client.GetAsync(commitPath + "/check-runs?per_page=100", cancellationToken).ConfigureAwait(false);
            status = await client.GetAsync(commitPath + "/status?per_page=100", cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubUnavailableException ex)
        {
            return new CommitChecks(CommitChecksState.Unavailable, 0, 0, 0, 0, [], Reason: ex.Message);
        }

        var forbidden = (checkRuns.Status == HttpStatusCode.Forbidden && !checkRuns.RateLimited)
            || (status.Status == HttpStatusCode.Forbidden && !status.RateLimited);
        if (forbidden)
        {
            return new CommitChecks(CommitChecksState.Unavailable, 0, 0, 0, 0, [], MissingPermission: true, Reason: ChecksForbiddenReason);
        }

        if (checkRuns.Status != HttpStatusCode.OK || status.Status != HttpStatusCode.OK)
        {
            var failed = checkRuns.Status != HttpStatusCode.OK ? checkRuns : status;
            return new CommitChecks(CommitChecksState.Unavailable, 0, 0, 0, 0, [], Reason: Failure(failed).Reason);
        }

        var checks = new List<CommitCheck>();
        if (checkRuns.Body is { ValueKind: JsonValueKind.Object } runsBody
            && runsBody.TryGetProperty("check_runs", out var runItems) && runItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in runItems.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var state = Text(item, "status") is "completed"
                    ? ConclusionState(Text(item, "conclusion"))
                    : CommitChecksState.Pending;
                checks.Add(new CommitCheck(Clean(Text(item, "name") ?? "check", MaxNameLength), state, SafeUrl(Text(item, "html_url") ?? Text(item, "details_url"))));
            }
        }

        if (status.Body is { ValueKind: JsonValueKind.Object } statusBody
            && statusBody.TryGetProperty("statuses", out var statusItems) && statusItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in statusItems.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var state = Text(item, "state") switch
                {
                    "success" => CommitChecksState.Success,
                    "failure" or "error" => CommitChecksState.Failure,
                    _ => CommitChecksState.Pending,
                };
                checks.Add(new CommitCheck(Clean(Text(item, "context") ?? "status", MaxNameLength), state, SafeUrl(Text(item, "target_url"))));
            }
        }

        return Combine(checks);
    }

    /// <summary>Fallo si alguna falla; pendiente si alguna sigue en curso; éxito si todas pasan; sin comprobaciones si no hay ninguna.</summary>
    internal static CommitChecks Combine(IReadOnlyList<CommitCheck> checks)
    {
        var succeeded = checks.Count(c => c.State == CommitChecksState.Success);
        var failed = checks.Count(c => c.State == CommitChecksState.Failure);
        var pending = checks.Count(c => c.State == CommitChecksState.Pending);
        var state = checks.Count == 0 ? CommitChecksState.None
            : failed > 0 ? CommitChecksState.Failure
            : pending > 0 ? CommitChecksState.Pending
            : CommitChecksState.Success;
        var listed = checks
            .OrderBy(c => c.State switch { CommitChecksState.Failure => 0, CommitChecksState.Pending => 1, _ => 2 })
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxChecksListed)
            .ToList();
        return new CommitChecks(state, checks.Count, succeeded, failed, pending, listed);
    }

    /// <summary>
    /// <c>success</c>, <c>neutral</c> y <c>skipped</c> no bloquean; <c>failure</c>, <c>timed_out</c>, <c>cancelled</c> y
    /// <c>action_required</c> sí; lo demás (<c>stale</c>…) cuenta como pendiente.
    /// </summary>
    private static CommitChecksState ConclusionState(string? conclusion) => conclusion switch
    {
        "success" or "neutral" or "skipped" => CommitChecksState.Success,
        "failure" or "timed_out" or "cancelled" or "action_required" or "startup_failure" => CommitChecksState.Failure,
        _ => CommitChecksState.Pending,
    };

    private async Task<bool> IsMissingActionsPermissionAsync(string owner, CancellationToken cancellationToken)
    {
        if (client.Credentials.Mode != GitHubCredentialMode.App)
        {
            return false;
        }

        try
        {
            var installation = await client.Credentials.FindInstallationForOwnerAsync(owner, cancellationToken).ConfigureAwait(false);
            return installation is not null && !installation.ActionsRead;
        }
        catch (GitHubUnavailableException)
        {
            return false;
        }
    }

    private async Task<bool> IsMissingChecksPermissionAsync(string owner, CancellationToken cancellationToken)
    {
        if (client.Credentials.Mode != GitHubCredentialMode.App)
        {
            return false;
        }

        try
        {
            var installation = await client.Credentials.FindInstallationForOwnerAsync(owner, cancellationToken).ConfigureAwait(false);
            return installation is not null && !installation.ChecksRead;
        }
        catch (GitHubUnavailableException)
        {
            return false;
        }
    }

    private async Task<WorkflowRunList> QueryRunsAsync(string path, string? etag, CancellationToken cancellationToken)
    {
        GitHubResponse response;
        try
        {
            response = await client.GetAsync(path, etag, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubUnavailableException ex)
        {
            return WorkflowRunList.Unavailable(new GitHubQueryFailure(ex.Message, false, null));
        }

        if (response.Status == HttpStatusCode.NotModified)
        {
            return WorkflowRunList.NotModified(response.ETag ?? etag);
        }

        if (IsForbidden(response, out var forbidden))
        {
            return WorkflowRunList.Forbidden(forbidden!.Reason);
        }

        if (response.Status != HttpStatusCode.OK || response.Body is not { ValueKind: JsonValueKind.Object } body
            || !body.TryGetProperty("workflow_runs", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return WorkflowRunList.Unavailable(Failure(response));
        }

        var runs = new List<WorkflowRunInfo>();
        foreach (var item in items.EnumerateArray())
        {
            if (ParseRun(item) is { } run)
            {
                runs.Add(run);
            }
        }

        return new WorkflowRunList(WorkflowRunQueryStatus.Ok, runs, response.ETag, null);
    }

    internal static WorkflowRunInfo? ParseRun(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !TryLong(item, "id", out var id)
            || !TryLong(item, "workflow_id", out var workflowId)
            || Text(item, "head_sha") is not { } sha || !IsSha(sha)
            || Text(item, "head_branch") is not { } branch
            || SafeUrl(Text(item, "html_url")) is not { } htmlUrl
            || !DateTimeOffset.TryParse(Text(item, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var createdAt))
        {
            return null;
        }

        TryLong(item, "run_number", out var runNumber);
        string? authorEmail = null;
        string? committerEmail = null;
        var codeNetixMessage = false;
        if (item.TryGetProperty("head_commit", out var commit) && commit.ValueKind == JsonValueKind.Object)
        {
            authorEmail = commit.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object ? Text(author, "email") : null;
            committerEmail = commit.TryGetProperty("committer", out var committer) && committer.ValueKind == JsonValueKind.Object ? Text(committer, "email") : null;
            codeNetixMessage = Text(commit, "message")?.Contains(CodeNetixCommitIdentity.RunTrailer, StringComparison.Ordinal) == true;
        }

        var actor = item.TryGetProperty("triggering_actor", out var triggering) && triggering.ValueKind == JsonValueKind.Object
            ? Text(triggering, "login")
            : item.TryGetProperty("actor", out var actorElement) && actorElement.ValueKind == JsonValueKind.Object ? Text(actorElement, "login") : null;

        return new WorkflowRunInfo(
            id,
            workflowId,
            Clean(Text(item, "name") ?? Text(item, "display_title") ?? "workflow", MaxNameLength),
            runNumber,
            Clean(branch, MaxNameLength),
            sha.Trim().ToLowerInvariant(),
            Clean(Text(item, "event") ?? string.Empty, 50),
            Clean(Text(item, "status") ?? string.Empty, 50),
            Text(item, "conclusion") is { } conclusion ? Clean(conclusion, 50) : null,
            htmlUrl,
            createdAt,
            actor is null ? null : Clean(actor, 100),
            authorEmail is null ? null : Clean(authorEmail, 200),
            committerEmail is null ? null : Clean(committerEmail, 200),
            codeNetixMessage);
    }

    internal static WorkflowJobInfo? ParseFailedJob(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !TryLong(item, "id", out var id))
        {
            return null;
        }

        var conclusion = Text(item, "conclusion");
        if (conclusion is not ("failure" or "timed_out"))
        {
            return null;
        }

        string? failedStep = null;
        if (item.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (step.ValueKind == JsonValueKind.Object && Text(step, "conclusion") is "failure" or "timed_out")
                {
                    failedStep = Clean(Text(step, "name") ?? "paso", MaxNameLength);
                    break;
                }
            }
        }

        return new WorkflowJobInfo(id, Clean(Text(item, "name") ?? "job", MaxNameLength), conclusion, failedStep, SafeUrl(Text(item, "html_url")));
    }

    /// <summary>403 (no rate limit) → falta permiso; 404 → GitHub no deja ver el repositorio o sus ejecuciones.</summary>
    private static bool IsForbidden(GitHubResponse response, out GitHubQueryFailure? failure)
    {
        failure = null;
        if (response.RateLimited)
        {
            return false;
        }

        if (response.Status == HttpStatusCode.Forbidden)
        {
            failure = new GitHubQueryFailure(ActionsForbiddenReason, false, null);
            return true;
        }

        if (response.Status == HttpStatusCode.NotFound)
        {
            failure = new GitHubQueryFailure(ActionsNotFoundReason, false, null);
            return true;
        }

        return false;
    }

    private static GitHubQueryFailure Failure(GitHubResponse response) => new(
        string.Create(CultureInfo.InvariantCulture, $"{(response.Status == HttpStatusCode.OK ? GitHubApiClient.NotRespondingReason : GitHubApiClient.FailureReason(response))} (HTTP {(int)response.Status})"),
        response.RateLimited,
        response.RetryAfter);

    private static string RepoPath(string owner, string repo)
    {
        if (!GitHubObjectKey.IsName(owner) || !GitHubObjectKey.IsName(repo))
        {
            throw new ArgumentException("El repositorio no es válido.", nameof(repo));
        }

        return $"repos/{Uri.EscapeDataString(owner.Trim())}/{Uri.EscapeDataString(repo.Trim())}";
    }

    private static bool TryLong(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value) && value > 0;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    internal static bool IsSha(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length is >= 7 and <= 64 && trimmed.All(char.IsAsciiHexDigit);
    }

    /// <summary>Nombre de rama plausible: sin espacios ni caracteres de control, como mucho 255.</summary>
    internal static bool IsBranchName(string value) =>
        value.Length is > 0 and <= 255 && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) && !value.Contains("..", StringComparison.Ordinal);

    /// <summary>URL absoluta http(s) sin credenciales, o <c>null</c>.</summary>
    internal static string? SafeUrl(string? value) =>
        value is not null
        && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.IsNullOrEmpty(uri.UserInfo)
        && value.Length <= 2000
            ? uri.AbsoluteUri
            : null;

    /// <summary>Sin caracteres de control (los saltos de línea pasan a espacios), recortado y acotado.</summary>
    internal static string Clean(string value, int maxLength)
    {
        var builder = new StringBuilder(Math.Min(value.Length, maxLength + 1));
        foreach (var c in value)
        {
            if (builder.Length > maxLength)
            {
                break;
            }

            builder.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c);
        }

        var cleaned = builder.ToString().Trim();
        return cleaned.Length == 0 ? "-" : TextLimits.Truncate(cleaned, Math.Max(2, maxLength));
    }
}
