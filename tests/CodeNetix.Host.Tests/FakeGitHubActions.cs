using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Parte de <see cref="FakeGitHub"/> que simula GitHub Actions y las comprobaciones de un commit (historia 9.4):
/// <c>actions/runs</c> (con <c>ETag</c>), <c>actions/workflows/{id}/runs</c>, <c>actions/runs/{id}/jobs</c>,
/// <c>actions/jobs/{id}/logs</c> (302 a una URL firmada que no necesita <c>Authorization</c>), <c>commits/{sha}/check-runs</c>
/// y <c>commits/{sha}/status</c>. Registra cada petición con su cabecera <c>Authorization</c>.
/// </summary>
internal sealed partial class FakeGitHub
{
    private readonly ConcurrentDictionary<string, List<FakeWorkflowRun>> _workflowRuns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, List<FakeWorkflowJob>> _workflowJobs = new();
    private readonly ConcurrentDictionary<long, byte[]> _jobLogs = new();

    /// <summary>Respuesta de los listados de ejecuciones y de trabajos de Actions (por defecto 200; 403 = falta permiso).</summary>
    public int ActionsStatus { get; set; } = StatusCodes.Status200OK;

    /// <summary>Respuesta de <c>GET …/actions/jobs/{id}/logs</c> antes de redirigir (por defecto 302).</summary>
    public int JobLogStatus { get; set; } = StatusCodes.Status302Found;

    /// <summary>Respuesta de <c>check-runs</c> y de <c>status</c> (por defecto 200; 403 = falta permiso de Checks).</summary>
    public int ChecksStatus { get; set; } = StatusCodes.Status200OK;

    /// <summary>Check-runs que se devuelven para cualquier commit.</summary>
    public List<FakeCheckRun> CheckRuns { get; } = [];

    /// <summary>Estados de commit (<c>status</c>) que se devuelven para cualquier commit.</summary>
    public List<FakeCommitStatus> CommitStatuses { get; } = [];

    /// <summary>Añade una ejecución de workflow a <c>owner/repo</c>.</summary>
    public void AddWorkflowRun(string owner, string repo, FakeWorkflowRun run)
    {
        var list = _workflowRuns.GetOrAdd($"{owner}/{repo}", _ => []);
        lock (list)
        {
            list.RemoveAll(r => r.Id == run.Id);
            list.Add(run);
        }
    }

    public void ClearWorkflowRuns(string owner, string repo)
    {
        var list = _workflowRuns.GetOrAdd($"{owner}/{repo}", _ => []);
        lock (list)
        {
            list.Clear();
        }
    }

    public void SetWorkflowJobs(long runId, params FakeWorkflowJob[] jobs) => _workflowJobs[runId] = [.. jobs];

    public void SetJobLog(long jobId, string text) => _jobLogs[jobId] = Encoding.UTF8.GetBytes(text);

    public void SetJobLog(long jobId, byte[] bytes) => _jobLogs[jobId] = bytes;

    /// <summary>Peticiones de listado de ejecuciones de <c>owner/repo</c> (<c>actions/runs?…&amp;event=…</c>).</summary>
    public IReadOnlyList<Request> ActionsRunsRequests(string owner, string repo) =>
        [.. _requests.Where(r => r.Kind.StartsWith($"actions-runs:{owner}/{repo}:", StringComparison.Ordinal))];

    /// <summary>Peticiones a la ruta de la API de un registro (la que lleva el token y redirige).</summary>
    public IReadOnlyList<Request> JobLogApiRequests(long jobId) =>
        [.. _requests.Where(r => r.Kind == $"job-log:{jobId}")];

    /// <summary>Descargas de la URL firmada de un registro (no debe llevar <c>Authorization</c>).</summary>
    public IReadOnlyList<Request> JobLogDownloads(long jobId) =>
        [.. _requests.Where(r => r.Kind == $"job-log-download:{jobId}")];

    public int CheckRunsCalls => _requests.Count(r => r.Kind.StartsWith("check-runs:", StringComparison.Ordinal));

    internal sealed record FakeWorkflowRun(
        long Id,
        long WorkflowId,
        string Name,
        string HeadBranch,
        string HeadSha,
        DateTimeOffset CreatedAt,
        string Event = "push",
        string Status = "completed",
        string? Conclusion = "failure",
        string? CommitMessage = "fix: algo",
        string? AuthorEmail = "alice@example.com",
        string? CommitterEmail = "alice@example.com",
        string? Actor = "alice",
        long RunNumber = 1);

