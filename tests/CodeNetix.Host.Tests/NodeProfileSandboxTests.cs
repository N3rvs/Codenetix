using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.Sandbox;
using CodeNetix.Sandbox.Docker;
using CodeNetix.Sandbox.Gateway;
using CodeNetix.Sandbox.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 9.2 contra el Docker real y la imagen del Sandbox (se saltan si Docker o la imagen no están):
/// <list type="bullet">
/// <item>un repositorio Node mínimo con <c>node --test</c> y el reportero JUnit (sin descargar paquetes) se detecta, se
/// prueba con <see cref="ProjectTestRunner"/> y sus tests nuevos se cuentan;</item>
/// <item>con <c>CODENETIX_TEST_NETWORK=1</c> (necesita Internet), npm, pnpm y yarn (vía corepack) instalan paquetes a
/// través del proxy <c>CONNECT</c> real con el perfil <c>node</c>.</item>
/// </list>
/// </summary>
[Collection(nameof(SandboxGatewayRelayCollection))]
public sealed class NodeProfileSandboxTests(SandboxDockerFixture fixture) : IAsyncLifetime, IClassFixture<SandboxDockerFixture>
{
    private const string TestLabel = "codenetix.test";
    private const string Token = "ghp_testtoken0123456789abcdefghijklmn";
    private const string Owner = "node";

    private readonly string _marker = "node-" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-tests-" + Guid.NewGuid().ToString("N"));
    private readonly LocalGitRepos _repos = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DockerClient Docker => fixture.Docker;

