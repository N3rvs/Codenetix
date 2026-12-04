using CodeNetix.Contracts;
using CodeNetix.Sandbox;
using CodeNetix.Sandbox.Testing;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Pruebas con Microsoft.Testing.Platform (MTP): detección, comando exacto, código de salida 5 y 8, y la regla de
/// aprobación que acepta un test arreglado como evidencia aunque no haya ningún test nuevo.
/// </summary>
public sealed class MtpAndFixedTestsTests
{
    private const string Prefix =
        "dotnet test --no-build --nologo -p:UseArtifactsOutput=true -p:ArtifactsPath=/tmp/codenetix-artifacts --results-directory \"$CODENETIX_RESULTS\" ";

    private const string MtpGlobalJson = """{ "sdk": { "version": "10.0.100" }, "test": { "runner": "Microsoft.Testing.Platform" } }""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SandboxExecResult Result(int code, string stdout = "", string stderr = "") => new(code, stdout, stderr, TimedOut: false, Truncated: false);

    private static ProjectFacts Facts(string? globalJson, params string[] packages) =>
        new(
            WorkdirStatus.Ok,
            new HashSet<string>(["App.slnx", "global.json"], StringComparer.Ordinal),
            null,
            null,
            ProjectProfileResolver.ProbedTools.ToHashSet())
        {
            GlobalJsons = globalJson is null ? [] : [globalJson],
            DotnetTestPackages = packages.ToHashSet(StringComparer.Ordinal),
        };

    private static ParsedTestRun Run(params (string Name, string Outcome)[] cases) =>
        TestOutcomes.FromResults([.. cases.Select(c => new TestCaseResult(c.Name, c.Outcome, c.Outcome == "Failed" ? "boom" : null))], TimeSpan.FromSeconds(1));

    // --- Detección -------------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"test":{"runner":"Microsoft.Testing.Platform"}}""", true)]
    [InlineData("""{"test":{"runner":"microsoft.testing.platform"}}""", true)]
    [InlineData("{ /* c */ \"test\": { \"runner\": \"Microsoft.Testing.Platform\", }, }", true)]
    [InlineData("""{"test":{"runner":"VSTest"}}""", false)]
    [InlineData("""{"sdk":{"version":"10.0.100"}}""", false)]
    [InlineData("""{"test":"Microsoft.Testing.Platform"}""", false)]
    [InlineData("{ no es json", false)]
    [InlineData("", false)]
    public void Global_json_decides_whether_the_repo_uses_mtp(string json, bool expected) =>
        Assert.Equal(expected, ProjectProfileResolver.IsMtpRepo([json]));

    [Fact]
    public void Any_global_json_of_root_or_workdir_can_activate_mtp() =>
        Assert.True(ProjectProfileResolver.IsMtpRepo(["""{"sdk":{}}""", MtpGlobalJson]));

    [Theory]
    [InlineData("xunit.v3", "--report-xunit-trx")]
    [InlineData("mstest", "--report-trx")]
    [InlineData("microsoft.testing.extensions.trxreport", "--report-trx")]
    [InlineData(null, "--report-trx")]
    public void Mtp_command_picks_the_report_option_from_the_test_packages(string? package, string option)
    {
        var profile = ProjectProfileResolver.Resolve(null, Facts(MtpGlobalJson, package is null ? [] : [package])).Profile!;

        Assert.Equal(Prefix + option, profile.Test);
        Assert.DoesNotContain("--logger", profile.Test, StringComparison.Ordinal);
        Assert.Equal("$CODENETIX_RESULTS/**/*.trx", profile.TestResults);
        Assert.Equal(TestResultFormat.Trx, profile.TestFormat);
        Assert.False(ProjectProfileResolver.IsDefaultDotnet(profile));
        Assert.True(ProjectProfileResolver.IsMtpTestCommand(profile.Test));
    }

    [Fact]
    public void Xunit_v3_wins_over_the_trx_extension_package()
    {
        var profile = ProjectProfileResolver.Resolve(null, Facts(MtpGlobalJson, "xunit.v3", "microsoft.testing.extensions.trxreport")).Profile!;
        Assert.EndsWith("--report-xunit-trx", profile.Test, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"test":{"runner":"VSTest"}}""")]
    public void Vstest_mode_keeps_the_original_command_exactly(string? globalJson)
    {
        var profile = ProjectProfileResolver.Resolve(null, Facts(globalJson, "xunit.v3")).Profile!;

        Assert.Equal(Prefix + "--logger trx", profile.Test);
        Assert.Equal(ProjectProfileResolver.DotnetTest, profile.Test);
        Assert.True(ProjectProfileResolver.IsDefaultDotnet(profile));
        Assert.False(ProjectProfileResolver.IsMtpTestCommand(profile.Test));
    }

    [Fact]
    public async Task Detection_reads_global_json_and_packages_inside_the_sandbox()
    {
        var session = new FakeSandboxSession(Guid.NewGuid())
        {
            ExecHandler = cmd =>
            {
                if (cmd.Executable == "head" && cmd.Arguments[^1] == "/workspace/global.json")
                {
                    return Result(0, MtpGlobalJson);
                }

                if (cmd.Executable == "sh" && cmd.Arguments[1].StartsWith("for t in", StringComparison.Ordinal))
                {
                    return Result(0, "dotnet\n");
                }

                if (cmd.Executable == "sh" && cmd.Arguments[1].StartsWith("cd -P", StringComparison.Ordinal))
                {
                    return Result(0, "App.slnx\nglobal.json\n");
                }

                if (cmd.Executable == "sh" && cmd.Arguments[1].Contains("xargs", StringComparison.Ordinal))
                {
                    return Result(0, "xunit.v3\n");
                }

                return Result(0);
            },
        };

        var resolution = await new ProjectTestRunner().ResolveProfileAsync(session, null, Ct);

        Assert.Equal(Prefix + "--report-xunit-trx", resolution!.Profile!.Test);
    }

    [Fact]
    public async Task Detection_does_not_look_for_packages_in_vstest_repos()
    {
        var session = new FakeSandboxSession(Guid.NewGuid())
        {
            ExecHandler = cmd => cmd.Executable == "sh" && cmd.Arguments[1].StartsWith("for t in", StringComparison.Ordinal)
                ? Result(0, "dotnet\n")
                : cmd.Executable == "sh" && cmd.Arguments[1].StartsWith("cd -P", StringComparison.Ordinal)
                    ? Result(0, "App.slnx\n")
                    : Result(0),
        };

        var resolution = await new ProjectTestRunner().ResolveProfileAsync(session, null, Ct);

        Assert.Equal(ProjectProfileResolver.DotnetTest, resolution!.Profile!.Test);
        Assert.DoesNotContain(session.Commands, c => c.Arguments.Any(a => a.Contains("xargs", StringComparison.Ordinal)));
    }

    // --- Códigos de salida -----------------------------------------------------------------------

    private static ProjectProfile MtpProfile(string option = "--report-trx") =>
        ProjectProfileResolver.Resolve(null, Facts(MtpGlobalJson, option == "--report-trx" ? [] : ["xunit.v3"])).Profile!;

    private static FakeSandboxSession SessionWithTestExit(int exitCode) =>
        new(Guid.NewGuid())
        {
            ExecHandler = cmd => cmd.Executable == "sh" && cmd.Arguments[1].StartsWith("dotnet test", StringComparison.Ordinal)
                ? Result(exitCode, "Handshake failures")
                : Result(0),
        };

    [Fact]
    public async Task Exit_code_5_without_a_trx_reports_that_the_project_needs_a_trx_reporter()
    {
        var report = await new ProjectTestRunner().RunAsync(SessionWithTestExit(5), MtpProfile(), TestBaseline.Empty, Ct);

        Assert.False(report.Passed);
        var failure = Assert.Single(report.FailedTestCases);
        Assert.Contains("necesita un reportero TRX", failure.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("project.test", failure.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("test_results", failure.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Handshake failures", failure.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exit_code_8_means_zero_tests_and_is_not_a_failure_but_does_not_pass()
    {
        var report = await new ProjectTestRunner().RunAsync(SessionWithTestExit(8), MtpProfile(), TestBaseline.Empty, Ct);

        Assert.Empty(report.FailedTestCases);
        Assert.Equal(0, report.FailedTests);
        Assert.False(report.Passed);
    }

    [Fact]
    public async Task Vstest_mode_without_a_trx_still_fails_with_the_generic_message()
    {
        var profile = ProjectProfileResolver.Resolve(null, Facts(null)).Profile!;
        var session = SessionWithTestExit(5);

        var report = await new ProjectTestRunner().RunAsync(session, profile, TestBaseline.Empty, Ct);

        Assert.DoesNotContain(report.FailedTestCases, f => f.ErrorMessage!.Contains("reportero TRX", StringComparison.Ordinal));
        Assert.False(report.Passed);
    }

    // --- Regla de aprobación ---------------------------------------------------------------------

    [Fact]
    public void A_fixed_test_alone_passes_without_any_new_test()
    {
        var baseline = TestOutcomes.ToBaseline(Run(("A", "Passed"), ("B", "Failed")));

        var report = TestOutcomes.ToReport(Run(("A", "Passed"), ("B", "Passed")), baseline);

        Assert.Empty(report.NewTests);
        Assert.Equal(["B"], report.FixedTests);
        Assert.True(report.Passed);
    }

    [Fact]
    public void Neither_new_nor_fixed_tests_does_not_pass()
    {
        var baseline = TestOutcomes.ToBaseline(Run(("A", "Passed"), ("B", "Failed")));

        var report = TestOutcomes.ToReport(Run(("A", "Passed"), ("B", "Failed")), baseline);

        Assert.Empty(report.NewTests);
        Assert.Empty(report.FixedTests);
        Assert.False(report.Passed);
    }

    [Fact]
    public void A_regression_still_fails_even_with_a_fixed_test()
    {
        var baseline = TestOutcomes.ToBaseline(Run(("A", "Passed"), ("B", "Failed")));

        var report = TestOutcomes.ToReport(Run(("A", "Failed"), ("B", "Passed")), baseline);

        Assert.Equal(["B"], report.FixedTests);
        Assert.False(report.Passed);
    }
}
