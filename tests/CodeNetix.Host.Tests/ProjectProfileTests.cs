using System.Collections.Immutable;
using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.Pipeline.Features.DecideMerge;
using CodeNetix.Pipeline.Features.ResolveConfig;
using CodeNetix.Pipeline.Features.RunPipeline;
using CodeNetix.Sandbox;
using CodeNetix.Sandbox.Gateway;
using CodeNetix.Sandbox.Testing;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 9.2 (cualquier proyecto): detección de perfiles, lectores JUnit/TRX/Jest con muestras reales, línea base
/// con resultado por test, criterio de aprobado, validación de <c>project</c> en <c>codenetix.yml</c>, salida de red por
/// perfil, ejecutor con perfiles sobre un Sandbox falso y el orquestador de extremo a extremo.
/// </summary>
public sealed class ProjectProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-profile-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly string _webRoot;

    public ProjectProfileTests()
    {
        _data = Path.Combine(_root, "data");
        _webRoot = Path.Combine(_root, "wwwroot");
        Directory.CreateDirectory(_webRoot);
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<html></html>");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IReadOnlySet<string> AllTools = ProjectProfileResolver.ProbedTools.Except(["python3", "uv", "poetry", "java", "mvn", "gradle"]).ToHashSet();

    private static ProjectFacts Facts(string[] files, string? packageJson = null, string? yarnLock = null, IReadOnlySet<string>? tools = null) =>
        new(WorkdirStatus.Ok, files.ToHashSet(StringComparer.Ordinal), packageJson, yarnLock, tools ?? AllTools);

    // --- Detección ----------------------------------------------------------------------------

    [Theory]
    [InlineData("App.sln")]
    [InlineData("App.slnx")]
    [InlineData("App.csproj")]
    public void Dotnet_is_detected_with_the_exact_original_commands(string file)
    {
        var profile = ProjectProfileResolver.Resolve(null, Facts([file, "package.json"])).Profile!;
        Assert.Equal(ProjectProfileKind.Dotnet, profile.Kind);
        Assert.Equal(ProjectProfileOrigin.Detected, profile.Origin);
        Assert.True(ProjectProfileResolver.IsDefaultDotnet(profile));
        Assert.True(profile.TestsCounted);
        Assert.Equal(TestResultFormat.Trx, profile.TestFormat);
    }

    [Theory]
    [InlineData("package-lock.json", null, "npm ci", "npx --no vitest run")]
    [InlineData("pnpm-lock.yaml", null, "corepack pnpm install --frozen-lockfile", "corepack pnpm exec vitest run")]
    [InlineData("yarn.lock", "# yarn lockfile v1\n", "corepack yarn install --frozen-lockfile", "corepack yarn vitest run")]
    [InlineData("yarn.lock", "__metadata:\n  version: 8\n", "corepack yarn install --immutable", "corepack yarn vitest run")]
    [InlineData(null, null, "npm install", "npx --no vitest run")]
    public void Node_install_follows_the_lockfile_and_vitest_reports_junit(string? lockfile, string? yarnHead, string install, string testPrefix)
    {
        string[] files = lockfile is null ? ["package.json"] : ["package.json", lockfile];
        var profile = ProjectProfileResolver.Resolve(
            null,
            Facts(files, """{"devDependencies":{"vitest":"^3"},"scripts":{"build":"tsc"}}""", yarnHead)).Profile!;

        Assert.Equal(ProjectProfileKind.Node, profile.Kind);
        Assert.Equal(install, profile.Install);
        Assert.StartsWith(testPrefix, profile.Test, StringComparison.Ordinal);
        Assert.Contains("--reporter=junit --outputFile=\"$CODENETIX_RESULTS/vitest.xml\"", profile.Test, StringComparison.Ordinal);
        Assert.Equal("$CODENETIX_RESULTS/vitest.xml", profile.TestResults);
        Assert.Equal(TestResultFormat.Junit, profile.TestFormat);
        Assert.NotNull(profile.Build);
    }

    [Fact]
    public void Node_with_jest_uses_the_jest_json_report_and_a_plain_test_script_is_uncounted()
    {
        var jest = ProjectProfileResolver.Resolve(null, Facts(["package.json", "package-lock.json"], """{"devDependencies":{"jest":"29"}}""")).Profile!;
        Assert.Equal("npx --no jest --ci --json --outputFile=\"$CODENETIX_RESULTS/jest.json\"", jest.Test);
        Assert.Equal(TestResultFormat.JestJson, jest.TestFormat);

        var script = ProjectProfileResolver.Resolve(null, Facts(["package.json"], """{"scripts":{"test":"mocha"}}""")).Profile!;
        Assert.Equal("npm test", script.Test);
        Assert.False(script.TestsCounted);

        // El script por defecto de npm init no cuenta como pruebas.
        var none = ProjectProfileResolver.Resolve(null, Facts(["package.json"], """{"scripts":{"test":"echo \"Error: no test specified\" && exit 1"}}"""));
        Assert.Null(none.Profile);
        Assert.True(none.IsConfigurationError);
        Assert.Equal(ProjectProfileResolver.NoTestMessage, none.Error);
    }

    [Theory]
    [InlineData("pyproject.toml", "Python")]
    [InlineData("requirements-dev.txt", "Python")]
    [InlineData("pom.xml", "Java")]
    [InlineData("build.gradle.kts", "Java")]
    public void Python_and_java_fail_clearly_while_the_image_has_no_tools(string file, string language)
    {
        var resolution = ProjectProfileResolver.Resolve(null, Facts([file]));
        Assert.Null(resolution.Profile);
        Assert.False(resolution.IsConfigurationError);
        Assert.StartsWith($"Este proyecto es {language} y la imagen del Sandbox aún no trae sus herramientas", resolution.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Python_and_java_resolve_with_junit_when_the_tools_exist()
    {
        var tools = ProjectProfileResolver.ProbedTools.ToHashSet();
        var python = ProjectProfileResolver.Resolve(null, Facts(["pyproject.toml", "requirements.txt"], tools: tools)).Profile!;
        Assert.Contains("python3 -m venv /tmp/codenetix-venv", python.Install, StringComparison.Ordinal);
        Assert.Contains("pip install -r 'requirements.txt'", python.Install, StringComparison.Ordinal);
        Assert.Contains("pip install -e .", python.Install, StringComparison.Ordinal);
        Assert.Contains("python -m pytest --junitxml=\"$CODENETIX_RESULTS/pytest.xml\"", python.Test, StringComparison.Ordinal);

        var maven = ProjectProfileResolver.Resolve(null, Facts(["pom.xml"], tools: tools)).Profile!;
        Assert.Equal("mvn -B -q -DskipTests install", maven.Install);
        Assert.Equal("mvn -B test", maven.Test);
        Assert.Equal("**/target/surefire-reports/*.xml", maven.TestResults);

        var gradle = ProjectProfileResolver.Resolve(null, Facts(["build.gradle", "gradlew"], tools: tools)).Profile!;
        // Historia 9.3: la caché del proyecto (.gradle) va a /tmp, nunca a /workspace ni a la PR.
        Assert.Equal("./gradlew --project-cache-dir /tmp/gradle-project assemble", gradle.Build);
        Assert.Equal("./gradlew --project-cache-dir /tmp/gradle-project test", gradle.Test);

        var plainGradle = ProjectProfileResolver.Resolve(null, Facts(["build.gradle.kts"], tools: tools)).Profile!;
        Assert.Equal("gradle --project-cache-dir /tmp/gradle-project test", plainGradle.Test);
        Assert.Equal("**/build/test-results/test/*.xml", gradle.TestResults);
    }

    [Fact]
    public void Nothing_recognizable_asks_for_project_test_and_a_custom_command_without_results_is_uncounted()
    {
        var nothing = ProjectProfileResolver.Resolve(null, Facts(["README.md"]));
        Assert.True(nothing.IsConfigurationError);
        Assert.Equal(ProjectProfileResolver.NoTestMessage, nothing.Error);

        var custom = ProjectProfileResolver.Resolve(new ProjectSettings(Test: "make test"), Facts(["README.md", "Makefile"])).Profile!;
        Assert.Equal(ProjectProfileKind.Custom, custom.Kind);
        Assert.Equal(ProjectProfileOrigin.Config, custom.Origin);
        Assert.Equal("make test", custom.Test);
        Assert.False(custom.TestsCounted);

        // Un comando propio en un repo .NET deja de ser el perfil por defecto y su informe solo cuenta si se indica.
        var dotnetCustom = ProjectProfileResolver.Resolve(new ProjectSettings(Test: "dotnet test"), Facts(["App.slnx"])).Profile!;
        Assert.False(ProjectProfileResolver.IsDefaultDotnet(dotnetCustom));
        Assert.False(dotnetCustom.TestsCounted);
    }

    [Fact]
    public void Workdir_missing_or_outside_is_a_configuration_error_and_settings_override_detection()
    {
        var missing = ProjectProfileResolver.Resolve(new ProjectSettings(Workdir: "apps/web"), Facts([]) with { WorkdirStatus = WorkdirStatus.Missing });
        Assert.True(missing.IsConfigurationError);
        Assert.Contains("apps/web", missing.Error, StringComparison.Ordinal);

        var outside = ProjectProfileResolver.Resolve(new ProjectSettings(Workdir: "link"), Facts([]) with { WorkdirStatus = WorkdirStatus.OutsideWorkspace });
        Assert.Contains("sale del repositorio", outside.Error, StringComparison.Ordinal);

        var overridden = ProjectProfileResolver.Resolve(
            new ProjectSettings(ProjectProfileKind.Node, "apps/web", Install: "npm ci --ignore-scripts", TimeoutMinutes: 3),
            Facts(["package.json"], """{"devDependencies":{"vitest":"1"}}""")).Profile!;
        Assert.Equal(ProjectProfileOrigin.Config, overridden.Origin);
        Assert.Equal("apps/web", overridden.Workdir);
        Assert.Equal("npm ci --ignore-scripts", overridden.Install);
        Assert.Equal(3, overridden.TimeoutMinutes);
        Assert.Equal("$CODENETIX_RESULTS/vitest.xml", overridden.TestResults);
        Assert.Equal("/workspace/apps/web", ProjectTestRunner.WorkdirPath(overridden.Workdir));
    }

    // --- Lectores de resultados -------------------------------------------------------------

    private const string Surefire =
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <testsuite xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" name="com.acme.CalcTest" time="0.05" tests="3" errors="1" skipped="1" failures="0">
          <properties><property name="java.version" value="21"/></properties>
          <testcase name="adds" classname="com.acme.CalcTest" time="0.01"/>
          <testcase name="divides" classname="com.acme.CalcTest" time="0.02">
            <error message="/ by zero" type="java.lang.ArithmeticException">java.lang.ArithmeticException: / by zero
            at com.acme.Calc.div(Calc.java:5)</error>
          </testcase>
          <testcase name="ignored" classname="com.acme.CalcTest" time="0"><skipped/></testcase>
        </testsuite>
        """;

    private const string Gradle =
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <testsuite name="com.acme.FooTest" tests="2" skipped="0" failures="1" errors="0" timestamp="2026-12-02T10:00:00" hostname="h" time="0.01">
          <properties/>
          <testcase name="works()" classname="com.acme.FooTest" time="0.003"/>
          <testcase name="breaks()" classname="com.acme.FooTest" time="0.004">
            <failure message="org.opentest4j.AssertionFailedError: expected: &lt;1&gt; but was: &lt;2&gt;" type="org.opentest4j.AssertionFailedError">org.opentest4j.AssertionFailedError: expected: &lt;1&gt; but was: &lt;2&gt;
            at com.acme.FooTest.breaks(FooTest.java:12)</failure>
          </testcase>
          <system-out><![CDATA[]]></system-out>
          <system-err><![CDATA[]]></system-err>
        </testsuite>
        """;

    private const string Pytest =
        """
        <?xml version="1.0" encoding="utf-8"?><testsuites><testsuite name="pytest" errors="0" failures="1" skipped="1" tests="3" time="0.1" timestamp="2026-12-02T10:00:00" hostname="h"><testcase classname="tests.test_calc" name="test_add" time="0.001" /><testcase classname="tests.test_calc" name="test_sub" time="0.002"><failure message="assert 1 == 2">def test_sub():
        &gt;       assert 1 == 2
        E       assert 1 == 2</failure></testcase><testcase classname="tests.test_calc" name="test_skip" time="0.000"><skipped type="pytest.skip" message="sin red">tests/test_calc.py:9: sin red</skipped></testcase></testsuite></testsuites>
        """;

    private const string Vitest =
        """
        <?xml version="1.0" encoding="UTF-8" ?>
        <testsuites name="vitest tests" tests="2" failures="1" errors="0" time="0.5">
            <testsuite name="src/sum.test.ts" timestamp="2026-12-02T10:00:00.000Z" hostname="h" tests="2" failures="1" errors="0" skipped="0" time="0.01">
                <testcase classname="src/sum.test.ts" name="sum &gt; adds" time="0.001">
                </testcase>
                <testcase classname="src/sum.test.ts" name="sum &gt; fails" time="0.002">
                    <failure message="expected 3 to be 4 // Object.is equality" type="AssertionError">
        AssertionError: expected 3 to be 4 // Object.is equality
         ❯ src/sum.test.ts:8:22
                    </failure>
                </testcase>
            </testsuite>
        </testsuites>
        """;

    private const string NodeTest =
        """
        <?xml version="1.0" encoding="utf-8"?>
        <testsuites>
          <testsuite name="grupo" time="0.2" disabled="0" errors="0" tests="1" failures="0" skipped="0" hostname="h">
            <testcase name="dentro" time="0.1" classname="test"/>
          </testsuite>
          <testcase name="fuera" time="0.1" classname="test"/>
          <testcase name="pendiente" time="0" classname="test"><skipped type="todo" message="TODO"/></testcase>
        </testsuites>
        """;

    private const string Jest =
        """
        {"numTotalTests":4,"success":false,"testResults":[
          {"name":"/workspace/src/sum.test.js","status":"failed","message":"","assertionResults":[
            {"ancestorTitles":["sum"],"fullName":"sum adds","title":"adds","status":"passed","duration":3,"failureMessages":[]},
            {"ancestorTitles":["sum"],"fullName":"sum fails","title":"fails","status":"failed","duration":2,"failureMessages":["Error: expect(received).toBe(expected)\n    at Object.<anonymous> (sum.test.js:7:20)"]},
            {"ancestorTitles":["sum"],"title":"later","status":"pending","failureMessages":[]},
            {"ancestorTitles":["sum","nested"],"title":"todo one","status":"todo","failureMessages":[]}
          ]},
          {"name":"/workspace/src/broken.test.js","status":"failed","message":"SyntaxError: Unexpected token (3:4)","assertionResults":[]}
        ]}
        """;

    public static TheoryData<string, string, int, int, int, string, string> JUnitSamples => new()
    {
        { "surefire", Surefire, 1, 1, 1, "com.acme.CalcTest.adds", "com.acme.CalcTest.divides" },
        { "gradle", Gradle, 1, 1, 0, "com.acme.FooTest.works()", "com.acme.FooTest.breaks()" },
        { "pytest", Pytest, 1, 1, 1, "tests.test_calc.test_add", "tests.test_calc.test_sub" },
        { "vitest", Vitest, 1, 1, 0, "src/sum.test.ts.sum > adds", "src/sum.test.ts.sum > fails" },
    };

    [Theory]
    [MemberData(nameof(JUnitSamples))]
    public void JUnit_reader_handles_surefire_gradle_pytest_and_vitest(string variant, string xml, int passed, int failed, int skipped, string passing, string failing)
    {
        var parsed = JUnitParser.Parse(xml);
        Assert.Equal(passed + failed + skipped, parsed.TotalTests);
        Assert.Equal(passed, parsed.PassedTests);
        Assert.Equal(failed, parsed.FailedTests);
        Assert.Equal(skipped, parsed.SkippedTests);
        Assert.Contains(parsed.Results, r => r.Name == passing && r.Outcome == "Passed");
        var failure = Assert.Single(parsed.Results, r => r.Name == failing);
        Assert.Equal("Failed", failure.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(failure.ErrorMessage), variant);
        Assert.Equal(TestResultFormat.Junit, ProjectTestRunner.Sniff(xml));
    }

    [Fact]
    public void JUnit_reader_handles_nested_suites_and_top_level_cases_of_node_test()
    {
        var parsed = JUnitParser.Parse(NodeTest);
        Assert.Equal(["test.dentro", "test.fuera", "test.pendiente"], parsed.Results.Select(r => r.Name));
        Assert.Equal(2, parsed.PassedTests);
        Assert.Equal(1, parsed.SkippedTests);
    }

    [Fact]
    public void Jest_reader_uses_fullName_or_titles_and_turns_a_file_that_did_not_run_into_a_failure()
    {
        var parsed = JestJsonParser.Parse(Jest);
        Assert.Equal(
            ["src/sum.test.js > sum adds", "src/sum.test.js > sum fails", "src/sum.test.js > sum later", "src/sum.test.js > sum nested todo one", "src/broken.test.js"],
            parsed.Results.Select(r => r.Name));
        Assert.Equal(1, parsed.PassedTests);
        Assert.Equal(2, parsed.FailedTests);
        Assert.Equal(2, parsed.SkippedTests);
        Assert.StartsWith("Error: expect(received)", parsed.Results[1].ErrorMessage, StringComparison.Ordinal);
        Assert.StartsWith("SyntaxError", parsed.Results[4].ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(TestResultFormat.JestJson, ProjectTestRunner.Sniff(Jest));
    }

    [Theory]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE testsuite [<!ENTITY xxe SYSTEM "file:///etc/passwd">]><testsuite><testcase name="&xxe;"/></testsuite>""")]
    [InlineData("""<?xml version="1.0"?><!DOCTYPE lolz [<!ENTITY lol "lol"><!ENTITY lol2 "&lol;&lol;&lol;">]><testsuite><testcase name="&lol2;"/></testsuite>""")]
    [InlineData("<testsuite><testcase name=\"x\"")]
    [InlineData("<TestRun><Results/></TestRun>")]
    public void Hostile_or_invalid_junit_is_a_controlled_error_and_nothing_is_resolved(string xml)
    {
        var ex = Assert.Throws<FormatException>(() => JUnitParser.Parse(xml));
        Assert.DoesNotContain("root:", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Readers_reject_reports_over_the_size_limit()
    {
        var huge = "<testsuite>" + new string(' ', SafeXml.MaxDocumentBytes) + "</testsuite>";
        Assert.Throws<FormatException>(() => JUnitParser.Parse(huge));
        Assert.Throws<FormatException>(() => JestJsonParser.Parse("{" + new string(' ', SafeXml.MaxDocumentBytes) + "}"));
        Assert.Throws<FormatException>(() => TrxParser.Parse("<!DOCTYPE x [<!ENTITY a \"b\">]><TestRun/>"));
    }

    // --- Línea base y criterio ----------------------------------------------------------------

    private static ParsedTestRun Run(params (string Name, string Outcome)[] cases) =>
        TestOutcomes.FromResults([.. cases.Select(c => new TestCaseResult(c.Name, c.Outcome, c.Outcome == "Failed" ? "boom" : null))], TimeSpan.FromSeconds(1));

    [Fact]
    public void Baseline_keeps_each_outcome_and_preexisting_failures_do_not_block()
    {
        var baseline = TestOutcomes.ToBaseline(Run(("A", "Failed"), ("C", "Passed"), ("S", "Skipped"), ("F", "Failed")));
        Assert.Equal(BaselineTestOutcome.Failed, baseline.Outcomes["A"]);
        Assert.Equal(BaselineTestOutcome.Passed, baseline.Outcomes["C"]);
        Assert.Equal(BaselineTestOutcome.Skipped, baseline.Outcomes["S"]);

        // A ya fallaba y sigue fallando; B es nuevo y pasa; F fallaba y ahora pasa.
        var report = TestOutcomes.ToReport(Run(("A", "Failed"), ("B", "Passed"), ("C", "Passed"), ("F", "Passed")), baseline);
        Assert.True(report.Passed);
        Assert.Equal(0, report.FailedTests);
        Assert.Equal("A", Assert.Single(report.PreexistingFailures).Name);
        Assert.Equal(["B"], report.NewTests);
        Assert.Equal(["F"], report.FixedTests);

        // Regresión: C pasaba y ahora falla.
        var regression = TestOutcomes.ToReport(Run(("A", "Failed"), ("B", "Passed"), ("C", "Failed")), baseline);
        Assert.False(regression.Passed);
        Assert.Equal("C", Assert.Single(regression.FailedTestCases).Name);
        Assert.Equal(1, regression.FailedTests);

        // Un test nuevo que falla también bloquea.
        Assert.False(TestOutcomes.ToReport(Run(("B", "Passed"), ("N", "Failed")), baseline).Passed);

        // Un fallo de crash solo se añade si no hay ningún fallo, ni previo.
        Assert.Same(report, TestOutcomes.WithCrashFailure(report, 1, "npm test", "salida"));
        Assert.Equal(1, TestOutcomes.WithCrashFailure(TestOutcomes.ToReport(Run(("B", "Passed")), baseline), 1, "npm test", "crash").FailedTests);
    }

    [Fact]
    public void A_baseline_with_names_only_keeps_the_original_criterion()
    {
        var baseline = new TestBaseline(new HashSet<string>(["A"], StringComparer.Ordinal));
        var report = TestOutcomes.ToReport(Run(("A", "Failed"), ("B", "Passed")), baseline);
        Assert.False(report.Passed);
        Assert.Empty(report.PreexistingFailures);
    }

    [Fact]
    public void Uncounted_report_passes_on_exit_code_zero_without_new_tests()
    {
        var ok = new TestReport(true, 0, 0, 0, 0, [], [], TimeSpan.Zero) { TestsCounted = false };
        Assert.True(ok.Passed);
        Assert.False((ok with { FailedTests = 1 }).Passed);
        Assert.False(new TestReport(true, 0, 0, 0, 0, [], [], TimeSpan.Zero).Passed);
    }

    [Fact]
    public void Uncounted_tests_are_weak_evidence_for_the_merge_policy()
    {
        var input = new PolicyInput(["src/a.js"], 2, EffectiveConfig.DefaultProtectedPaths, [VerdictDecision.Approved], 1);
        Assert.Equal(RiskClass.Minor, MergePolicy.Classify(input).RiskClass);
        var weak = MergePolicy.Classify(input with { TestsUncounted = true });
        Assert.Equal(RiskClass.NeedsAttention, weak.RiskClass);
        Assert.Contains(weak.Reasons, r => r.Contains("No se pudieron contar las pruebas", StringComparison.Ordinal));
    }

    // --- Configuración ------------------------------------------------------------------------

    [Fact]
    public void Project_section_is_validated_and_frozen_in_the_effective_config()
    {
        var valid = RepoConfigValidator.Validate(
            """
            version: 1
            project:
              profile: node
              workdir: ./apps/web/
              install: npm ci
              build: npm run build --if-present
              test: npx vitest run --reporter=junit --outputFile=$CODENETIX_RESULTS/vitest.xml
              test_results: $CODENETIX_RESULTS/*.xml
              test_format: junit
              timeout_minutes: 10
            """);
        Assert.True(valid.IsValid, valid.Error);
        var config = EffectiveConfigCalculator.Calculate(new CodeNetix.Pipeline.InstanceLimits(), valid.Config);
        Assert.Equal(
            new ProjectSettings(ProjectProfileKind.Node, "apps/web", "npm ci", "npm run build --if-present",
                "npx vitest run --reporter=junit --outputFile=$CODENETIX_RESULTS/vitest.xml", "$CODENETIX_RESULTS/*.xml", TestResultFormat.Junit, 10),
            config.Project);
        Assert.Null(EffectiveConfigCalculator.Calculate(new CodeNetix.Pipeline.InstanceLimits(), RepoConfigValidator.Validate("version: 1\n").Config).Project);
    }

    [Theory]
    [InlineData("project:\n  workdir: ../otro\n", "$.project.workdir: debe ser una ruta relativa dentro del repositorio, sin '..'")]
    [InlineData("project:\n  workdir: apps/../../x\n", "$.project.workdir: debe ser una ruta relativa dentro del repositorio, sin '..'")]
    [InlineData("project:\n  workdir: /etc\n", "$.project.workdir: debe ser una ruta relativa dentro del repositorio, sin '..'")]
    [InlineData("project:\n  profile: custom\n", "$.project: falta la clave obligatoria 'test'")]
    [InlineData("project:\n  profile: ruby\n", "$.project.profile: valor no admitido (se admite dotnet, node, python, java o custom)")]
    [InlineData("project:\n  test_format: tap\n", "$.project.test_format: valor no admitido (se admite junit, trx o jest-json)")]
    [InlineData("project:\n  timeout_minutes: 31\n", "$.project.timeout_minutes: fuera de rango: debe ser un entero entre 1 y 30")]
    [InlineData("project:\n  hosts: [evil.example.com]\n", "$.project.hosts: clave no admitida")]
    public void Invalid_project_sections_fail_with_a_clear_message(string section, string expected)
    {
        var result = RepoConfigValidator.Validate("version: 1\n" + section);
        Assert.False(result.IsValid);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
    }

    // --- Salida de red por perfil -------------------------------------------------------------

    [Fact]
    public void Connect_proxy_allowlist_depends_on_the_profile_plus_operator_extra_hosts()
    {
        var settings = new SandboxOptions { ExtraAllowedHosts = ["npm.corp.local:443"] };
        Assert.True(NuGetConnectProxy.IsAllowedForProfile("api.nuget.org:443", null, settings));
        Assert.True(NuGetConnectProxy.IsAllowedForProfile("api.nuget.org:443", ProjectProfileKind.Dotnet, settings));
        Assert.False(NuGetConnectProxy.IsAllowedForProfile("registry.npmjs.org:443", ProjectProfileKind.Dotnet, settings));
        Assert.False(NuGetConnectProxy.IsAllowedForProfile("api.nuget.org:443", ProjectProfileKind.Node, settings));
        foreach (var host in SandboxOptions.NodeRegistryHosts)
        {
            Assert.True(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Node, settings));
        }

        Assert.True(NuGetConnectProxy.IsAllowedForProfile("npm.corp.local:443", ProjectProfileKind.Node, settings));
        Assert.True(NuGetConnectProxy.IsAllowedForProfile("npm.corp.local:443", ProjectProfileKind.Dotnet, settings));
        // Historia 9.3: PyPI se abre para python (y solo para python).
        Assert.True(NuGetConnectProxy.IsAllowedForProfile("pypi.org:443", ProjectProfileKind.Python, settings));
        Assert.False(NuGetConnectProxy.IsAllowedForProfile("pypi.org:443", ProjectProfileKind.Node, settings));

        var registry = new SandboxGatewayRegistry();
        var runId = Guid.NewGuid();
        registry.Register(runId);
        Assert.Null(registry.GetProjectProfile(runId));
        registry.SetProjectProfile(runId, ProjectProfileKind.Node);
        Assert.Equal(ProjectProfileKind.Node, registry.GetProjectProfile(runId));
        registry.Revoke(runId);
        Assert.Null(registry.GetProjectProfile(runId));
    }

    [Fact]
    public void Container_environment_makes_npm_corepack_and_yarn_use_the_proxy()
    {
        var body = SandboxManager.BuildContainerBody("img", "vol", new Dictionary<string, string>(), new SandboxOptions());
        var env = body["Env"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains("NODE_USE_ENV_PROXY=1", env);
        Assert.Contains("NPM_CONFIG_HTTPS_PROXY=http://gateway:8081", env);
        Assert.Contains("YARN_HTTPS_PROXY=http://gateway:8081", env);
        Assert.Contains("COREPACK_ENABLE_DOWNLOAD_PROMPT=0", env);
    }

    // --- Ejecutor con perfiles sobre un Sandbox falso -----------------------------------------

    [Fact]
    public async Task Runner_resolves_inside_the_sandbox_and_sets_the_egress_profile()
    {
        var registry = new SandboxGatewayRegistry();
        var session = new FakeSandboxSession(Guid.NewGuid());
        registry.Register(session.RunId);
        session.ExecHandler = cmd => cmd switch
        {
            { Executable: "sh" } when cmd.Arguments[1].StartsWith("for t", StringComparison.Ordinal) => Ok("node\nnpm\nnpx\ncorepack\ndotnet\n"),
            { Executable: "sh" } when cmd.Arguments[1].StartsWith("cd -P", StringComparison.Ordinal) => Ok("package.json\npnpm-lock.yaml\nsrc\n"),
            { Executable: "head" } => Ok("""{"devDependencies":{"vitest":"3"}}"""),
            _ => Ok(string.Empty),
        };

        var runner = new ProjectTestRunner(registry);
        var resolution = await runner.ResolveProfileAsync(session, null, Ct);

        Assert.Equal("corepack pnpm install --frozen-lockfile", resolution!.Profile!.Install);
        Assert.Equal(ProjectProfileKind.Node, registry.GetProjectProfile(session.RunId));
        Assert.All(session.Commands, c => Assert.DoesNotContain(c.Executable, new[] { "npm", "corepack", "pnpm" }));
    }

    [Fact]
    public async Task Runner_executes_commands_with_sh_in_workdir_reads_junit_and_compares_with_the_baseline()
    {
        var profile = new ProjectProfile(ProjectProfileKind.Node, ProjectProfileOrigin.Config, "apps/web", "npm ci", null,
            "npm test", "$CODENETIX_RESULTS/*.xml", null, 5);
        var xmlBefore = "<testsuite><testcase classname=\"s\" name=\"old\"/><testcase classname=\"s\" name=\"broken\"><failure message=\"x\"/></testcase></testsuite>";
        var xmlAfter = "<testsuite><testcase classname=\"s\" name=\"old\"/><testcase classname=\"s\" name=\"broken\"><failure message=\"x\"/></testcase><testcase classname=\"s\" name=\"new\"/></testsuite>";
        var current = xmlBefore;
        var session = new FakeSandboxSession(Guid.NewGuid());
        session.ExecHandler = cmd =>
        {
            if (cmd.Executable == "sh" && cmd.Arguments[1].StartsWith("[ -d", StringComparison.Ordinal))
            {
                return Ok($"{Encoding.UTF8.GetByteCount(current)}\t{cmd.Arguments[3]}/junit.xml\n{10}\t{cmd.Arguments[3]}/other.txt\n");
            }

            if (cmd.Executable == "sh" && cmd.Arguments[1].StartsWith("tail -c", StringComparison.Ordinal))
            {
                var offset = int.Parse(cmd.Arguments[4], System.Globalization.CultureInfo.InvariantCulture) - 1;
                var bytes = Encoding.UTF8.GetBytes(current);
                return Ok(Convert.ToBase64String(bytes.AsSpan(Math.Min(offset, bytes.Length))));
            }

            return cmd.Arguments.Length > 1 && cmd.Arguments[1] == "npm test" ? new SandboxExecResult(1, "1 failing", string.Empty, false, false) : Ok(string.Empty);
        };

        var runner = new ProjectTestRunner();
        var baseline = await runner.CaptureBaselineAsync(session, profile, Ct);
        Assert.True(baseline.WasFailing("s.broken"));

        current = xmlAfter;
        var report = await runner.RunAsync(session, profile, baseline, Ct);
        Assert.True(report.Passed, report.BuildOutput);
        Assert.Equal(["s.new"], report.NewTests);
        Assert.Equal("s.broken", Assert.Single(report.PreexistingFailures).Name);

        var steps = session.Commands.Where(c => c.Arguments.Length == 2 && c.Arguments[1] is "npm ci" or "npm test").ToList();
        Assert.All(steps, c =>
        {
            Assert.Equal("sh", c.Executable);
            Assert.Equal("-c", c.Arguments[0]);
            Assert.Equal("/workspace/apps/web", c.WorkingDirectory);
            Assert.Equal(TimeSpan.FromMinutes(5), c.Timeout);
            Assert.StartsWith("/tmp/codenetix-results-", c.Environment["CODENETIX_RESULTS"], StringComparison.Ordinal);
        });
        Assert.Equal(4, steps.Count);
    }

    [Fact]
    public async Task Runner_without_report_decides_by_exit_code_and_install_failure_is_a_build_failure()
    {
        var profile = new ProjectProfile(ProjectProfileKind.Custom, ProjectProfileOrigin.Config, ".", null, null, "make test", null, null);
        var exit = 0;
        var session = new FakeSandboxSession(Guid.NewGuid())
        {
            ExecHandler = cmd => cmd.Arguments.Length > 1 && cmd.Arguments[1] == "make test"
                ? new SandboxExecResult(exit, "salida de make", string.Empty, false, false)
                : Ok(string.Empty),
        };

        var runner = new ProjectTestRunner();
        var ok = await runner.RunAsync(session, profile, TestBaseline.Empty, Ct);
        Assert.True(ok.Passed);
        Assert.False(ok.TestsCounted);

        exit = 2;
        var failed = await runner.RunAsync(session, profile, TestBaseline.Empty, Ct);
        Assert.False(failed.Passed);
        Assert.Contains("salida de make", Assert.Single(failed.FailedTestCases).ErrorMessage, StringComparison.Ordinal);

        var installFails = new FakeSandboxSession(Guid.NewGuid())
        {
            ExecHandler = cmd => cmd.Arguments.Length > 1 && cmd.Arguments[1] == "npm ci"
                ? new SandboxExecResult(1, string.Empty, "npm ERR! lockfile", false, false)
                : Ok(string.Empty),
        };
        var node = profile with { Kind = ProjectProfileKind.Node, Install = "npm ci" };
        var build = await runner.RunAsync(installFails, node, TestBaseline.Empty, Ct);
        Assert.False(build.BuildSucceeded);
        Assert.Contains("npm ERR! lockfile", build.BuildOutput, StringComparison.Ordinal);
        Assert.Contains("la instalación", build.BuildOutput, StringComparison.Ordinal);

        var baseline = await runner.CaptureBaselineAsync(installFails, node, Ct);
        Assert.NotNull(baseline.UnavailableReason);

        var timeout = new FakeSandboxSession(Guid.NewGuid())
        {
            ExecHandler = cmd => cmd.Arguments.Length > 1 && cmd.Arguments[1] == "make test"
                ? new SandboxExecResult(124, string.Empty, string.Empty, TimedOut: true, Truncated: false)
                : Ok(string.Empty),
        };
        await Assert.ThrowsAsync<SandboxUnavailableException>(() => runner.RunAsync(timeout, profile, TestBaseline.Empty, Ct));
    }

    [Fact]
    public async Task Runner_with_the_default_dotnet_profile_runs_the_original_commands()
    {
        var session = new FakeSandboxSession(Guid.NewGuid());
        var runner = new ProjectTestRunner();
        await runner.RunAsync(session, ProjectProfileResolver.DotnetDefault(ProjectProfileOrigin.Detected), TestBaseline.Empty, Ct);
        Assert.Equal("dotnet", session.Commands[0].Executable);
        Assert.Equal(["build", "--nologo", "-v", "minimal", "-p:UseArtifactsOutput=true", $"-p:ArtifactsPath={DotnetTestRunner.ArtifactsPath}"], session.Commands[0].Arguments);
        Assert.DoesNotContain(session.Commands, c => c.Executable == "sh");
    }

    [Fact]
    public void Result_glob_supports_results_variable_workdir_and_double_star()
    {
        var results = ResultGlob.Create("$CODENETIX_RESULTS/*.xml", "/workspace", "/tmp/r");
        Assert.Equal("/tmp/r", results.BaseDirectory);
        Assert.True(results.IsMatch("/tmp/r/a.xml"));
        Assert.False(results.IsMatch("/tmp/r/sub/a.xml"));

        var surefire = ResultGlob.Create("**/target/surefire-reports/*.xml", "/workspace/svc", "/tmp/r");
        Assert.Equal("/workspace/svc", surefire.BaseDirectory);
        Assert.True(surefire.IsMatch("/workspace/svc/target/surefire-reports/TEST-a.xml"));
        Assert.True(surefire.IsMatch("/workspace/svc/mod/target/surefire-reports/TEST-a.xml"));
        Assert.False(surefire.IsMatch("/workspace/svc/target/other/TEST-a.xml"));

        Assert.Throws<FormatException>(() => ResultGlob.Create("../../etc/*.xml", "/workspace", "/tmp/r"));
    }

    // --- Orquestador de extremo a extremo --------------------------------------------------------

    [Fact]
    public async Task Orchestrator_emits_ProjectProfileResolved_passes_the_profile_and_reports_preexisting_failures_in_the_pr()
    {
        using var repos = new LocalGitRepos();
        repos.Create("acme", "webapp", new Dictionary<string, string>
        {
            ["codenetix.yml"] = "version: 1\nproject:\n  workdir: apps/web\n  test: make test\n",
            ["apps/web/package.json"] = "{}",
        });

        var settings = new Dictionary<string, string?>(CodeNetixFactory.CompleteSettings) { [CodeNetixFactory.CloneBaseUrlKey] = repos.BaseUrl };
        await using var factory = new CodeNetixFactory(_data, _webRoot, settings);
        var profile = new ProjectProfile(ProjectProfileKind.Node, ProjectProfileOrigin.Config, "apps/web", "npm ci", null,
            "npx vitest run", "$CODENETIX_RESULTS/*.xml", TestResultFormat.Junit);
        factory.TestRunner.ProfileResolution = ProjectProfileResolution.Resolved(profile);
        factory.TestRunner.DefaultReport = new TestReport(true, 3, 2, 0, 0, ["s.new"], [], TimeSpan.FromSeconds(1))
        {
            PreexistingFailures = [new TestCaseResult("s.already_broken", "Failed", "boom")],
        };
        factory.Sandbox.OnSessionCreated = session => session.ExportWorkspaceHandler = (dest, ct) =>
            WriteTarAsync(dest, [("workspace/codenetix.yml", "version: 1\nproject:\n  workdir: apps/web\n  test: make test\n"), ("workspace/apps/web/package.json", "{ }")], ct);

        using var client = factory.CreateAuthorizedClient();
        var run = await RunToTerminalAsync(client, "https://github.com/acme/webapp/issues/3");

        Assert.Equal("PullRequestCreated", run.GetProperty("state").GetString());
        Assert.Equal(new ProjectSettings(Workdir: "apps/web", Test: "make test"), factory.TestRunner.ReceivedSettings);
        Assert.All(factory.TestRunner.ProfilesUsed, p => Assert.Equal(profile, p));
        Assert.NotEmpty(factory.TestRunner.ProfilesUsed);

        var types = run.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
        Assert.True(types.IndexOf("ProjectProfileResolved") > types.IndexOf("SandboxCreated"));
        Assert.True(types.IndexOf("ProjectProfileResolved") < types.IndexOf("SpecGenerated"));
        var resolved = run.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("type").GetString() == "ProjectProfileResolved");
        Assert.Equal("node", resolved.GetProperty("profile").GetString());
        Assert.Equal("config", resolved.GetProperty("origin").GetString());
        Assert.Equal("npx vitest run", resolved.GetProperty("test").GetString());
        Assert.True(resolved.GetProperty("testsCounted").GetBoolean());

        var pr = Assert.Single(factory.GitHub!.PullRequestsOn("acme", "webapp"));
        Assert.Contains("- Perfil: `node` (configurado en codenetix.yml) en `apps/web`", pr.Body, StringComparison.Ordinal);
        Assert.Contains("- Comando de pruebas: `npx vitest run`", pr.Body, StringComparison.Ordinal);
        Assert.Contains("Fallos previos que no bloquean (ya fallaban antes del cambio): 1", pr.Body, StringComparison.Ordinal);
        Assert.Contains("`s.already_broken`", pr.Body, StringComparison.Ordinal);

        // El Programador recibe el perfil y la instrucción de usar el framework del repositorio.
        var prompt = CoderPromptOf(profile);
        Assert.Contains("test: npx vitest run", prompt, StringComparison.Ordinal);
        Assert.Contains("Write the new tests with the test framework the repository already uses", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Orchestrator_fails_before_any_agent_when_the_project_cannot_be_tested()
    {
        await using var factory = new CodeNetixFactory(_data, _webRoot, new Dictionary<string, string?>(CodeNetixFactory.CompleteSettings));
        factory.TestRunner.ProfileResolution = ProjectProfileResolution.ConfigurationError(ProjectProfileResolver.NoTestMessage);
        using var client = factory.CreateAuthorizedClient();
        var run = await RunToTerminalAsync(client, "https://github.com/O/R/issues/42");

        Assert.Equal("Failed", run.GetProperty("state").GetString());
        Assert.Equal("InvalidRepoConfig", run.GetProperty("failureReason").GetString());
        Assert.Equal(ProjectProfileResolver.NoTestMessage, run.GetProperty("failureDetail").GetString());
        Assert.Empty(factory.ChatClient.Calls);
        Assert.Equal(0, factory.TestRunner.BaselineCalls);

        await using var python = new CodeNetixFactory(Path.Combine(_root, "data2"), _webRoot, new Dictionary<string, string?>(CodeNetixFactory.CompleteSettings));
        python.TestRunner.ProfileResolution = ProjectProfileResolution.Unsupported("Este proyecto es Python y la imagen del Sandbox aún no trae sus herramientas (python3)");
        using var pythonClient = python.CreateAuthorizedClient();
        var pythonRun = await RunToTerminalAsync(pythonClient, "https://github.com/O/R/issues/42");
        Assert.Equal("StageError", pythonRun.GetProperty("failureReason").GetString());
        Assert.Contains("la imagen del Sandbox aún no trae", pythonRun.GetProperty("failureDetail").GetString(), StringComparison.Ordinal);
        Assert.Empty(python.ChatClient.Calls);
    }

    [Fact]
    public void Pr_body_says_tests_could_not_be_counted()
    {
        var spec = new Spec("p", "c", "ch", ["a"], []);
        var report = new TestReport(true, 0, 0, 0, 0, [], [], TimeSpan.Zero) { TestsCounted = false };
        var profile = new ProjectProfile(ProjectProfileKind.Custom, ProjectProfileOrigin.Config, ".", null, null, "make test", null, null);
        var body = PullRequestBodyBuilder.BuildBody(Guid.NewGuid(), Guid.NewGuid(), "o", "r", 1, spec, [], report, new PassThroughRedactor(), profile: profile);
        Assert.Contains("**No se pudieron contar las pruebas:**", body, StringComparison.Ordinal);
        Assert.Contains("- Perfil: `custom` (configurado en codenetix.yml)", body, StringComparison.Ordinal);
        Assert.DoesNotContain("- Tests: 0 totales", body, StringComparison.Ordinal);
    }

    // --- Utilidades ---------------------------------------------------------------------------

    private static string CoderPromptOf(ProjectProfile profile) =>
        CodeNetix.Agents.Features.ImplementSpec.CoderPrompt.Build(new CodingInput(
            Guid.NewGuid(), 1, UntrustedText.From("t"), UntrustedText.From("b"), new Spec("p", "c", "ch", ["a"], []),
            new EffectiveConfig([], [], 1, 1, null, null, ConfigSource.Defaults), new FakeSandboxSession(Guid.NewGuid()), null, profile));

    private static SandboxExecResult Ok(string stdout) => new(0, stdout, string.Empty, TimedOut: false, Truncated: false);

    private static async Task<JsonElement> RunToTerminalAsync(HttpClient client, string issueUrl)
    {
        using var response = await client.PostAsJsonAsync("/api/events/manual", new { url = issueUrl, requestId = Guid.NewGuid().ToString("N") }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var eventId = created.RootElement.GetProperty("eventId").GetGuid();

        var stopAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        Guid? runId = null;
        while (DateTimeOffset.UtcNow < stopAt && runId is null)
        {
            using var evRes = await client.GetAsync($"/api/events/{eventId}", Ct);
            using var evDoc = JsonDocument.Parse(await evRes.Content.ReadAsStringAsync(Ct));
            if (evDoc.RootElement.TryGetProperty("runId", out var r) && r.ValueKind == JsonValueKind.String)
            {
                runId = r.GetGuid();
            }
            else
            {
                await Task.Delay(25, Ct);
            }
        }

        Assert.NotNull(runId);
        while (DateTimeOffset.UtcNow < stopAt)
        {
            using var runRes = await client.GetAsync($"/api/runs/{runId}", Ct);
            using var runDoc = JsonDocument.Parse(await runRes.Content.ReadAsStringAsync(Ct));
            var root = runDoc.RootElement;
            var types = root.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
            if (root.GetProperty("state").GetString() is "Failed" or "PullRequestCreated" or "Cancelled"
                && (!types.Contains("SandboxCreated") || types.Contains("SandboxReleased")))
            {
                return root.Clone();
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException($"La Ejecución {runId} no alcanzó estado terminal.");
    }

    private static async Task WriteTarAsync(Stream destination, IReadOnlyList<(string Path, string Content)> files, CancellationToken ct)
    {
        await using var writer = new TarWriter(destination, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var (path, content) in files)
        {
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) }, ct);
        }
    }

    private sealed class PassThroughRedactor : ISecretRedactor
    {
        public string Redact(string value) => value;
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