    internal sealed record FakeWorkflowJob(long Id, string Name, string? Conclusion, string? FailedStep);

    internal sealed record FakeCheckRun(string Name, string Status, string? Conclusion, string? HtmlUrl = null);

    internal sealed record FakeCommitStatus(string Context, string State, string? TargetUrl = null);

    private void MapActionsEndpoints()
    {
        foreach (var prefix in new[] { string.Empty, EnterprisePrefix })
        {
            _app.MapGet(prefix + "/repos/{owner}/{repo}/actions/runs", (HttpContext context, string owner, string repo) =>
            {
                var eventName = context.Request.Query["event"].ToString();
                Record(context, $"actions-runs:{owner}/{repo}:event={eventName}:branch={context.Request.Query["branch"]}");
                if (ActionsStatus != StatusCodes.Status200OK)
                {
                    AddRateLimitHeader(context);
                    return Results.Json(new { message = "Resource not accessible by integration" }, statusCode: ActionsStatus);
                }

                var branch = context.Request.Query["branch"].ToString();
                var status = context.Request.Query["status"].ToString();
                var runs = RunsOf(owner, repo)
                    .Where(r => branch.Length == 0 || r.HeadBranch == branch)
                    .Where(r => eventName.Length == 0 || r.Event == eventName)
                    .Where(r => MatchesStatus(r, status))
                    .ToArray();
                return RunsResponse(context, runs);
            });

            _app.MapGet(prefix + "/repos/{owner}/{repo}/actions/workflows/{workflowId:long}/runs", (HttpContext context, string owner, string repo, long workflowId) =>
            {
                Record(context, $"workflow-runs:{owner}/{repo}@{workflowId}");
                if (ActionsStatus != StatusCodes.Status200OK)
                {
                    AddRateLimitHeader(context);
                    return Results.Json(new { message = "Resource not accessible by integration" }, statusCode: ActionsStatus);
                }

                var branch = context.Request.Query["branch"].ToString();
                var status = context.Request.Query["status"].ToString();
                var size = Math.Clamp(int.TryParse(context.Request.Query["per_page"], out var perPage) ? perPage : 30, 1, 100);
                var runs = RunsOf(owner, repo)
                    .Where(r => r.WorkflowId == workflowId)
                    .Where(r => branch.Length == 0 || r.HeadBranch == branch)
                    .Where(r => MatchesStatus(r, status))
                    .Take(size)
                    .ToArray();
                return RunsResponse(context, runs);
            });

            _app.MapGet(prefix + "/repos/{owner}/{repo}/actions/runs/{runId:long}/jobs", (HttpContext context, string owner, string repo, long runId) =>
            {
                Record(context, $"run-jobs:{owner}/{repo}#{runId}");
                if (ActionsStatus != StatusCodes.Status200OK)
                {
                    AddRateLimitHeader(context);
                    return Results.Json(new { message = "Resource not accessible by integration" }, statusCode: ActionsStatus);
                }

                var jobs = _workflowJobs.TryGetValue(runId, out var list) ? list : [];
                return Results.Json(new
                {
                    total_count = jobs.Count,
                    jobs = jobs.Select(j => new
                    {
                        id = j.Id,
                        name = j.Name,
                        status = "completed",
                        conclusion = j.Conclusion,
                        html_url = $"https://github.com/{owner}/{repo}/actions/runs/{runId}/job/{j.Id}",
                        steps = j.FailedStep is null
                            ? Array.Empty<object>()
                            : new object[]
                            {
                                new { name = "Set up job", conclusion = "success", number = 1 },
                                new { name = j.FailedStep, conclusion = "failure", number = 2 },
                            },
                    }).ToArray(),
                });
            });

            // GitHub responde con una redirección a una URL firmada de descarga (otro host en producción).
            _app.MapGet(prefix + "/repos/{owner}/{repo}/actions/jobs/{jobId:long}/logs", (HttpContext context, string owner, string repo, long jobId) =>
            {
                Record(context, $"job-log:{jobId}");
                if (JobLogStatus != StatusCodes.Status302Found)
                {
                    AddRateLimitHeader(context);
                    return Results.Json(new { message = "Resource not accessible by integration" }, statusCode: JobLogStatus);
                }

                if (!_jobLogs.ContainsKey(jobId))
                {
                    return Results.Json(new { message = "Not Found" }, statusCode: StatusCodes.Status404NotFound);
                }

                context.Response.Headers.Location = $"{BaseUrl}{prefix}/signed-logs/{jobId}?sig=signed-url-token";
                return Results.StatusCode(StatusCodes.Status302Found);
            });

            _app.MapGet(prefix + "/signed-logs/{jobId:long}", (HttpContext context, long jobId) =>
            {
                Record(context, $"job-log-download:{jobId}");
                return _jobLogs.TryGetValue(jobId, out var bytes)
                    ? Results.Bytes(bytes, "text/plain")
                    : Results.NotFound();
            });

            _app.MapGet(prefix + "/repos/{owner}/{repo}/commits/{sha}/check-runs", (HttpContext context, string owner, string repo, string sha) =>
            {
                Record(context, $"check-runs:{sha}");
                if (ChecksStatus != StatusCodes.Status200OK)
                {
                    AddRateLimitHeader(context);
                    return Results.Json(new { message = "Resource not accessible by integration" }, statusCode: ChecksStatus);
                }

                FakeCheckRun[] checks;
                lock (CheckRuns)
                {
                    checks = [.. CheckRuns];
                }

                return Results.Json(new
                {
                    total_count = checks.Length,
                    check_runs = checks.Select(c => new { name = c.Name, status = c.Status, conclusion = c.Conclusion, html_url = c.HtmlUrl }).ToArray(),
                });
            });

            _app.MapGet(prefix + "/repos/{owner}/{repo}/commits/{sha}/status", (HttpContext context, string owner, string repo, string sha) =>
            {
                Record(context, $"commit-status:{sha}");
                if (ChecksStatus != StatusCodes.Status200OK)
                {
                    AddRateLimitHeader(context);
                    return Results.Json(new { message = "Resource not accessible by integration" }, statusCode: ChecksStatus);
                }

                FakeCommitStatus[] statuses;
                lock (CommitStatuses)
                {
                    statuses = [.. CommitStatuses];
                }

                return Results.Json(new
                {
                    state = "pending",
                    total_count = statuses.Length,
                    statuses = statuses.Select(s => new { context = s.Context, state = s.State, target_url = s.TargetUrl }).ToArray(),
                });
            });
        }
    }

