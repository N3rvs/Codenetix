using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.Sandbox;
using CodeNetix.Sandbox.Docker;
using CodeNetix.Sandbox.Gateway;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Tests;

/// <summary>Decisión (auto/on/off, Docker Desktop o Linux) y forma del relevo del Gateway para Docker Desktop.</summary>
public sealed class GatewayRelayDecisionTests
{
    [Theory]
    [InlineData(GatewayRelayMode.Auto, true, false, true)]
    [InlineData(GatewayRelayMode.Auto, false, false, false)]
    [InlineData(GatewayRelayMode.On, false, false, true)]
    [InlineData(GatewayRelayMode.On, true, false, true)]
    [InlineData(GatewayRelayMode.Off, true, false, false)]
    [InlineData(GatewayRelayMode.Off, false, false, false)]

    // Un contenedor host (configurado o autodetectado) manda siempre.
    [InlineData(GatewayRelayMode.Auto, true, true, false)]
    [InlineData(GatewayRelayMode.On, true, true, false)]
    public void ShouldUse_follows_mode_docker_desktop_and_host_container(GatewayRelayMode mode, bool desktop, bool hostContainer, bool expected) =>
        Assert.Equal(expected, GatewayRelay.ShouldUse(mode, desktop, hostContainer));

    [Theory]
    [InlineData("Docker Desktop", "docker-desktop", false, true)]
    [InlineData("Docker Desktop (containerized)", null, false, true)]
    [InlineData("docker desktop", "x", false, true)]
    [InlineData("Ubuntu 24.04.1 LTS", "docker-desktop", false, true)]

    // Windows/macOS: el motor corre en una VM aunque no sea Docker Desktop (Rancher, Colima, Podman machine…).
    [InlineData("Ubuntu 24.04.1 LTS", "colima", true, true)]
    [InlineData(null, null, true, true)]

    // Linux nativo.
    [InlineData("Ubuntu 24.04.1 LTS", "myserver", false, false)]
    [InlineData("Debian GNU/Linux 12", null, false, false)]
    public void IsDockerDesktop_uses_info_and_the_host_platform(string? os, string? name, bool windowsOrMac, bool expected) =>
        Assert.Equal(expected, GatewayRelay.IsDockerDesktop(os, name, windowsOrMac));

