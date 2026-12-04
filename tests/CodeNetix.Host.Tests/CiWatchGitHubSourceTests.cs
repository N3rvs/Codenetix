using System.Text;
using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.GitHub.Features.WatchWorkflowRuns;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 9.4: lectura de GitHub Actions y de las comprobaciones de un commit con la API REST (<c>WorkflowRunSource</c>
/// sobre <see cref="FakeGitHub"/>): descarga de registros con redirección <b>sin</b> <c>Authorization</c>, cola de 32 KiB,
/// permiso ausente (403) y estado combinado de <c>check-runs</c> y <c>status</c>.
/// </summary>
public sealed class CiWatchGitHubSourceTests : IAsyncLifetime
{
    private static readonly string Token = CodeNetixFactory.CompleteSettings["CODENETIX:GitHub:Token"]!;

    private FakeGitHub _gitHub = null!;
    private GitHubApiClient _client = null!;
    private WorkflowRunSource _source = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _gitHub = await FakeGitHub.StartAsync(Ct);
        _client = new GitHubApiClient(Options.Create(new GitHubOptions { Token = Token, ApiUrl = _gitHub.BaseUrl }));
        _source = new WorkflowRunSource(_client);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _gitHub.DisposeAsync();
    }

    // --- Ejecuciones --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Runs_are_listed_for_the_branch_status_and_event_with_the_ETag_and_a_second_call_is_a_304()
    {
        _gitHub.AddWorkflowRun("o", "r", Run(10, 1, "main", conclusion: "failure"));
        _gitHub.AddWorkflowRun("o", "r", Run(11, 2, "develop", conclusion: "failure"));
        _gitHub.AddWorkflowRun("o", "r", Run(12, 3, "main", conclusion: "failure", eventName: "pull_request"));

        var first = await _source.ListRunsAsync("o", "r", "main", "completed", "push", null, Ct);
        var second = await _source.ListRunsAsync("o", "r", "main", "completed", "push", first.ETag, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Ok, first.Status);
        var run = Assert.Single(first.Runs);
        Assert.Equal((10L, 1L, "main", "failure", "push"), (run.Id, run.WorkflowId, run.HeadBranch, run.Conclusion, run.Event));
        Assert.False(string.IsNullOrEmpty(first.ETag));
        Assert.Equal(WorkflowRunQueryStatus.NotModified, second.Status);
        var requests = _gitHub.ActionsRunsRequests("o", "r");
        Assert.Equal(2, requests.Count);
        Assert.Equal(string.Empty, requests[0].IfNoneMatch);
        Assert.Equal(first.ETag, requests[1].IfNoneMatch);
        Assert.All(requests, r => Assert.Equal("Bearer " + Token, r.Authorization));
        Assert.Contains("event=push:branch=main", requests[0].Kind, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_commit_data_is_parsed_for_the_anti_loop_checks()
    {
        _gitHub.AddWorkflowRun("o", "r", Run(10, 1, "main", message: "fix\n\nCodeNetix-Run: 123", authorEmail: CodeNetixCommitIdentity.Email, actor: "codenetix[bot]"));

        var list = await _source.ListRunsAsync("o", "r", "main", "completed", "push", null, Ct);

        var run = Assert.Single(list.Runs);
        Assert.True(run.HeadCommitIsCodeNetix);
        Assert.Equal(CodeNetixCommitIdentity.Email, run.HeadCommitAuthorEmail);
        Assert.Equal("codenetix[bot]", run.Actor);
        Assert.True(CiFailureRecorder_IsCodeNetixCommit(run));
    }

    [Fact]
    public async Task The_latest_completed_run_of_a_workflow_is_the_newest_one()
    {
        _gitHub.AddWorkflowRun("o", "r", Run(10, 1, "main", conclusion: "failure", age: TimeSpan.FromHours(3)));
        _gitHub.AddWorkflowRun("o", "r", Run(11, 1, "main", conclusion: "success", age: TimeSpan.FromHours(1)));
        _gitHub.AddWorkflowRun("o", "r", Run(12, 2, "main", conclusion: "failure", age: TimeSpan.FromMinutes(1)));

        var latest = await _source.GetLatestCompletedRunAsync("o", "r", 1, "main", Ct);

        Assert.Equal(WorkflowRunQueryStatus.Ok, latest.Status);
        var run = Assert.Single(latest.Runs);
        Assert.Equal((11L, "success"), (run.Id, run.Conclusion));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task A_403_or_404_from_the_Actions_API_is_a_missing_permission_warning_and_no_runs(int status)
    {
        _gitHub.AddWorkflowRun("o", "r", Run(10, 1, "main"));
        _gitHub.ActionsStatus = status;

        var list = await _source.ListRunsAsync("o", "r", "main", "completed", "push", null, Ct);
        var latest = await _source.GetLatestCompletedRunAsync("o", "r", 1, "main", Ct);
        var jobs = await _source.ListFailedJobsAsync("o", "r", 10, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Forbidden, list.Status);
        Assert.Empty(list.Runs);
        Assert.NotNull(list.Failure);
        Assert.DoesNotContain(Token, list.Failure!.Reason, StringComparison.Ordinal);
        Assert.Equal(WorkflowRunQueryStatus.Forbidden, latest.Status);
        Assert.Equal(WorkflowRunQueryStatus.Forbidden, jobs.Status);
        if (status == 403)
        {
            Assert.Equal(WorkflowRunSource.ActionsForbiddenReason, list.Failure.Reason);
        }
    }

    [Fact]
    public async Task A_server_error_is_unavailable_not_a_permission_problem()
    {
        _gitHub.ActionsStatus = 502;

        var list = await _source.ListRunsAsync("o", "r", "main", "completed", "push", null, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Unavailable, list.Status);
        Assert.False(list.Failure!.RateLimited);
    }

    [Fact]
    public async Task Only_failed_jobs_are_listed_with_their_first_failed_step()
    {
        _gitHub.SetWorkflowJobs(
            10,
            new FakeGitHub.FakeWorkflowJob(1, "build", "failure", "Run tests"),
            new FakeGitHub.FakeWorkflowJob(2, "lint", "success", null),
            new FakeGitHub.FakeWorkflowJob(3, "deploy", "timed_out", "Deploy to prod"),
            new FakeGitHub.FakeWorkflowJob(4, "docs", "cancelled", null));

        var jobs = await _source.ListFailedJobsAsync("o", "r", 10, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Ok, jobs.Status);
        Assert.Equal([("build", "failure", "Run tests"), ("deploy", "timed_out", "Deploy to prod")], jobs.Jobs.Select(j => (j.Name, j.Conclusion, j.FailedStep)));
    }

    // --- Registros: redirección sin Authorization y cola ------------------------------------------------

    [Fact]
    public async Task The_log_redirect_to_the_signed_URL_is_followed_without_the_Authorization_header()
    {
        _gitHub.SetJobLog(7, "line one\nline two\nBUILD FAILED\n");

        var log = await _source.GetJobLogTailAsync("o", "r", 7, CiWatchOptions_MaxJobLogBytes, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Ok, log.Status);
        Assert.Equal("line one\nline two\nBUILD FAILED\n", log.Text);
        Assert.False(log.Truncated);

        var api = Assert.Single(_gitHub.JobLogApiRequests(7));
        Assert.Equal("Bearer " + Token, api.Authorization);
        var download = Assert.Single(_gitHub.JobLogDownloads(7));
        Assert.Equal(string.Empty, download.Authorization);
        Assert.DoesNotContain(Token, download.Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_huge_log_is_read_as_a_32_KiB_tail_that_keeps_the_end_and_is_marked_truncated()
    {
        var bytes = new StringBuilder();
        for (var i = 0; i < 200_000; i++)
        {
            bytes.Append("línea ").Append(i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).Append(" ñandú €\n");
        }

        bytes.Append("THE-END\n");
        _gitHub.SetJobLog(8, bytes.ToString());
        Assert.True(Encoding.UTF8.GetByteCount(bytes.ToString()) > 4_000_000);

        var log = await _source.GetJobLogTailAsync("o", "r", 8, CiWatchOptions_MaxJobLogBytes, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Ok, log.Status);
        Assert.True(log.Truncated);
        Assert.InRange(Encoding.UTF8.GetByteCount(log.Text!), 1, CiWatchOptions_MaxJobLogBytes);
        Assert.EndsWith("THE-END\n", log.Text, StringComparison.Ordinal);
        Assert.DoesNotContain('�', log.Text!);
        Assert.DoesNotContain("línea 000000", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_403_on_the_log_is_a_missing_permission_and_an_unknown_job_is_forbidden_too()
    {
        _gitHub.SetJobLog(7, "x");
        _gitHub.JobLogStatus = 403;
        var forbidden = await _source.GetJobLogTailAsync("o", "r", 7, 1024, Ct);

        _gitHub.JobLogStatus = 302;
        var missing = await _source.GetJobLogTailAsync("o", "r", 999, 1024, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Forbidden, forbidden.Status);
        Assert.Null(forbidden.Text);
        Assert.Equal(WorkflowRunQueryStatus.Forbidden, missing.Status);
        Assert.Empty(_gitHub.JobLogDownloads(999));
    }

    [Fact]
    public async Task A_server_error_on_the_log_is_unavailable()
    {
        _gitHub.SetJobLog(7, "x");
        _gitHub.JobLogStatus = 500;

        var log = await _source.GetJobLogTailAsync("o", "r", 7, 1024, Ct);

        Assert.Equal(WorkflowRunQueryStatus.Unavailable, log.Status);
    }

    // --- Comprobaciones (checks) de un commit ----------------------------------------------------------------

    [Fact]
    public async Task Checks_go_from_pending_to_success_to_failure_combining_check_runs_and_the_commit_status()
    {
        const string Sha = "abc1234def5678";

        // 1. Pendiente: un check-run en curso y un estado de commit pendiente.
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("build", "in_progress", null, "https://github.com/o/r/runs/1"));
        _gitHub.CommitStatuses.Add(new FakeGitHub.FakeCommitStatus("ci/deploy", "pending", "https://ci.example/1"));
        var pending = await _source.GetAsync("o", "r", Sha, Ct);

        // 2. Éxito: todo verde (skipped y neutral no bloquean).
        _gitHub.CheckRuns.Clear();
        _gitHub.CommitStatuses.Clear();
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("build", "completed", "success"));
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("docs", "completed", "skipped"));
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("lint", "completed", "neutral"));
        _gitHub.CommitStatuses.Add(new FakeGitHub.FakeCommitStatus("ci/deploy", "success"));
        var success = await _source.GetAsync("o", "r", Sha, Ct);

        // 3. Fallo: un estado de commit en error rompe todo lo demás.
        _gitHub.CommitStatuses.Add(new FakeGitHub.FakeCommitStatus("ci/security", "failure", "https://ci.example/2"));
        var failure = await _source.GetAsync("o", "r", Sha, Ct);

        Assert.Equal((CommitChecksState.Pending, 2, 0, 0, 2), (pending.State, pending.Total, pending.Succeeded, pending.Failed, pending.Pending));
        Assert.Equal(["build", "ci/deploy"], pending.Checks.Select(c => c.Name).Order());
        Assert.Equal((CommitChecksState.Success, 4, 4, 0, 0), (success.State, success.Total, success.Succeeded, success.Failed, success.Pending));
        Assert.False(success.MissingPermission);
        Assert.Equal((CommitChecksState.Failure, 5, 4, 1, 0), (failure.State, failure.Total, failure.Succeeded, failure.Failed, failure.Pending));
        Assert.Equal("ci/security", failure.Checks[0].Name); // los fallos primero
        Assert.Equal("https://ci.example/2", failure.Checks[0].Url);
        Assert.Contains(_gitHub.Requests, r => r.Kind == $"check-runs:{Sha}");
        Assert.Contains(_gitHub.Requests, r => r.Kind == $"commit-status:{Sha}");
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("timed_out")]
    [InlineData("cancelled")]
    [InlineData("action_required")]
    public async Task A_check_run_that_did_not_succeed_is_a_failure_even_with_everything_else_green(string conclusion)
    {
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("build", "completed", "success"));
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("test", "completed", conclusion));

        var checks = await _source.GetAsync("o", "r", "abc1234", Ct);

        Assert.Equal(CommitChecksState.Failure, checks.State);
        Assert.Equal(1, checks.Failed);
    }

    [Fact]
    public async Task A_pending_check_does_not_hide_an_already_failed_one()
    {
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("build", "in_progress", null));
        _gitHub.CheckRuns.Add(new FakeGitHub.FakeCheckRun("test", "completed", "failure"));

        var checks = await _source.GetAsync("o", "r", "abc1234", Ct);

        Assert.Equal((CommitChecksState.Failure, 1, 1), (checks.State, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task A_commit_without_checks_is_none()
    {
        var checks = await _source.GetAsync("o", "r", "abc1234", Ct);

        Assert.Equal((CommitChecksState.None, 0), (checks.State, checks.Total));
    }

    [Fact]
    public async Task A_403_on_checks_is_unavailable_with_a_missing_permission_flag()
    {
        _gitHub.ChecksStatus = 403;

        var checks = await _source.GetAsync("o", "r", "abc1234", Ct);

        Assert.Equal(CommitChecksState.Unavailable, checks.State);
        Assert.True(checks.MissingPermission);
        Assert.Equal(WorkflowRunSource.ChecksForbiddenReason, checks.Reason);
    }

    [Fact]
    public async Task An_invalid_sha_is_unavailable_without_calling_GitHub()
    {
        var before = _gitHub.TotalCalls;

        var checks = await _source.GetAsync("o", "r", "../../etc/passwd", Ct);

        Assert.Equal(CommitChecksState.Unavailable, checks.State);
        Assert.Equal(before, _gitHub.TotalCalls);
    }

    // --- Utilidades ---------------------------------------------------------------------------------------------------

    private const int CiWatchOptions_MaxJobLogBytes = 32 * 1024;

    private static bool CiFailureRecorder_IsCodeNetixCommit(WorkflowRunInfo run) =>
        CodeNetix.Ingestion.Features.WatchCi.CiFailureRecorder.IsCodeNetixCommit(run);

    private static FakeGitHub.FakeWorkflowRun Run(
        long id,
        long workflowId,
        string branch,
        string conclusion = "failure",
        string eventName = "push",
        TimeSpan? age = null,
        string? message = "fix: algo",
        string? authorEmail = "alice@example.com",
        string? actor = "alice") => new(
        id,
        workflowId,
        $"workflow-{workflowId}",
        branch,
        $"{id:x8}abcdef0123",
        DateTimeOffset.UtcNow - (age ?? TimeSpan.FromMinutes(10)),
        Event: eventName,
        Conclusion: conclusion,
        CommitMessage: message,
        AuthorEmail: authorEmail,
        Actor: actor);
}
