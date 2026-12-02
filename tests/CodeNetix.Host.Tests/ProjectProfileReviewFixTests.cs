using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.Pipeline.Features.ResolveConfig;
using CodeNetix.Sandbox;
using CodeNetix.Sandbox.Testing;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 9.2, correcciones de la revisión: tests que desaparecen del informe (H1), node_modules fuera de la huella
/// (H2), redacción de fallos previos (M1), informes obsoletos y filtrado en find (M2, M3), claves de Jest con archivo y
/// nombres duplicados (M4), línea base sin informe (L1), globs absolutos (L2) y <c>project.test</c> sin perfil (L5).
/// </summary>
public sealed class ProjectProfileReviewFixTests : IDisposable
{
    private const string GitHubToken = "ghp_testtoken0123456789abcdefghijklmn";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-profile-fix-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SandboxExecResult Ok(string stdout = "") => new(0, stdout, string.Empty, TimedOut: false, Truncated: false);

    private static ParsedTestRun Run(params (string Name, string Outcome)[] cases) =>
        TestOutcomes.FromResults([.. cases.Select(c => new TestCaseResult(c.Name, c.Outcome, c.Outcome == "Failed" ? "boom" : null))], TimeSpan.FromSeconds(1));

    private static string Trx(params (string Name, string Outcome)[] tests) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun id="1" name="run" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            {string.Join("\n", tests.Select((t, i) => $"<UnitTestResult testId=\"t{i}\" testName=\"{t.Name}\" outcome=\"{t.Outcome}\" duration=\"00:00:00.0100000\" />"))}
          </Results>
        </TestRun>
        """;

    // --- H1 -------------------------------------------------------------------------------------

    [Fact]
    public async Task Dotnet_project_that_stops_loading_never_passes_behind_a_preexisting_failure_of_another_project()
    {
        // Línea base: el proyecto A pasa; el proyecto B tiene un fallo previo.
        var crashed = false;
        var session = new FakeSandboxSession(Guid.NewGuid())
        {
            ExecHandler = cmd => cmd.Executable switch
            {
                "dotnet" when cmd.Arguments.Contains("test") => crashed
                    ? new SandboxExecResult(1, string.Empty, "Could not load test project A", false, false)
                    : new SandboxExecResult(1, string.Empty, "1 failed", false, false),
                "find" => Ok(crashed ? $"{cmd.Arguments[0]}/b.trx\n" : $"{cmd.Arguments[0]}/a.trx\n{cmd.Arguments[0]}/b.trx\n"),
                "cat" when cmd.Arguments[0].EndsWith("/a.trx", StringComparison.Ordinal) => Ok(Trx(("A.Tests.Ok", "Passed"))),
                "cat" when cmd.Arguments[0].EndsWith("/b.trx", StringComparison.Ordinal) => Ok(crashed
                    ? Trx(("B.Tests.Broken", "Failed"), ("B.Tests.New", "Passed"))
                    : Trx(("B.Tests.Broken", "Failed"))),
                _ => Ok(),
            },
        };

        var runner = new DotnetTestRunner();
        var baseline = await runner.CaptureBaselineAsync(session, Ct);
        Assert.True(baseline.WasFailing("B.Tests.Broken"));

        // El proyecto A deja de cargar (sin TRX); B sigue con su fallo previo y añade un test nuevo.
        crashed = true;
        var report = await runner.RunAsync(session, baseline, Ct);

        Assert.False(report.Passed);
        var missing = Assert.Single(report.FailedTestCases);
        Assert.Equal("A.Tests.Ok", missing.Name);
        Assert.Equal(TestOutcomes.MissingOutcome, missing.Outcome);
        Assert.Equal("B.Tests.Broken", Assert.Single(report.PreexistingFailures).Name);
    }

    [Fact]
    public void A_passing_baseline_test_missing_from_the_report_blocks_and_the_crash_rule_respects_it()
    {
        var baseline = TestOutcomes.ToBaseline(Run(("A", "Passed"), ("P", "Failed"), ("S", "Skipped")));

        var report = TestOutcomes.ToReport(Run(("P", "Failed"), ("N", "Passed")), baseline);
        Assert.False(report.Passed);
        Assert.Equal(["A"], report.FailedTestCases.Select(f => f.Name));
        Assert.Equal(1, report.FailedTests);
        Assert.Equal(3, report.TotalTests);

        // Un omitido que desaparece no bloquea; con todo presente, el fallo previo explica el código de salida.
        var complete = TestOutcomes.ToReport(Run(("A", "Passed"), ("P", "Failed"), ("N", "Passed")), baseline);
        Assert.True(complete.Passed);
        Assert.Same(complete, TestOutcomes.WithCrashFailure(complete, 1, "npm test", "salida"));
    }

    // --- M4 -------------------------------------------------------------------------------------

    [Fact]
    public void Jest_keys_include_the_file_so_a_regression_does_not_hide_behind_a_homonymous_preexisting_failure()
    {
        static string Jest(string aStatus, string bStatus) =>
            $$"""
            {"testResults":[
              {"name":"/workspace/src/a.test.js","status":"failed","assertionResults":[{"ancestorTitles":[],"fullName":"works","title":"works","status":"{{aStatus}}","failureMessages":["x"]}]},
              {"name":"/workspace/src/b.test.js","status":"passed","assertionResults":[{"ancestorTitles":[],"fullName":"works","title":"works","status":"{{bStatus}}","failureMessages":["y"]}]}
            ]}
            """;

        var baseline = TestOutcomes.ToBaseline(JestJsonParser.Parse(Jest("failed", "passed")));
        Assert.True(baseline.WasFailing("src/a.test.js > works"));
        Assert.False(baseline.WasFailing("src/b.test.js > works"));

        var report = TestOutcomes.ToReport(JestJsonParser.Parse(Jest("failed", "failed")), baseline);
        Assert.False(report.Passed);
        Assert.Equal("src/b.test.js > works", Assert.Single(report.FailedTestCases).Name);
        Assert.Equal("src/a.test.js > works", Assert.Single(report.PreexistingFailures).Name);
    }

    [Fact]
    public void Duplicated_names_are_never_treated_as_preexisting_failures()
    {
        var baseline = TestOutcomes.ToBaseline(Run(("dup", "Failed"), ("dup", "Passed")));
        Assert.True(baseline.WasFailing("dup"));

        var report = TestOutcomes.ToReport(Run(("dup", "Failed"), ("dup", "Failed"), ("N", "Passed")), baseline);
        Assert.False(report.Passed);
        Assert.Empty(report.PreexistingFailures);
        Assert.Equal(2, report.FailedTestCases.Count);
    }

    // --- M2, M3, L1 -------------------------------------------------------------------------------

    [Fact]
    public async Task Results_are_listed_with_a_name_filter_and_only_after_the_start_marker()
    {
        var profile = new ProjectProfile(ProjectProfileKind.Java, ProjectProfileOrigin.Config, ".", null, null,
            "mvn -B test", "**/target/surefire-reports/TEST-*.xml", TestResultFormat.Junit);
        var session = new FakeSandboxSession(Guid.NewGuid()) { ExecHandler = _ => Ok() };

        await new ProjectTestRunner().RunAsync(session, profile, TestBaseline.Empty, Ct);

        var prepare = Assert.Single(session.Commands, c => c.Executable == "sh" && c.Arguments[1].Contains("mkdir -p", StringComparison.Ordinal));
        Assert.Contains("touch -- \"$1/.start\"", prepare.Arguments[1], StringComparison.Ordinal);
        var resultsDir = prepare.Arguments[3];

        var listing = Assert.Single(session.Commands, c => c.Executable == "sh" && c.Arguments[1].StartsWith("[ -d", StringComparison.Ordinal));
        Assert.Contains("-name \"$2\" -newer \"$3\"", listing.Arguments[1], StringComparison.Ordinal);
        Assert.Equal("/workspace", listing.Arguments[3]);
        Assert.Equal("TEST-*.xml", listing.Arguments[4]);
        Assert.Equal($"{resultsDir}/.start", listing.Arguments[5]);
    }

    [Fact]
    public async Task Baseline_without_report_does_not_run_the_tests()
    {
        var profile = new ProjectProfile(ProjectProfileKind.Custom, ProjectProfileOrigin.Config, ".", "make deps", null, "make test", null, null);
        var session = new FakeSandboxSession(Guid.NewGuid()) { ExecHandler = _ => Ok() };

        var baseline = await new ProjectTestRunner().CaptureBaselineAsync(session, profile, Ct);

        Assert.Empty(baseline.ExistingTests);
        Assert.Contains(session.Commands, c => c.Arguments.Length > 1 && c.Arguments[1] == "make deps");
        Assert.DoesNotContain(session.Commands, c => c.Arguments.Length > 1 && c.Arguments[1] == "make test");
    }

    // --- L2, L5 -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("/etc/*.xml")]
    [InlineData("\\tmp\\*.xml")]
    [InlineData("C:/x/*.xml")]
    public void Absolute_result_globs_are_rejected(string pattern)
    {
        Assert.Throws<FormatException>(() => ResultGlob.Create(pattern, "/workspace", "/tmp/r"));
        var validation = RepoConfigValidator.Validate($"version: 1\nproject:\n  test: make test\n  test_results: '{pattern}'\n");
        Assert.False(validation.IsValid);
        Assert.Contains("$.project.test_results: debe ser relativo a workdir o empezar por $CODENETIX_RESULTS", validation.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Result_globs_with_dots_are_rejected_and_matching_is_linear()
    {
        Assert.False(RepoConfigValidator.Validate("version: 1\nproject:\n  test_results: reports/../../x.xml\n").IsValid);
        Assert.True(RepoConfigValidator.Validate("version: 1\nproject:\n  test_results: $CODENETIX_RESULTS/*.xml\n").IsValid);

        var glob = ResultGlob.Create(string.Concat(Enumerable.Repeat("*a", 40)) + "b", "/workspace", "/tmp/r");
        Assert.False(glob.IsMatch("/workspace/" + new string('a', 5000)));
        Assert.Equal("x\\[1\\].xml", ResultGlob.Create("out/x[1].xml", "/workspace", "/tmp/r").FileNamePattern);
        Assert.Equal("*", ResultGlob.Create("out/**", "/workspace", "/tmp/r").FileNamePattern);
    }

    [Fact]
    public void Project_test_without_profile_is_custom_even_when_a_profile_would_be_detected()
    {
        var facts = new ProjectFacts(
            WorkdirStatus.Ok,
            new HashSet<string>(["package.json", "package-lock.json"], StringComparer.Ordinal),
            """{"devDependencies":{"vitest":"3"}}""",
            null,
            ProjectProfileResolver.ProbedTools.ToHashSet());

        var custom = ProjectProfileResolver.Resolve(new ProjectSettings(Test: "node --test"), facts).Profile!;
        Assert.Equal(ProjectProfileKind.Custom, custom.Kind);
        Assert.Equal(ProjectProfileOrigin.Config, custom.Origin);
        Assert.Null(custom.Install);
        Assert.Null(custom.Build);

        var node = ProjectProfileResolver.Resolve(new ProjectSettings(ProjectProfileKind.Node, Test: "node --test"), facts).Profile!;
        Assert.Equal("npm ci", node.Install);
    }

    // --- H2 (host) --------------------------------------------------------------------------------

    [Theory]
    [InlineData("node_modules/a/index.js", true)]
    [InlineData("apps/web/node_modules/x", true)]
    [InlineData("node_modules", true)]
    [InlineData("src/node_modules_helper.js", false)]
    [InlineData("src/Node_Modules/x", false)]
    public void Workspace_manifest_excludes_node_modules_like_find_prune(string path, bool excluded) =>
        Assert.Equal(excluded, WorkspaceManifest.IsExcluded(path));

    [Fact]
    public void Workspace_manifest_script_prunes_node_modules_in_both_finds()
    {
        Assert.Equal(2, WorkspaceManifest.Script.Split("-name node_modules -prune -o").Length - 1);
    }

    // --- M1 ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Preexisting_failures_are_redacted_before_reaching_report_json_and_the_api()
    {
        var webRoot = Path.Combine(_root, "wwwroot");
        Directory.CreateDirectory(webRoot);
        await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<html></html>", Ct);
        await using var factory = new CodeNetixFactory(Path.Combine(_root, "data"), webRoot, new Dictionary<string, string?>(CodeNetixFactory.CompleteSettings));
        factory.TestRunner.DefaultReport = new TestReport(true, 2, 1, 0, 0, ["T.New"], [], TimeSpan.FromSeconds(1))
        {
            PreexistingFailures = [new TestCaseResult($"T.Old_{GitHubToken}", "Failed", $"falla con {GitHubToken}", $"at {GitHubToken}")],
            FixedTests = [$"T.Fixed_{GitHubToken}"],
        };

        using var client = factory.CreateAuthorizedClient();
        using var submit = await client.PostAsJsonAsync("/api/events/manual", new { url = "https://github.com/O/R/issues/42", requestId = Guid.NewGuid().ToString() }, Ct);
        Assert.Equal(HttpStatusCode.Created, submit.StatusCode);
        using var created = JsonDocument.Parse(await submit.Content.ReadAsStringAsync(Ct));
        var eventId = created.RootElement.GetProperty("eventId").GetGuid();

        var stopAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        string? body = null;
        while (DateTimeOffset.UtcNow < stopAt)
        {
            using var ev = await client.GetAsync($"/api/events/{eventId}", Ct);
            using var evDoc = JsonDocument.Parse(await ev.Content.ReadAsStringAsync(Ct));
            if (evDoc.RootElement.TryGetProperty("runId", out var r) && r.ValueKind == JsonValueKind.String)
            {
                body = await client.GetStringAsync($"/api/runs/{r.GetGuid()}", Ct);
                using var runDoc = JsonDocument.Parse(body);
                if (runDoc.RootElement.GetProperty("state").GetString() is "PullRequestCreated" or "Failed")
                {
                    break;
                }
            }

            await Task.Delay(50, Ct);
        }

        Assert.NotNull(body);
        using var doc = JsonDocument.Parse(body);
        var report = doc.RootElement.GetProperty("testReport");
        Assert.Equal(JsonValueKind.Object, report.ValueKind);
        var preexisting = Assert.Single(report.GetProperty("preexistingFailures").EnumerateArray());
        Assert.DoesNotContain(GitHubToken, preexisting.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(GitHubToken, report.GetProperty("fixedTests").GetRawText(), StringComparison.Ordinal);
        Assert.Contains("falla con", preexisting.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(GitHubToken, body, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Limpieza de mejor esfuerzo.
        }
    }
}