    [Fact]
    public void Default_mode_is_auto_and_binds_from_text()
    {
        Assert.Equal(GatewayRelayMode.Auto, new SandboxOptions().GatewayRelay);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["GatewayRelay"] = "off" })
            .Build();
        var options = new SandboxOptions();
        configuration.Bind(options);
        Assert.Equal(GatewayRelayMode.Off, options.GatewayRelay);
    }

    [Fact]
    public void Body_forwards_only_both_ports_and_publishes_nothing_with_small_unprivileged_limits()
    {
        var settings = new SandboxOptions { LlmGatewayPort = 9090, ConnectProxyPort = 9091 };
        var body = GatewayRelay.BuildBody("codenetix-sandbox:latest", settings);
        var host = body["HostConfig"]!.AsObject();

        Assert.Equal("codenetix-sandbox:latest", body["Image"]!.GetValue<string>());
        Assert.Equal("1000:1000", body["User"]!.GetValue<string>());
        var cmd = body["Cmd"]!.AsArray();
        Assert.Equal("--max-old-space-size=96", cmd[1]!.GetValue<string>());
        var script = cmd[^1]!.GetValue<string>();
        Assert.Contains("const ports=[9090,9091]", script, StringComparison.Ordinal);
        Assert.Contains("host.docker.internal", script, StringComparison.Ordinal);
        Assert.Equal(1, script.Split("net.createServer").Length - 1);

        // Sin puertos publicados ni expuestos en el host.
        Assert.Empty(host["PortBindings"]!.AsObject());
        Assert.False(host["PublishAllPorts"]!.GetValue<bool>());
        Assert.Empty(body["ExposedPorts"]!.AsObject());

        // Bridge para alcanzar el host: la red interna se une después con el alias gateway.
        Assert.Equal("bridge", host["NetworkMode"]!.GetValue<string>());
        Assert.Equal("host.docker.internal:host-gateway", host["ExtraHosts"]!.AsArray().Single()!.GetValue<string>());
        Assert.Empty(host["Binds"]!.AsArray());
        Assert.Empty(host["Mounts"]!.AsArray());

        // Pequeño, sin privilegios y con la raíz de solo lectura.
        Assert.Equal(256L * 1024 * 1024, host["Memory"]!.GetValue<long>());
        Assert.Equal("unless-stopped", host["RestartPolicy"]!["Name"]!.GetValue<string>());
        Assert.Equal(host["Memory"]!.GetValue<long>(), host["MemorySwap"]!.GetValue<long>());
        Assert.Equal(64, host["PidsLimit"]!.GetValue<int>());
        Assert.False(host["Privileged"]!.GetValue<bool>());
        Assert.Equal("ALL", host["CapDrop"]!.AsArray().Single()!.GetValue<string>());
        Assert.Equal("no-new-privileges", host["SecurityOpt"]!.AsArray().Single()!.GetValue<string>());
        Assert.True(host["ReadonlyRootfs"]!.GetValue<bool>());

        var labels = body["Labels"]!.AsObject();
        Assert.Equal("true", labels[SandboxManager.ManagedLabel]!.GetValue<string>());
        Assert.Equal("gateway-relay", labels[GatewayRelay.RoleLabel]!.GetValue<string>());
        Assert.False(labels.ContainsKey(SandboxManager.RunLabel));
    }

    [Fact]
    public void Spec_changes_with_image_and_ports_but_not_otherwise()
    {
        static string Spec(string image, int llm, int proxy) =>
            GatewayRelay.BuildBody(image, new SandboxOptions { LlmGatewayPort = llm, ConnectProxyPort = proxy })["Labels"]![GatewayRelay.SpecLabel]!.GetValue<string>();

        var baseline = Spec("img:1", 8080, 8081);
        Assert.Equal(baseline, Spec("img:1", 8080, 8081));
        Assert.NotEqual(baseline, Spec("img:2", 8080, 8081));
        Assert.NotEqual(baseline, Spec("img:1", 8090, 8081));
        Assert.NotEqual(baseline, Spec("img:1", 8080, 8091));
    }

    [Theory]
    [InlineData(true, "abc", true)]
    [InlineData(true, "otra", false)]
    [InlineData(false, "abc", false)]
    public void IsReusable_needs_running_and_the_same_spec(bool running, string spec, bool expected)
    {
        using var inspect = JsonDocument.Parse("{\"State\":{\"Running\":" + (running ? "true" : "false") + "},\"Config\":{\"Labels\":{\"codenetix.relay.spec\":\"" + spec + "\"}}}");
        Assert.Equal(expected, GatewayRelay.IsReusable(inspect.RootElement, "abc"));
    }

    [Fact]
    public void Log_demux_strips_8_byte_headers_and_keeps_stdout_and_stderr_in_order()
    {
        var bytes = Frames((1, "hola\n"), (2, "error: ECONNREFUSED\n"), (1, "fin\n"));
        Assert.Equal("hola\nerror: ECONNREFUSED\nfin\n", DockerLogDemux.Demultiplex(bytes));
        Assert.Equal("error: ECONNREFUSED\nfin", DockerLogDemux.Tail(bytes, 2));
    }

    [Fact]
    public void Log_demux_handles_frames_split_mid_payload_empty_input_and_plain_text()
    {
        var whole = Frames((1, "completa\n"), (2, "cortada por la mitad\n"));
        Assert.StartsWith("completa\ncortada", DockerLogDemux.Demultiplex(whole.AsSpan(0, whole.Length - 13)), StringComparison.Ordinal);
        Assert.Equal(string.Empty, DockerLogDemux.Demultiplex([]));
        Assert.Equal("texto plano (TTY)\n", DockerLogDemux.Demultiplex("texto plano (TTY)\n"u8));
    }

    [Fact]
    public void Log_demux_ignores_unknown_stream_types_and_accepts_multibyte_text()
    {
        var bytes = Frames((1, "ñandú ✓\n"), (7, "basura\n"));
        Assert.Equal("ñandú ✓\n", DockerLogDemux.Demultiplex(bytes));
    }

    [Fact]
    public void Failure_text_keeps_the_last_20_lines_and_masks_secrets()
    {
        var lines = Enumerable.Range(1, 30).Select(i => $"línea {i}").ToList();
        lines[28] = "npm error 407 con cnx-run-0192e7a0-aaaa-bbbb-cccc-111122223333-0123456789abcdef0123456789abcdef";
        lines[29] = "Authorization: Bearer ghs_abcdefgh12345678 y sk-ant-realproviderkey0123456789";
        var text = SandboxToolsProvisioner.FormatLogs(string.Join('\n', lines), redactor: null);

        Assert.StartsWith(". Últimas líneas del registro:\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("línea 10\n", text, StringComparison.Ordinal);
        Assert.Contains("línea 11", text, StringComparison.Ordinal);
        Assert.DoesNotContain("cnx-run-", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ghs_abcdefgh", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-", text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, SandboxToolsProvisioner.FormatLogs("  \n ", null));
    }

    [Fact]
    public void Installer_runs_on_the_sandbox_network_so_it_resolves_the_gateway_alias_without_extra_hosts()
    {
        var settings = new SandboxOptions();
        var body = SandboxToolsProvisioner.BuildInstallerBody("img", new Dictionary<string, string>(), settings, extraHost: null);
        var host = body["HostConfig"]!.AsObject();
        Assert.Equal(SandboxOptions.DefaultNetworkName, host["NetworkMode"]!.GetValue<string>());
        Assert.Empty(host["ExtraHosts"]!.AsArray());
        Assert.Contains($"HTTPS_PROXY=http://{SandboxOptions.GatewayAlias}:8081", body["Env"]!.AsArray().Select(e => e!.GetValue<string>()));
    }

    internal static byte[] Frames(params (byte Stream, string Text)[] frames)
    {
        using var stream = new MemoryStream();
        foreach (var (type, text) in frames)
        {
            var data = Encoding.UTF8.GetBytes(text);
            var header = new byte[8];
            header[0] = type;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)data.Length);
            stream.Write(header);
            stream.Write(data);
        }

        return stream.ToArray();
    }
}

