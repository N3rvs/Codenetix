using CodeNetix.Contracts;
using CodeNetix.Ingestion.Features.WatchCi;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 9.4: evaluación de un fallo de GitHub Actions (filtrado, duplicados, antibucle, «ya arreglado», límite diario,
/// repos no vigilados) y sondeo con ETag, sin Host ni Dispatcher: base SQLite real, reloj manual y GitHub falso en memoria.
/// Una prueba por fila de la matriz de la spec.
/// </summary>
public sealed class CiWatchRecorderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // --- Filtrado por conclusión ---------------------------------------------------------------

    [Theory]
    [InlineData("failure")]
    [InlineData("timed_out")]
    public async Task Failure_and_timed_out_create_an_Accepted_CI_event(string conclusion)
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        var result = await harness.RecordAsync(harness.Failed(10, conclusion: conclusion), Ct);

        Assert.Equal((CiRecordStatus.Recorded, CiFailureOutcome.RunLaunched), (result.Status, result.Outcome));
        var row = Assert.Single(await harness.EventsAsync(Ct));
        Assert.Equal((EventSource.GitHubActions, EventStatus.Accepted), (row.Source, row.Status));
        Assert.Equal("ci:o/r@1", row.ObjectKey);
        Assert.Equal("ci:o/r@1:" + harness.Failed(10).HeadSha, row.DedupKey);
        Assert.Null(row.DispatchedAt);
        Assert.Contains($"\"conclusion\":\"{conclusion}\"", row.PayloadJson, StringComparison.Ordinal);
        Assert.Equal(1, harness.Signal.Count);
        var failure = Assert.Single(await harness.FailuresAsync(Ct));
        Assert.Equal((CiFailureOutcome.RunLaunched, row.Id), (failure.Outcome, failure.EventId));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("skipped")]
    [InlineData("success")]
    [InlineData("neutral")]
    [InlineData("action_required")]
    public async Task Other_conclusions_never_create_events_nor_records(string conclusion)
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        var result = await harness.RecordAsync(harness.Failed(10, conclusion: conclusion), Ct);

        Assert.Equal(CiRecordStatus.NotApplicable, result.Status);
        Assert.Empty(await harness.EventsAsync(Ct));
        Assert.Empty(await harness.FailuresAsync(Ct));
        Assert.Equal(0, harness.Signal.Count);
        Assert.Equal(0, harness.Source.LatestCalls);
    }

    [Fact]
    public async Task A_run_that_is_not_completed_or_has_no_conclusion_is_not_applicable()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        var running = harness.Failed(10, status: "in_progress") with { Conclusion = null };

        Assert.Equal(CiRecordStatus.NotApplicable, (await harness.RecordAsync(running, Ct)).Status);
        Assert.Empty(await harness.EventsAsync(Ct));
    }

    [Fact]
    public async Task Failures_outside_the_default_branch_or_of_other_triggers_are_not_applicable()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        Assert.Equal(CiRecordStatus.NotApplicable, (await harness.RecordAsync(harness.Failed(10, branch: "develop"), Ct)).Status);
        Assert.Equal(CiRecordStatus.NotApplicable, (await harness.RecordAsync(harness.Failed(11, eventName: "pull_request"), Ct)).Status);
        Assert.Equal(CiRecordStatus.Recorded, (await harness.RecordAsync(harness.Failed(12, eventName: "schedule"), Ct)).Status);
        Assert.Single(await harness.EventsAsync(Ct));
    }

    // --- Repos no vigilados ----------------------------------------------------------------------

    [Fact]
    public async Task Unwatched_repositories_never_create_events()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/other", Ct);

        var result = await harness.RecordAsync(harness.Failed(10), Ct);

        Assert.Equal(CiRecordStatus.NotWatched, result.Status);
        Assert.Empty(await harness.EventsAsync(Ct));
        Assert.Empty(await harness.FailuresAsync(Ct));
        Assert.Equal(0, harness.Signal.Count);
    }

    // --- Duplicados ---------------------------------------------------------------------------------

    [Fact]
    public async Task The_same_workflow_and_commit_in_a_second_run_is_a_duplicate_with_one_event()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        const string Sha = "abc123def4567";

        var first = await harness.RecordAsync(harness.Failed(10, sha: Sha), Ct);
        var rerun = await harness.RecordAsync(harness.Failed(11, sha: Sha), Ct);

        Assert.Equal(CiFailureOutcome.RunLaunched, first.Outcome);
        Assert.Equal((CiRecordStatus.Recorded, CiFailureOutcome.Duplicate), (rerun.Status, rerun.Outcome));
        Assert.Single(await harness.EventsAsync(Ct));
        var failures = await harness.FailuresAsync(Ct);
        Assert.Equal([CiFailureOutcome.RunLaunched, CiFailureOutcome.Duplicate], failures.Select(f => f.Outcome).Order());
        Assert.Equal(1, harness.Signal.Count);
    }

    [Fact]
    public async Task The_same_run_seen_twice_is_already_recorded()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        await harness.RecordAsync(harness.Failed(10), Ct);
        var again = await harness.RecordAsync(harness.Failed(10), Ct);

        Assert.Equal(CiRecordStatus.AlreadyRecorded, again.Status);
        Assert.Single(await harness.EventsAsync(Ct));
        Assert.Single(await harness.FailuresAsync(Ct));
    }

    [Fact]
    public async Task Same_failure_in_two_polls_gives_one_event_and_the_second_poll_uses_the_ETag()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        harness.Source.RunsByEvent["push"] = new WorkflowRunList(WorkflowRunQueryStatus.Ok, [harness.Failed(10)], "\"etag-1\"", null);

        var first = await harness.Poller.RunCycleAsync(Ct);
        var second = await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal((1, 0, 0), (first.Accepted, first.Ignored, first.Failed));
        Assert.Equal((0, 0, 0), (second.Accepted, second.Ignored, second.Failed));
        Assert.Single(await harness.EventsAsync(Ct));
        Assert.Single(await harness.FailuresAsync(Ct));
        var pushCalls = harness.Source.ListCalls.Where(c => c.Event == "push").ToList();
        Assert.Equal(new string?[] { null, "\"etag-1\"" }, pushCalls.Select(c => c.ETag).ToArray());
    }

    [Fact]
    public async Task A_poll_after_the_webhook_and_a_webhook_after_the_poll_create_a_single_event()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        var run = harness.Failed(10);

        // Webhook primero (con deliveryId), sondeo después.
        var webhook = await harness.RecordAsync(run, Ct, deliveryId: Guid.NewGuid().ToString());
        harness.Source.RunsByEvent["push"] = new WorkflowRunList(WorkflowRunQueryStatus.Ok, [run], null, null);
        await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal(CiFailureOutcome.RunLaunched, webhook.Outcome);
        var row = Assert.Single(await harness.EventsAsync(Ct));
        Assert.Contains("deliveryId", row.PayloadJson, StringComparison.Ordinal);

        // Sondeo primero, webhook después de la misma ejecución.
        var other = harness.Failed(20, workflowId: 2);
        harness.Source.RunsByEvent["push"] = new WorkflowRunList(WorkflowRunQueryStatus.Ok, [other], null, null);
        await harness.Poller.RunCycleAsync(Ct);
        var late = await harness.RecordAsync(other, Ct, deliveryId: Guid.NewGuid().ToString());

        Assert.Equal(CiRecordStatus.AlreadyRecorded, late.Status);
        Assert.Equal(2, (await harness.EventsAsync(Ct)).Count);
    }

    // --- Antibucle -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("codenetix/0b1c2d3e-aaaa-bbbb-cccc-0123456789ab")]
    [InlineData("CodeNetix/anything")]
    public async Task Runs_on_CodeNetix_branches_are_ignored(string branch)
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        var result = await harness.RecordAsync(harness.Failed(10, branch: branch), Ct, branch: branch);

        Assert.Equal(CiRecordStatus.NotApplicable, result.Status);
        Assert.Empty(await harness.EventsAsync(Ct));
        Assert.Empty(await harness.FailuresAsync(Ct));
    }

    [Fact]
    public async Task The_poller_never_even_evaluates_CodeNetix_branch_runs_or_other_branches()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        harness.Source.RunsByEvent["push"] = new WorkflowRunList(
            WorkflowRunQueryStatus.Ok,
            [harness.Failed(10, workflowId: 1, branch: "codenetix/abc"), harness.Failed(11, workflowId: 2, branch: "develop"), harness.Failed(12, workflowId: 3)],
            null,
            null);

        var result = await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal(1, result.Accepted);
        var row = Assert.Single(await harness.EventsAsync(Ct));
        Assert.Equal("ci:o/r@3", row.ObjectKey);
        Assert.Equal(12, Assert.Single(await harness.FailuresAsync(Ct)).WorkflowRunId);
    }

    [Theory]
    [InlineData("trailer")]
    [InlineData("author-email")]
    [InlineData("committer-email")]
    [InlineData("bot-actor")]
    public async Task Runs_on_commits_made_by_CodeNetix_are_recorded_as_self_caused_without_an_event(string variant)
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        var run = variant switch
        {
            "trailer" => harness.Failed(10, codeNetixMessage: true),
            "author-email" => harness.Failed(10, authorEmail: CodeNetixCommitIdentity.Email),
            "committer-email" => harness.Failed(10, committerEmail: CodeNetixCommitIdentity.Email),
            _ => harness.Failed(10, actor: "codenetix[bot]"),
        };

        var result = await harness.RecordAsync(run, Ct);

        Assert.Equal((CiRecordStatus.Recorded, CiFailureOutcome.SelfCaused), (result.Status, result.Outcome));
        Assert.Empty(await harness.EventsAsync(Ct));
        Assert.Equal(CiFailureOutcome.SelfCaused, Assert.Single(await harness.FailuresAsync(Ct)).Outcome);
        Assert.Equal(0, harness.Signal.Count);
    }

    [Fact]
    public async Task A_workflow_with_a_pending_event_gets_no_second_event()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        await harness.RecordAsync(harness.Failed(10, sha: "aaaaaaa1111"), Ct);
        var second = await harness.RecordAsync(harness.Failed(11, sha: "bbbbbbb2222"), Ct);

        Assert.Equal(CiFailureOutcome.Duplicate, second.Outcome);
        Assert.Single(await harness.EventsAsync(Ct));
        Assert.Contains("pendiente", (await harness.FailuresAsync(Ct)).Single(f => f.WorkflowRunId == 11).Detail, StringComparison.Ordinal);

        // Otro workflow del mismo repo es independiente.
        var other = await harness.RecordAsync(harness.Failed(12, workflowId: 2, sha: "ccccccc3333"), Ct);
        Assert.Equal(CiFailureOutcome.RunLaunched, other.Outcome);
    }

    [Theory]
    [InlineData(RunState.Received)]
    [InlineData(RunState.Analyzing)]
    [InlineData(RunState.Coding)]
    [InlineData(RunState.Reviewing)]
    [InlineData(RunState.Deciding)]
    public async Task A_workflow_with_a_run_in_progress_gets_no_new_event(RunState state)
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        var first = await harness.RecordAsync(harness.Failed(10, sha: "aaaaaaa1111"), Ct);
        var runId = Guid.NewGuid();
        await harness.MarkDispatchedAsync(first.EventId!.Value, runId, Ct);
        harness.Runs.States[runId] = state;

        var second = await harness.RecordAsync(harness.Failed(11, sha: "bbbbbbb2222"), Ct);

        Assert.Equal(CiFailureOutcome.Duplicate, second.Outcome);
        Assert.Contains("en curso", (await harness.FailuresAsync(Ct)).Single(f => f.WorkflowRunId == 11).Detail, StringComparison.Ordinal);
        Assert.Single(await harness.EventsAsync(Ct));
    }

    [Fact]
    public async Task A_workflow_with_an_open_CodeNetix_pull_request_gets_no_new_event_but_a_closed_one_does()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        var first = await harness.RecordAsync(harness.Failed(10, sha: "aaaaaaa1111"), Ct);
        var runId = Guid.NewGuid();
        await harness.MarkDispatchedAsync(first.EventId!.Value, runId, Ct);
        harness.Runs.States[runId] = RunState.PullRequestCreated;
        harness.PullRequests.ByRun[runId] = new PullRequestInfo(77, "https://github.com/o/r/pull/77", "codenetix/x", "abc1234", "fix", CiWatchHarness.Start);

        harness.Source.PullRequestOpen[77] = true;
        var whileOpen = await harness.RecordAsync(harness.Failed(11, sha: "bbbbbbb2222"), Ct);

        harness.Source.PullRequestOpen[77] = false;
        var afterClosed = await harness.RecordAsync(harness.Failed(12, sha: "ccccccc3333"), Ct);

        Assert.Equal(CiFailureOutcome.Duplicate, whileOpen.Outcome);
        Assert.Contains("PR de CodeNetix abierta", (await harness.FailuresAsync(Ct)).Single(f => f.WorkflowRunId == 11).Detail, StringComparison.Ordinal);
        Assert.Equal(CiFailureOutcome.RunLaunched, afterClosed.Outcome);
    }

    [Fact]
    public async Task A_finished_failed_run_does_not_block_a_new_event()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        var first = await harness.RecordAsync(harness.Failed(10, sha: "aaaaaaa1111"), Ct);
        var runId = Guid.NewGuid();
        await harness.MarkDispatchedAsync(first.EventId!.Value, runId, Ct);
        harness.Runs.States[runId] = RunState.Failed;

        var second = await harness.RecordAsync(harness.Failed(11, sha: "bbbbbbb2222"), Ct);

        Assert.Equal(CiFailureOutcome.RunLaunched, second.Outcome);
        Assert.Equal(2, (await harness.EventsAsync(Ct)).Count);
    }

    // --- «Ya arreglado» --------------------------------------------------------------------------------

    [Fact]
    public async Task A_newer_green_run_of_the_same_workflow_means_no_event_and_already_fixed()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        var failed = harness.Failed(10, age: TimeSpan.FromHours(2));
        harness.Source.LatestByWorkflow[1] = new WorkflowRunList(
            WorkflowRunQueryStatus.Ok,
            [harness.Failed(11, conclusion: "success", age: TimeSpan.FromHours(1))],
            null,
            null);

        var result = await harness.RecordAsync(failed, Ct);

        Assert.Equal((CiRecordStatus.Recorded, CiFailureOutcome.AlreadyFixed), (result.Status, result.Outcome));
        Assert.Empty(await harness.EventsAsync(Ct));
        var failure = Assert.Single(await harness.FailuresAsync(Ct));
        Assert.Equal(CiFailureOutcome.AlreadyFixed, failure.Outcome);
        Assert.Null(failure.EventId);
        Assert.Contains("verde", failure.Detail, StringComparison.Ordinal);
        Assert.Equal(0, harness.Signal.Count);
    }

    [Theory]
    [InlineData("failure", 1, "RunLaunched")] // la más reciente sigue rota: hay que arreglarla
    [InlineData("timed_out", 1, "RunLaunched")]
    [InlineData("success", 3, "RunLaunched")] // el verde es anterior al fallo: no lo arregla
    public async Task Only_a_newer_non_failing_run_marks_the_failure_as_already_fixed(string latestConclusion, int latestAgeHours, string expected)
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        var failed = harness.Failed(10, age: TimeSpan.FromHours(2));
        harness.Source.LatestByWorkflow[1] = new WorkflowRunList(
            WorkflowRunQueryStatus.Ok,
            [harness.Failed(11, conclusion: latestConclusion, age: TimeSpan.FromHours(latestAgeHours))],
            null,
            null);

        var result = await harness.RecordAsync(failed, Ct);

        Assert.Equal(Enum.Parse<CiFailureOutcome>(expected), result.Outcome);
    }

    [Fact]
    public async Task Already_fixed_does_not_count_towards_the_daily_limit()
    {
        await using var harness = new CiWatchHarness(o => o.DailyLimitPerRepo = 1);
        await harness.WatchAsync("o/r", Ct);
        harness.Source.LatestByWorkflow[1] = new WorkflowRunList(WorkflowRunQueryStatus.Ok, [harness.Failed(99, conclusion: "success")], null, null);

        await harness.RecordAsync(harness.Failed(10, workflowId: 1, age: TimeSpan.FromHours(1)), Ct);
        var launched = await harness.RecordAsync(harness.Failed(11, workflowId: 2), Ct);

        Assert.Equal(CiFailureOutcome.RunLaunched, launched.Outcome);
    }

    // --- Límite diario ------------------------------------------------------------------------------------

    [Fact]
    public async Task The_fourth_failure_of_the_day_is_the_daily_limit_with_no_event()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);

        var outcomes = new List<CiFailureOutcome?>();
        for (var i = 1; i <= 4; i++)
        {
            outcomes.Add((await harness.RecordAsync(harness.Failed(10 + i, workflowId: i), Ct)).Outcome);
        }

        Assert.Equal(
            [CiFailureOutcome.RunLaunched, CiFailureOutcome.RunLaunched, CiFailureOutcome.RunLaunched, CiFailureOutcome.DailyLimit],
            outcomes);
        Assert.Equal(3, (await harness.EventsAsync(Ct)).Count);
        var limited = (await harness.FailuresAsync(Ct)).Single(f => f.Outcome == CiFailureOutcome.DailyLimit);
        Assert.Null(limited.EventId);
        Assert.Contains("Límite diario", limited.Detail, StringComparison.Ordinal);
        Assert.Equal(3, harness.Signal.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task The_daily_limit_is_configurable(int limit)
    {
        await using var harness = new CiWatchHarness(o => o.DailyLimitPerRepo = limit);
        await harness.WatchAsync("o/r", Ct);

        var outcomes = new List<CiFailureOutcome?>();
        for (var i = 1; i <= limit + 1; i++)
        {
            outcomes.Add((await harness.RecordAsync(harness.Failed(10 + i, workflowId: i), Ct)).Outcome);
        }

        Assert.Equal(limit, outcomes.Count(o => o == CiFailureOutcome.RunLaunched));
        Assert.Equal(CiFailureOutcome.DailyLimit, outcomes[^1]);
        Assert.Equal(limit, (await harness.EventsAsync(Ct)).Count);
    }

    [Fact]
    public async Task The_daily_limit_is_per_repository_and_resets_the_next_UTC_day()
    {
        await using var harness = new CiWatchHarness(o => o.DailyLimitPerRepo = 1);
        await harness.WatchAsync("o/r", Ct);
        await harness.WatchAsync("o/s", Ct);

        await harness.RecordAsync(harness.Failed(11, workflowId: 1), Ct);
        var sameRepo = await harness.RecordAsync(harness.Failed(12, workflowId: 2), Ct);
        var otherRepo = await harness.RecordAsync(harness.Failed(13, workflowId: 1), Ct, repository: "o/s");

        harness.Time.Advance(TimeSpan.FromDays(1));
        var nextDay = await harness.RecordAsync(harness.Failed(14, workflowId: 3), Ct);

        Assert.Equal(CiFailureOutcome.DailyLimit, sameRepo.Outcome);
        Assert.Equal(CiFailureOutcome.RunLaunched, otherRepo.Outcome);
        Assert.Equal(CiFailureOutcome.RunLaunched, nextDay.Outcome);
    }

    // --- Sondeo: filtrado extremo a extremo, repos vigilados y permisos ----------------------------

    [Fact]
    public async Task A_poll_only_turns_failure_and_timed_out_into_events()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        harness.Source.RunsByEvent["push"] = new WorkflowRunList(
            WorkflowRunQueryStatus.Ok,
            [
                harness.Failed(10, workflowId: 1, conclusion: "failure"),
                harness.Failed(11, workflowId: 2, conclusion: "timed_out"),
                harness.Failed(12, workflowId: 3, conclusion: "cancelled"),
                harness.Failed(13, workflowId: 4, conclusion: "skipped"),
                harness.Failed(14, workflowId: 5, conclusion: "success"),
            ],
            null,
            null);

        var result = await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal(2, result.Accepted);
        Assert.Equal(["ci:o/r@1", "ci:o/r@2"], (await harness.EventsAsync(Ct)).Select(e => e.ObjectKey).Order());
        Assert.Equal(2, (await harness.FailuresAsync(Ct)).Count);
    }

    [Fact]
    public async Task A_poll_with_no_watched_repository_asks_GitHub_for_nothing()
    {
        await using var harness = new CiWatchHarness();
        harness.Source.RunsByEvent["push"] = new WorkflowRunList(WorkflowRunQueryStatus.Ok, [harness.Failed(10)], null, null);

        var result = await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal((0, 0, 0), (result.Accepted, result.Ignored, result.Failed));
        Assert.Empty(harness.Source.ListCalls);
        Assert.Empty(await harness.EventsAsync(Ct));
    }

    [Fact]
    public async Task A_poll_asks_for_every_configured_event_on_the_default_branch()
    {
        await using var harness = new CiWatchHarness(o => o.Events = ["push", "schedule", "workflow_dispatch", "release"]);
        await harness.WatchAsync("o/r", Ct);

        await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal(["push", "schedule", "workflow_dispatch", "release"], harness.Source.ListCalls.Select(c => c.Event));
        Assert.Equal("main", (await harness.WatchedAsync("o/r", Ct)).Branch);
    }

    [Fact]
    public async Task A_403_from_the_Actions_API_marks_missing_permission_and_creates_no_event()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        harness.Source.RunsByEvent["push"] = WorkflowRunList.Forbidden("a la credencial de GitHub le falta permiso de lectura de Actions en este repositorio");

        var result = await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal((0, 0, 1), (result.Accepted, result.Ignored, result.Failed));
        var watched = await harness.WatchedAsync("o/r", Ct);
        Assert.Equal(CiRepositoryStatus.MissingPermission, watched.Status);
        Assert.Contains("permiso", watched.Message, StringComparison.Ordinal);
        Assert.Empty(await harness.EventsAsync(Ct));
        Assert.Empty(await harness.FailuresAsync(Ct));
    }

    [Fact]
    public async Task A_healthy_poll_after_the_permission_is_granted_recovers_the_repository_status()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        harness.Source.RunsByEvent["push"] = WorkflowRunList.Forbidden("sin permiso");
        await harness.Poller.RunCycleAsync(Ct);

        harness.Source.RunsByEvent["push"] = new WorkflowRunList(WorkflowRunQueryStatus.Ok, [harness.Failed(10)], null, null);
        var result = await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal(1, result.Accepted);
        var watched = await harness.WatchedAsync("o/r", Ct);
        Assert.Equal(CiRepositoryStatus.Ok, watched.Status);
        Assert.Null(watched.Message);
    }

    [Fact]
    public async Task A_403_while_reading_the_latest_run_stops_the_evaluation_with_a_permission_warning_and_no_event()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        harness.Source.RunsByEvent["push"] = new WorkflowRunList(WorkflowRunQueryStatus.Ok, [harness.Failed(10)], null, null);
        harness.Source.LatestByWorkflow[1] = WorkflowRunList.Forbidden("sin permiso de Actions");

        var result = await harness.Poller.RunCycleAsync(Ct);

        Assert.Equal(1, result.Failed);
        Assert.Equal(CiRepositoryStatus.MissingPermission, (await harness.WatchedAsync("o/r", Ct)).Status);
        Assert.Empty(await harness.EventsAsync(Ct));
    }

    [Fact]
    public async Task A_rate_limit_stops_the_cycle_and_reports_the_wait()
    {
        await using var harness = new CiWatchHarness();
        await harness.WatchAsync("o/r", Ct);
        harness.Source.RunsByEvent["push"] = WorkflowRunList.Unavailable(new GitHubQueryFailure("rate limit", true, TimeSpan.FromMinutes(20)));

        var result = await harness.Poller.RunCycleAsync(Ct);

        Assert.True(result.RateLimited);
        Assert.Equal(TimeSpan.FromMinutes(20), result.RetryAfter);
        Assert.Empty(await harness.EventsAsync(Ct));
    }

    [Fact]
    public void Backoff_waits_for_the_reset_but_never_more_than_one_hour_unless_the_interval_is_longer()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), CiWatchPollingService.Backoff(TimeSpan.FromMinutes(5), null));
        Assert.Equal(TimeSpan.FromMinutes(5), CiWatchPollingService.Backoff(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        Assert.Equal(TimeSpan.FromMinutes(20), CiWatchPollingService.Backoff(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20)));
        Assert.Equal(CiWatchPollingService.MaxRateLimitWait, CiWatchPollingService.Backoff(TimeSpan.FromMinutes(5), TimeSpan.FromHours(5)));
    }
}