    private FakeWorkflowRun[] RunsOf(string owner, string repo)
    {
        var list = _workflowRuns.GetOrAdd($"{owner}/{repo}", _ => []);
        lock (list)
        {
            return [.. list.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)];
        }
    }

    /// <summary>Como GitHub: <c>status</c> filtra por estado (<c>completed</c>) o por conclusión (<c>failure</c>).</summary>
    private static bool MatchesStatus(FakeWorkflowRun run, string status) =>
        status.Length == 0
        || string.Equals(run.Status, status, StringComparison.Ordinal)
        || string.Equals(run.Conclusion, status, StringComparison.Ordinal);

    private static IResult RunsResponse(HttpContext context, FakeWorkflowRun[] runs)
    {
        var json = JsonSerializer.Serialize(new
        {
            total_count = runs.Length,
            workflow_runs = runs.Select(r => new
            {
                id = r.Id,
                workflow_id = r.WorkflowId,
                name = r.Name,
                run_number = r.RunNumber,
                head_branch = r.HeadBranch,
                head_sha = r.HeadSha,
                @event = r.Event,
                status = r.Status,
                conclusion = r.Conclusion,
                html_url = $"https://github.com/o/r/actions/runs/{r.Id}",
                created_at = r.CreatedAt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                triggering_actor = r.Actor is null ? null : new { login = r.Actor },
                head_commit = new
                {
                    message = r.CommitMessage,
                    author = new { email = r.AuthorEmail },
                    committer = new { email = r.CommitterEmail },
                },
            }).ToArray(),
        });
        var etag = "\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16] + "\"";
        context.Response.Headers.ETag = etag;
        if (string.Equals(context.Request.Headers.IfNoneMatch.ToString(), etag, StringComparison.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Text(json, "application/json");
    }
}