/// <summary>El relevo y el instalador contra el motor Docker falso, sin Docker real.</summary>
public sealed class GatewayRelayFakeEngineTests : IAsyncLifetime
{
    private const string Token = "ghp_testtoken0123456789abcdefghijklmn";
    private const string Owner = "relayunit";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-tests-" + Guid.NewGuid().ToString("N"));
    private readonly LocalGitRepos _repos = new();
    private FakeDockerEngine _engine = null!;
    private DockerClient _docker = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _engine = await FakeDockerEngine.StartAsync();
        _docker = new DockerClient(DockerEndpoint.Parse(_engine.Endpoint));
    }

    public async ValueTask DisposeAsync()
    {
        _docker.Dispose();
        await _engine.DisposeAsync();
        _repos.Dispose();
        try
        {
            if (Directory.Exists(_root))
            {
                foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Limpieza de mejor esfuerzo.
        }
    }

    [Fact]
    public async Task On_creates_the_relay_joins_the_internal_network_as_gateway_and_the_sandbox_gets_no_extra_hosts()
    {
        var (manager, runId) = await PrepareAsync(GatewayRelayMode.On);

        await using var session = await manager.CreateForRunAsync(runId, Ct);

        var creates = _engine.Requests.Where(r => r.Route == "/containers/create").ToList();
        Assert.Equal(2, creates.Count);
        Assert.Contains($"name={GatewayRelay.ContainerName}", creates[0].Query, StringComparison.Ordinal);
        Assert.Equal("gateway-relay", creates[0].Json.GetProperty("Labels").GetProperty(GatewayRelay.RoleLabel).GetString());

        var connect = Assert.Single(_engine.Requests, r => r.Route == "/networks/codenetix-sandbox/connect");
        Assert.Equal("gateway", connect.Json.GetProperty("EndpointConfig").GetProperty("Aliases")[0].GetString());

        // El Sandbox solo está en la red interna y ya no lleva ExtraHosts (resuelve gateway por el DNS de Docker).
        var host = creates[1].Json.GetProperty("HostConfig");
        Assert.Equal("codenetix-sandbox", host.GetProperty("NetworkMode").GetString());
        Assert.Equal(0, host.GetProperty("ExtraHosts").GetArrayLength());
    }

    [Fact]
    public async Task Off_keeps_the_extra_hosts_with_the_bridge_ip_and_creates_no_relay()
    {
        var (manager, runId) = await PrepareAsync(GatewayRelayMode.Off);

        await using var session = await manager.CreateForRunAsync(runId, Ct);

        var create = Assert.Single(_engine.Requests, r => r.Route == "/containers/create");
        Assert.Equal("gateway:172.28.0.1", create.Json.GetProperty("HostConfig").GetProperty("ExtraHosts")[0].GetString());
        Assert.DoesNotContain(_engine.Requests, r => r.Route == "/info");
        Assert.DoesNotContain(_engine.Requests, r => r.Route.EndsWith("/connect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Auto_asks_the_engine_and_uses_extra_hosts_on_native_linux_but_the_relay_on_docker_desktop()
    {
        // Linux nativo: en Windows/macOS la plataforma del host ya decide, así que la rama solo se comprueba allí.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            var (linux, linuxRun) = await PrepareAsync(GatewayRelayMode.Auto);
            await using (await linux.CreateForRunAsync(linuxRun, Ct))
            {
                Assert.Contains(_engine.Requests, r => r.Route == "/info");
                Assert.Single(_engine.Requests, r => r.Route == "/containers/create");
            }
        }

        _engine.InfoOperatingSystem = "Docker Desktop";
        _engine.InfoName = "docker-desktop";
        var (desktop, desktopRun) = await PrepareAsync(GatewayRelayMode.Auto);
        await using var session = await desktop.CreateForRunAsync(desktopRun, Ct);
        Assert.Contains(_engine.Requests, r => r.Route == "/containers/create" && r.Query.Contains(GatewayRelay.ContainerName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HostContainer_wins_over_the_relay_even_when_on()
    {
        var (manager, runId) = await PrepareAsync(GatewayRelayMode.On, hostContainer: "codenetix-host");

        await using var session = await manager.CreateForRunAsync(runId, Ct);

        Assert.Single(_engine.Requests, r => r.Route == "/containers/create");
        Assert.DoesNotContain(_engine.Requests, r => r.Query.Contains(GatewayRelay.ContainerName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconciler_never_removes_the_relay_because_it_has_no_run_label()
    {
        var (manager, runId) = await PrepareAsync(GatewayRelayMode.On);
        await using var session = await manager.CreateForRunAsync(runId, Ct);
        var relayLabels = GatewayRelay.BuildBody("img", new SandboxOptions())["Labels"]!.AsObject();
        Assert.False(relayLabels.ContainsKey(SandboxManager.RunLabel));

        // La limpieza solo lista contenedores con codenetix.run: el relevo nunca aparece.
        var reconciler = new SandboxReconciler(_docker, new NoRuns(), NullLogger<SandboxReconciler>.Instance);
        _engine.ListedContainers["relay-id"] = relayLabels.ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
        _ = await reconciler.CleanupOrphansAsync(Ct);
        Assert.DoesNotContain(_engine.Requests, r => r.Method == "DELETE" && r.Route.Contains("relay-id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_install_reports_the_last_log_lines_redacted_before_removing_the_container()
    {
        var (manager, runId) = await PrepareAsync(GatewayRelayMode.Off);
        await using var session = await manager.CreateForRunAsync(runId, Ct);

        _engine.ExecExitCode = 1; // claude no está instalado
        _engine.WaitExitCode = 1;
        _engine.LogFrames.Add((2, Encoding.UTF8.GetBytes("npm error code ECONNREFUSED\n")));
        _engine.LogFrames.Add((2, Encoding.UTF8.GetBytes("npm error connect ECONNREFUSED 172.18.0.1:8081 token=ghp_supersecretvalue123456\n")));

        var gateway = new SandboxGatewayRegistry();
        await using var proxy = new NuGetConnectProxy(
            gateway,
            new SecurityFireEventSink(),
            new StaticOptionsMonitor<SandboxOptions>(new SandboxOptions { ConnectProxyPort = 0 }),
            NullLogger<NuGetConnectProxy>.Instance);
        using var provisioner = new SandboxToolsProvisioner(_docker, proxy, Options.Create(new SandboxOptions()), NullLogger<SandboxToolsProvisioner>.Instance);

        var ex = await Assert.ThrowsAsync<SandboxUnavailableException>(() => provisioner.EnsureClaudeCliAsync(session, Ct));

        Assert.Contains("npm ha salido con 1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Últimas líneas del registro", ex.Message, StringComparison.Ordinal);
        Assert.Contains("npm error code ECONNREFUSED", ex.Message, StringComparison.Ordinal);
        Assert.Contains("172.18.0.1:8081", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_supersecretvalue", ex.Message, StringComparison.Ordinal);

        var requests = _engine.Requests;
        var logs = requests.ToList().FindIndex(r => r.Route.Contains("/logs", StringComparison.Ordinal));
        Assert.True(logs >= 0);
        Assert.Contains("tail=20", requests[logs].Query, StringComparison.Ordinal);
        Assert.Contains("stdout=1", requests[logs].Query, StringComparison.Ordinal);
        Assert.Contains("stderr=1", requests[logs].Query, StringComparison.Ordinal);
        var removeAfter = requests.ToList().FindIndex(logs, r => r.Method == "DELETE" && r.Route.StartsWith("/containers/", StringComparison.Ordinal));
        Assert.True(removeAfter > logs, "los registros se piden antes de borrar el contenedor");
    }

    private async Task<(SandboxManager Manager, Guid RunId)> PrepareAsync(GatewayRelayMode mode, string? hostContainer = null)
    {
        var repo = "r" + Guid.NewGuid().ToString("N")[..8];
        _repos.Create(Owner, repo, new Dictionary<string, string> { ["README.md"] = "# prueba\n" });
        var workspace = new RepositoryWorkspace(
            Options.Create(new GitHubOptions { Token = Token, CloneBaseUrl = _repos.BaseUrl, WorkspacesDirectory = Path.Combine(_root, "workspaces") }),
            NullLogger<RepositoryWorkspace>.Instance);
        var runId = Guid.CreateVersion7();
        await workspace.PrepareAsync(runId, Owner, repo, Ct);
        var options = new SandboxOptions { GatewayRelay = mode, HostContainer = hostContainer };
        return (new SandboxManager(_docker, workspace, Options.Create(options), NullLoggerFactory.Instance), runId);
    }

    private sealed class NoRuns : IRunReader
    {
        public Task<RunSummary?> FindAsync(string id, CancellationToken cancellationToken) => Task.FromResult<RunSummary?>(null);

        public Task<IReadOnlyList<RunSummary>> ListRecentAsync(int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RunEvent>> GetEventsAsync(Guid runId, long afterSeq, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Spec?> GetSpecAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TestReport?> GetTestReportAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RunVerdict>> GetVerdictsAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

/// <summary>
/// Docker real (Docker Desktop en Windows): un Sandbox creado por <see cref="SandboxManager"/> sin el relevo de pruebas
/// llega a <c>gateway:&lt;puerto LLM&gt;</c> y <c>gateway:&lt;puerto proxy&gt;</c>, que son escuchas del host. Usa puertos
/// efímeros libres: no choca con una instancia de CodeNetix en marcha, aunque sí sustituye a su relevo mientras dura.
/// </summary>
public sealed class GatewayRelayDockerTests(SandboxDockerFixture fixture) : IAsyncLifetime, IClassFixture<SandboxDockerFixture>
{
    private const string TestLabel = "codenetix.test";
    private const string Token = "ghp_testtoken0123456789abcdefghijklmn";
    private const string Owner = "relayit";

    private readonly string _marker = "relay-" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-tests-" + Guid.NewGuid().ToString("N"));
    private readonly LocalGitRepos _repos = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        if (fixture.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Sandbox_reaches_the_host_gateway_ports_through_the_automatic_relay()
    {
        using var llm = new EchoListener("llm");
        using var proxy = new EchoListener("proxy");
        var options = new SandboxOptions
        {
            Image = SandboxDockerFixture.Image,
            DockerEndpoint = SandboxDockerFixture.Endpoint,
            LlmGatewayPort = llm.Port,
            ConnectProxyPort = proxy.Port,
        };
        options.ExtraLabels[TestLabel] = _marker;

        var repo = "r" + Guid.NewGuid().ToString("N")[..8];
        _repos.Create(Owner, repo, new Dictionary<string, string> { ["README.md"] = "# prueba\n" });
        var workspace = new RepositoryWorkspace(
            Options.Create(new GitHubOptions { Token = Token, CloneBaseUrl = _repos.BaseUrl, WorkspacesDirectory = Path.Combine(_root, "workspaces") }),
            NullLogger<RepositoryWorkspace>.Instance);
        var runId = Guid.CreateVersion7();
        await workspace.PrepareAsync(runId, Owner, repo, Ct);

        var manager = new SandboxManager(fixture.Docker, workspace, Options.Create(options), NullLoggerFactory.Instance);
        await using var session = await manager.CreateForRunAsync(runId, Ct);

        foreach (var (port, expected) in new[] { (llm.Port, "llm"), (proxy.Port, "proxy") })
        {
            var script =
                $"const s=require('net').connect({port},'gateway');let d='';s.on('data',b=>d+=b);" +
                "s.on('close',()=>{console.log(d.trim());process.exit(0)});" +
                "s.on('error',e=>{console.error(e.code);process.exit(2)});setTimeout(()=>process.exit(3),8000);";
            var result = await session.ExecAsync(new SandboxCommand("node", ["-e", script]) { Timeout = TimeSpan.FromSeconds(20) }, Ct);
            Assert.True(result.ExitCode == 0, $"gateway:{port} no responde (exit {result.ExitCode}): {result.StdErr}");
            Assert.Equal($"hola desde {expected}", result.StdOut.Trim());
        }

        // El Sandbox sigue sin salida a Internet (solo la red interna).
        var direct = await session.ExecAsync(
            new SandboxCommand("node", ["-e", "const s=require('net').connect(443,'1.1.1.1');s.on('connect',()=>process.exit(0));s.on('error',()=>process.exit(1));setTimeout(()=>process.exit(1),5000);"])
            { Timeout = TimeSpan.FromSeconds(20) },
            Ct);
        Assert.NotEqual(0, direct.ExitCode);

        // El relevo (si lo hay en este sistema) no publica puertos en el host.
        using var relay = await fixture.Docker.InspectContainerAsync(GatewayRelay.ContainerName, Ct);
        if (relay is not null)
        {
            var host = relay.RootElement.GetProperty("HostConfig");
            Assert.True(!host.TryGetProperty("PortBindings", out var bindings) || bindings.ValueKind == JsonValueKind.Null || !bindings.EnumerateObject().Any());
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (fixture.Unavailable is null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            foreach (var id in await fixture.Docker.ListContainerIdsAsync($"{TestLabel}={_marker}", timeout.Token))
            {
                await fixture.Docker.RemoveContainerAsync(id, timeout.Token);
            }

            foreach (var name in await fixture.Docker.ListVolumeNamesAsync($"{TestLabel}={_marker}", timeout.Token))
            {
                await fixture.Docker.RemoveVolumeAsync(name, timeout.Token);
            }
        }

        _repos.Dispose();
        try
        {
            if (Directory.Exists(_root))
            {
                foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Limpieza de mejor esfuerzo.
        }
    }

    /// <summary>Escucha en todas las interfaces del host (como el Gateway real), contesta una línea y cierra.</summary>
    private sealed class EchoListener : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Any, 0);
        private readonly CancellationTokenSource _stop = new();

        public EchoListener(string name)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"hola desde {name}\n"), _stop.Token);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
                {
                    // Fin de la prueba.
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