    public ValueTask InitializeAsync()
    {
        if (fixture.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        return ValueTask.CompletedTask;
    }

    private static readonly Dictionary<string, string> NodeTestRepo = new()
    {
        ["package.json"] = """{ "name": "mini", "version": "1.0.0", "private": true, "scripts": { "test": "node --test" } }""",
        ["sum.js"] = "exports.sum = (a, b) => a + b;\n",
        ["test/sum.test.js"] =
            """
            const test = require('node:test');
            const assert = require('node:assert');
            const { sum } = require('../sum.js');
            test('suma dos números', () => assert.strictEqual(sum(1, 2), 3));
            test('ya fallaba antes', () => assert.strictEqual(sum(1, 1), 3));
            """,
    };

    [Fact]
    public async Task Node_repo_with_node_test_junit_reporter_runs_in_the_real_sandbox_and_counts_new_tests()
    {
        var gateway = new SandboxGatewayRegistry();
        var (manager, runId) = await PrepareRunAsync(NodeTestRepo, gateway);
        await using var session = await manager.CreateForRunAsync(runId, Ct);
        var runner = new ProjectTestRunner(gateway);

        // Sin configuración: package.json con un script de pruebas propio → node, sin informe (decide el código de salida).
        var detected = await runner.ResolveProfileAsync(session, null, Ct);
        Assert.NotNull(detected?.Profile);
        Assert.Equal(ProjectProfileKind.Node, detected.Profile.Kind);
        Assert.Equal("npm install", detected.Profile.Install);
        Assert.Equal("npm test", detected.Profile.Test);
        Assert.False(detected.Profile.TestsCounted);
        Assert.Equal(ProjectProfileKind.Node, gateway.GetProjectProfile(runId));

        // Con project.test y el reportero JUnit de node --test: sin instalar nada (sin red).
        var settings = new ProjectSettings(
            Profile: ProjectProfileKind.Node,
            Install: "true",
            Test: "node --test --test-reporter=junit --test-reporter-destination=\"$CODENETIX_RESULTS/node.xml\"",
            TestResults: "$CODENETIX_RESULTS/*.xml");
        var resolution = await runner.ResolveProfileAsync(session, settings, Ct);
        var profile = Assert.IsType<ProjectProfile>(resolution?.Profile);
        Assert.Equal(ProjectProfileOrigin.Config, profile.Origin);

        var baseline = await runner.CaptureBaselineAsync(session, profile, Ct);
        Assert.Equal(2, baseline.ExistingTests.Count);
        Assert.Contains(baseline.Outcomes, o => o.Value == BaselineTestOutcome.Failed);

        // El "Programador" añade un test nuevo; el que ya fallaba sigue fallando y no bloquea.
        var add = await session.ExecAsync(new SandboxCommand("sh", ["-c",
            "printf '%s\\n' \"const test = require('node:test'); const assert = require('node:assert'); const { sum } = require('../sum.js'); test('suma negativos', () => assert.strictEqual(sum(-1, -2), -3));\" > test/neg.test.js"]), Ct);
        Assert.Equal(0, add.ExitCode);

        var report = await runner.RunAsync(session, profile, baseline, Ct);
        Assert.True(report.BuildSucceeded, report.BuildOutput);
        Assert.True(report.TestsCounted);
        Assert.Equal(3, report.TotalTests);
        Assert.Equal(0, report.FailedTests);
        var preexisting = Assert.Single(report.PreexistingFailures);
        Assert.Contains("ya fallaba antes", preexisting.Name, StringComparison.Ordinal);
        var newTest = Assert.Single(report.NewTests);
        Assert.Contains("suma negativos", newTest, StringComparison.Ordinal);
        Assert.True(report.Passed);

        // Una regresión sí bloquea.
        var breakIt = await session.ExecAsync(new SandboxCommand("sh", ["-c", "echo 'exports.sum = (a, b) => a - b;' > sum.js"]), Ct);
        Assert.Equal(0, breakIt.ExitCode);
        var regression = await runner.RunAsync(session, profile, baseline, Ct);
        Assert.False(regression.Passed);
        Assert.Contains(regression.FailedTestCases, f => f.Name.Contains("suma dos números", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Node_modules_with_thousands_of_files_is_ignored_by_HasChanges_export_and_diff_and_stale_reports_are_not_read()
    {
        var repo = "r" + Guid.NewGuid().ToString("N")[..8];
        _repos.Create(Owner, repo, new Dictionary<string, string>
        {
            ["package.json"] = """{ "name": "big", "version": "1.0.0" }""",
            ["src/a.js"] = "module.exports = 1;\n",
        });
        var workspace = new RepositoryWorkspace(
            Options.Create(new GitHubOptions { Token = Token, CloneBaseUrl = _repos.BaseUrl, WorkspacesDirectory = Path.Combine(_root, "workspaces") }),
            NullLogger<RepositoryWorkspace>.Instance);
        var runId = Guid.CreateVersion7();
        var prepared = await workspace.PrepareAsync(runId, Owner, repo, Ct);
        var options = new SandboxOptions { Image = SandboxDockerFixture.Image, DockerEndpoint = SandboxDockerFixture.Endpoint };
        options.ExtraLabels[TestLabel] = _marker;
        var manager = new SandboxManager(Docker, workspace, Options.Create(options), NullLoggerFactory.Instance);
        await using var session = await manager.CreateForRunAsync(runId, Ct);

        // 60 000 archivos de dependencias (más que el límite de 50 000 entradas del tar) en dos node_modules.
        var install = await session.ExecAsync(
            new SandboxCommand("sh", ["-c", "mkdir -p node_modules/pkg src/node_modules/inner && cd node_modules/pkg && seq 1 50000 | xargs touch && cd /workspace/src/node_modules/inner && seq 1 10000 | xargs touch && ln -s ../pkg /workspace/node_modules/link"]) { Timeout = TimeSpan.FromMinutes(2) },
            Ct);
        Assert.Equal(0, install.ExitCode);
        Assert.False(await session.HasChangesAsync(Ct));

        var edit = await session.ExecAsync(new SandboxCommand("sh", ["-c", "echo 'module.exports = 2;' > src/a.js"]), Ct);
        Assert.Equal(0, edit.ExitCode);
        Assert.True(await session.HasChangesAsync(Ct));

        var tarPath = Path.Combine(_root, "export.tar");
        Directory.CreateDirectory(_root);
        await using (var tar = File.Create(tarPath))
        {
            await session.ExportWorkspaceAsync(tar, Ct);
        }

        var names = new List<string>();
        await using (var read = File.OpenRead(tarPath))
        await using (var reader = new System.Formats.Tar.TarReader(read))
        {
            while (await reader.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
            {
                names.Add(entry.Name);
            }
        }

        Assert.Contains("workspace/src/a.js", names);
        Assert.DoesNotContain(names, n => n.Contains("node_modules", StringComparison.Ordinal));
        Assert.True(names.Count < 20, string.Join(", ", names));

        await using (var diffTar = File.OpenRead(tarPath))
        {
            var diff = await workspace.ComputeDiffAsync(runId, diffTar, prepared.BaseSha, Ct);
            Assert.Equal(["src/a.js"], diff.ChangedFiles);
        }

        // M2: un informe que ya estaba antes de ejecutar las pruebas (de la línea base u otro intento) no se lee.
        var stale = await session.ExecAsync(new SandboxCommand("sh", ["-c",
            "mkdir -p reports && echo '<testsuite><testcase classname=\"s\" name=\"old\"><failure message=\"obsoleto\"/></testcase></testsuite>' > reports/old.xml"]), Ct);
        Assert.Equal(0, stale.ExitCode);
        var profile = new ProjectProfile(ProjectProfileKind.Custom, ProjectProfileOrigin.Config, ".", null, null,
            "echo '<testsuite><testcase classname=\"s\" name=\"new\"/></testsuite>' > reports/new.xml", "reports/*.xml", null);
        var report = await new ProjectTestRunner().RunAsync(session, profile, TestBaseline.Empty, Ct);
        Assert.True(report.Passed, report.BuildOutput);
        Assert.Equal(["s.new"], report.NewTests);
        Assert.Equal(1, report.TotalTests);
    }

    [Fact]
    public async Task Npm_pnpm_and_yarn_via_corepack_install_through_the_real_connect_proxy_with_the_node_profile()
    {
        if (Environment.GetEnvironmentVariable("CODENETIX_TEST_NETWORK") != "1")
        {
            Assert.Skip("Necesita Internet: define CODENETIX_TEST_NETWORK=1 para ejecutarla.");
        }

        var sink = new SecurityFireEventSink();
        var gateway = new SandboxGatewayRegistry();
        var proxyOptions = new StaticOptionsMonitor<SandboxOptions>(new SandboxOptions { ConnectProxyPort = 0 });
        await using var proxy = new NuGetConnectProxy(gateway, sink, proxyOptions, NullLogger<NuGetConnectProxy>.Instance);
        await proxy.StartAsync(Ct);
        try
        {
            var relay = await StartGatewayRelayIfNeededAsync(proxy.BoundPort, Ct);
            var (manager, runId) = await PrepareRunAsync(new Dictionary<string, string> { ["README.md"] = "x\n" }, gateway, relay, proxy.BoundPort);
            await using var session = await manager.CreateForRunAsync(runId, Ct);
            gateway.SetProjectProfile(runId, ProjectProfileKind.Node);

            const string Package = """{"name":"p","version":"1.0.0","private":true,"dependencies":{"is-number":"7.0.0"}}""";
            var steps = new (string Name, string Script)[]
            {
                ("npm", $"mkdir -p /tmp/n && cd /tmp/n && echo '{Package}' > package.json && npm install --no-audit --no-fund"),
                ("pnpm", $"mkdir -p /tmp/p && cd /tmp/p && echo '{Package}' > package.json && corepack pnpm@9.15.9 install"),
                ("yarn 1", $"mkdir -p /tmp/y1 && cd /tmp/y1 && echo '{Package}' > package.json && corepack yarn@1.22.22 install"),
                ("yarn 4", $"mkdir -p /tmp/y4 && cd /tmp/y4 && echo '{Package}' > package.json && touch yarn.lock && corepack yarn@4.9.1 install"),
            };

            var failures = new List<string>();
            foreach (var (name, script) in steps)
            {
                var result = await session.ExecAsync(new SandboxCommand("sh", ["-c", script]) { Timeout = TimeSpan.FromMinutes(3) }, Ct);
                if (result.ExitCode != 0)
                {
                    failures.Add($"{name} (código {result.ExitCode.ToString(CultureInfo.InvariantCulture)}):\n{result.StdOut}\n{result.StdErr}");
                }
            }

            var blocked = sink.Events.Select(e => e.Payload).OfType<EgressBlocked>().Select(b => b.Target).ToList();
            Assert.True(failures.Count == 0, string.Join("\n---\n", failures) + "\nBloqueados: " + string.Join(", ", blocked));

            // NuGet no está en la lista del perfil node.
            var nuget = await session.ExecAsync(new SandboxCommand("sh", ["-c", "node -e \"fetch('https://api.nuget.org/v3/index.json').then(()=>process.exit(0),()=>process.exit(7))\""]) { Timeout = TimeSpan.FromSeconds(60) }, Ct);
            Assert.NotEqual(0, nuget.ExitCode);
        }
        finally
        {
            await proxy.StopAsync(Ct);
        }
    }

    private async Task<(SandboxManager Manager, Guid RunId)> PrepareRunAsync(
        IReadOnlyDictionary<string, string> files,
        SandboxGatewayRegistry gateway,
        string? hostContainer = null,
        int connectProxyPort = SandboxOptions.DefaultConnectProxyPort)
    {
        var repo = "r" + Guid.NewGuid().ToString("N")[..8];
        _repos.Create(Owner, repo, files);
        var workspace = new RepositoryWorkspace(
            Options.Create(new GitHubOptions { Token = Token, CloneBaseUrl = _repos.BaseUrl, WorkspacesDirectory = Path.Combine(_root, "workspaces") }),
            NullLogger<RepositoryWorkspace>.Instance);
        var runId = Guid.CreateVersion7();
        await workspace.PrepareAsync(runId, Owner, repo, Ct);

        var options = new SandboxOptions
        {
            Image = SandboxDockerFixture.Image,
            DockerEndpoint = SandboxDockerFixture.Endpoint,
            HostContainer = hostContainer,
            ConnectProxyPort = connectProxyPort,
        };
        options.ExtraLabels[TestLabel] = _marker;
        return (new SandboxManager(Docker, workspace, Options.Create(options), NullLoggerFactory.Instance, gateway), runId);
    }

    private Task<string?> StartGatewayRelayIfNeededAsync(int targetPort, CancellationToken cancellationToken) =>
        SandboxGatewayRelay.StartIfNeededAsync(Docker, TestLabel, _marker, targetPort, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (fixture.Unavailable is null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                foreach (var id in await Docker.ListContainerIdsAsync($"{TestLabel}={_marker}", timeout.Token))
                {
                    await Docker.RemoveContainerAsync(id, timeout.Token);
                }

                foreach (var name in await Docker.ListVolumeNamesAsync($"{TestLabel}={_marker}", timeout.Token))
                {
                    await Docker.RemoveVolumeAsync(name, timeout.Token);
                }
            }
            catch (Exception ex) when (ex is DockerApiException or HttpRequestException or OperationCanceledException)
            {
                // Limpieza de mejor esfuerzo.
            }
        }

        _repos.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Limpieza de mejor esfuerzo.
        }
    }
}

/// <summary>
/// Pruebas que levantan un relevo con el alias <c>gateway</c> en la red del Sandbox: van en serie entre sí para que dos
/// relevos no compitan por el mismo alias.
/// </summary>
[CollectionDefinition(nameof(SandboxGatewayRelayCollection))]
public sealed class SandboxGatewayRelayCollection;

/// <summary>Como en <see cref="SandboxSecurityFireTests"/>: en Docker Desktop un contenedor relevo hace de <c>gateway</c>.</summary>
internal static class SandboxGatewayRelay
{
    public static async Task<string?> StartIfNeededAsync(DockerClient docker, string testLabel, string marker, int targetPort, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
        {
            return null;
        }

        var relayName = "codenetix-test-gw-" + marker;
        var portText = targetPort.ToString(CultureInfo.InvariantCulture);
        var script =
            $"const net=require('net'),fs=require('fs');" +
            $"net.createServer(c=>{{const u=net.connect({portText},'host.docker.internal');" +
            $"c.pipe(u);u.pipe(c);" +
            $"c.on('error',()=>u.destroy());u.on('error',()=>c.destroy());}})" +
            $".listen({portText},'0.0.0.0',()=>fs.writeFileSync('/tmp/relay-ready','1'));";

        var body = new JsonObject
        {
            ["Image"] = SandboxDockerFixture.Image,
            ["Cmd"] = new JsonArray("node", "-e", script),
            ["User"] = SandboxManager.SandboxUser,
            ["Labels"] = new JsonObject { [SandboxManager.ManagedLabel] = "true", [testLabel] = marker },
            ["HostConfig"] = new JsonObject
            {
                ["ExtraHosts"] = new JsonArray("host.docker.internal:host-gateway"),
                ["AutoRemove"] = false,
            },
        };

        var relayId = await docker.CreateContainerAsync(relayName, body, cancellationToken);
        await docker.StartContainerAsync(relayId, cancellationToken);
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            var execId = await docker.CreateExecAsync(
                relayId,
                new JsonObject
                {
                    ["AttachStdout"] = false,
                    ["AttachStderr"] = false,
                    ["Tty"] = false,
                    ["User"] = SandboxManager.SandboxUser,
                    ["Cmd"] = new JsonArray("test", "-f", "/tmp/relay-ready"),
                },
                cancellationToken);
            using (var response = await docker.StartExecAsync(execId, cancellationToken))
            {
                _ = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            }

            var (running, exitCode) = await docker.InspectExecAsync(execId, cancellationToken);
            if (!running && exitCode == 0)
            {
                return relayName;
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new TimeoutException("El contenedor relevo no estuvo listo en 10 s.");
    }
}
