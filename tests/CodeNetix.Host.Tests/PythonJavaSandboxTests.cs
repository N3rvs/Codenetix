using System.Formats.Tar;
using System.Globalization;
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
/// Historia 9.3 sin Docker: hosts por perfil, variables de proxy de la JVM, aviso de destinos bloqueados y huella con
/// <c>node_modules</c> versionado.
/// </summary>
public sealed class PythonJavaProfileTests
{
    [Fact]
    public void Python_and_java_profiles_open_only_their_registries_plus_operator_extra_hosts()
    {
        var settings = new SandboxOptions { ExtraAllowedHosts = ["maven.corp.local:443"] };

        foreach (var host in SandboxOptions.PythonRegistryHosts)
        {
            Assert.True(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Python, settings), host);
            Assert.False(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Java, settings), host);
            Assert.False(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Dotnet, settings), host);
            Assert.False(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Node, settings), host);
        }

        foreach (var host in SandboxOptions.JavaRegistryHosts)
        {
            Assert.True(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Java, settings), host);
            Assert.False(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Python, settings), host);
            Assert.False(NuGetConnectProxy.IsAllowedForProfile(host, null, settings), host);
        }

        Assert.Equal(["pypi.org:443", "files.pythonhosted.org:443"], SandboxOptions.PythonRegistryHosts);
        Assert.Contains("repo.maven.apache.org:443", SandboxOptions.JavaRegistryHosts);
        Assert.Contains("services.gradle.org:443", SandboxOptions.JavaRegistryHosts);

        // GitHub nunca forma parte del perfil java (git push con cualquier token): solo se abre de forma temporal.
        foreach (var host in SandboxOptions.GradleWrapperDownloadHosts)
        {
            Assert.DoesNotContain(host, SandboxOptions.JavaRegistryHosts);
            Assert.False(NuGetConnectProxy.IsAllowedForProfile(host, ProjectProfileKind.Java, settings), host);
        }

        // Ni NuGet ni npm para python/java; solo el puerto 443; y lo del operador vale para cualquier perfil.
        Assert.False(NuGetConnectProxy.IsAllowedForProfile("api.nuget.org:443", ProjectProfileKind.Java, settings));
        Assert.False(NuGetConnectProxy.IsAllowedForProfile("registry.npmjs.org:443", ProjectProfileKind.Python, settings));
        Assert.False(NuGetConnectProxy.IsAllowedForProfile("pypi.org:80", ProjectProfileKind.Python, settings));
        Assert.False(NuGetConnectProxy.IsAllowedForProfile("github.com:22", ProjectProfileKind.Java, settings));
        Assert.True(NuGetConnectProxy.IsAllowedForProfile("maven.corp.local:443", ProjectProfileKind.Java, settings));
        Assert.True(NuGetConnectProxy.IsAllowedForProfile("maven.corp.local:443", ProjectProfileKind.Python, settings));
    }

    [Fact]
    public void Container_environment_points_the_jvm_python_and_their_caches_at_the_proxy_and_tmp()
    {
        var body = SandboxManager.BuildContainerBody("img", "vol", new Dictionary<string, string>(), new SandboxOptions { ConnectProxyPort = 18081 });
        var env = body["Env"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        string Value(string name) => Assert.Single(env, e => e.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];

        // La JVM no lee HTTPS_PROXY: Maven y Gradle (también su wrapper) reciben las propiedades de proxy.
        foreach (var variable in new[] { "MAVEN_OPTS", "GRADLE_OPTS" })
        {
            var value = Value(variable);
            Assert.Contains("-Dhttps.proxyHost=gateway -Dhttps.proxyPort=18081", value, StringComparison.Ordinal);
            Assert.Contains("-Dhttp.proxyHost=gateway -Dhttp.proxyPort=18081", value, StringComparison.Ordinal);
            Assert.DoesNotContain('"', value);
        }

        Assert.Contains("-Dmaven.repo.local=/tmp/m2/repository", Value("MAVEN_OPTS"), StringComparison.Ordinal);
        Assert.Contains("-Dorg.gradle.daemon=false", Value("GRADLE_OPTS"), StringComparison.Ordinal);
        Assert.Equal("/tmp/gradle", Value("GRADLE_USER_HOME"));

        // El transporte de Maven 3.9 ignora las propiedades de la JVM: el settings.xml de la imagen lee estas dos.
        Assert.Equal("gateway", Value("CODENETIX_PROXY_HOST"));
        Assert.Equal("18081", Value("CODENETIX_PROXY_PORT"));

        // Sin JAVA_TOOL_OPTIONS ni JDK_JAVA_OPTIONS: cada JVM escribiría "Picked up…" en los registros.
        Assert.DoesNotContain(env, e => e.StartsWith("JAVA_TOOL_OPTIONS=", StringComparison.Ordinal));
        Assert.DoesNotContain(env, e => e.StartsWith("JDK_JAVA_OPTIONS=", StringComparison.Ordinal));

        // Python: cachés en /tmp (la raíz es de solo lectura) y sin descargar intérpretes.
        Assert.Equal("/tmp/cache/pip", Value("PIP_CACHE_DIR"));
        Assert.Equal("/tmp/cache/uv", Value("UV_CACHE_DIR"));
        Assert.Equal("/tmp/cache/poetry", Value("POETRY_CACHE_DIR"));
        Assert.Equal("never", Value("UV_PYTHON_DOWNLOADS"));
        Assert.Equal("http://gateway:18081", Value("HTTPS_PROXY"));
    }

    [Fact]
    public void Coder_prompt_asks_for_pytest_or_junit_tests_through_the_resolved_profile()
    {
        var tools = ProjectProfileResolver.ProbedTools.ToHashSet();
        foreach (var file in new[] { "requirements.txt", "pom.xml", "build.gradle.kts" })
        {
            var facts = new ProjectFacts(WorkdirStatus.Ok, new HashSet<string>([file], StringComparer.Ordinal), null, null, tools);
            var profile = ProjectProfileResolver.Resolve(null, facts).Profile!;
            var prompt = CodeNetix.Agents.Features.ImplementSpec.CoderPrompt.Build(new CodingInput(
                Guid.NewGuid(), 1, UntrustedText.From("t"), UntrustedText.From("b"), new Spec("p", "c", "ch", ["a"], []),
                new EffectiveConfig([], [], 1, 1, null, null, ConfigSource.Defaults), new FakeSandboxSession(Guid.NewGuid()), null, profile));

            Assert.Contains($"test: {profile.Test}", prompt, StringComparison.Ordinal);
            Assert.Contains("Write the new tests with the test framework the repository already uses", prompt, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Blocked_targets_are_remembered_per_session_bounded_and_only_as_valid_host_port()
    {
        var registry = new SandboxGatewayRegistry();
        var runId = Guid.NewGuid();
        registry.RecordBlockedTarget(runId, "maven.corp.example:443");
        Assert.Empty(registry.TakeBlockedTargets(runId));

        registry.Register(runId);
        registry.RecordBlockedTarget(runId, "maven.corp.example:443");
        registry.RecordBlockedTarget(runId, "MAVEN.corp.example:443");

        // Lo que no es host:puerto válido lo escribe el código del repositorio: se descarta, no se "limpia".
        foreach (var invalid in new[] { "evil\r\nInyectado:443", "sin-puerto", "[::1]:443", "h.example:0", "h.example:99999", "-x.example:443", "h_x.example:443", "" })
        {
            registry.RecordBlockedTarget(runId, invalid);
        }

        for (var i = 0; i < 20; i++)
        {
            registry.RecordBlockedTarget(runId, $"h{i}.example:443");
        }

        // SetProjectProfile copia la entrada: la lista se conserva.
        registry.SetProjectProfile(runId, ProjectProfileKind.Java);
        var taken = registry.TakeBlockedTargets(runId);
        Assert.Equal(SandboxGatewayRegistry.MaxBlockedTargets, taken.Count);
        Assert.Equal("maven.corp.example:443", taken[0]);
        Assert.Equal("h0.example:443", taken[1]);
        Assert.All(taken, t => Assert.Matches("^[a-z0-9.-]+:[0-9]+$", t));
        Assert.Empty(registry.TakeBlockedTargets(runId));

        var hint = ProjectTestRunner.BlockedHintFor(["maven.corp.example:443"]);
        Assert.Contains("maven.corp.example:443", hint, StringComparison.Ordinal);
        Assert.Contains("comprueba que es un registro legítimo antes de añadirlo a CODENETIX__Sandbox__ExtraAllowedHosts", hint, StringComparison.Ordinal);
    }

    [Fact]
    public void Temporary_hosts_are_per_run_nested_and_closed_when_released_or_revoked()
    {
        var registry = new SandboxGatewayRegistry();
        var runId = Guid.NewGuid();
        var other = Guid.NewGuid();

        // Sin sesión no se abre nada.
        using (registry.AllowTemporarily(runId, SandboxOptions.GradleWrapperDownloadHosts))
        {
            Assert.False(registry.IsTemporarilyAllowed(runId, "github.com:443"));
        }

        registry.Register(runId);
        registry.Register(other);
        var outer = registry.AllowTemporarily(runId, SandboxOptions.GradleWrapperDownloadHosts);
        var inner = registry.AllowTemporarily(runId, ["GitHub.com:443"]);
        Assert.True(registry.IsTemporarilyAllowed(runId, "github.com:443"));
        Assert.True(registry.IsTemporarilyAllowed(runId, "release-assets.githubusercontent.com:443"));
        Assert.False(registry.IsTemporarilyAllowed(runId, "github.com:22"));
        Assert.False(registry.IsTemporarilyAllowed(other, "github.com:443"));

        // SetProjectProfile copia la entrada: lo abierto se conserva.
        registry.SetProjectProfile(runId, ProjectProfileKind.Java);
        inner.Dispose();
        inner.Dispose();
        Assert.True(registry.IsTemporarilyAllowed(runId, "github.com:443"));
        outer.Dispose();
        Assert.False(registry.IsTemporarilyAllowed(runId, "github.com:443"));
        Assert.False(registry.IsTemporarilyAllowed(runId, "release-assets.githubusercontent.com:443"));

        using (registry.AllowTemporarily(runId, SandboxOptions.GradleWrapperDownloadHosts))
        {
            registry.Revoke(runId);
            Assert.False(registry.IsTemporarilyAllowed(runId, "github.com:443"));
        }
    }

    [Fact]
    public void Gradle_wrapper_hosts_open_only_for_a_java_profile_whose_base_commit_has_the_wrapper()
    {
        var facts = new WorkspaceBaseFacts(string.Empty, [], new HashSet<string>([".", "apps/api"], StringComparer.Ordinal));
        Assert.True(facts.HasGradleWrapperIn("."));
        Assert.True(facts.HasGradleWrapperIn(""));
        Assert.True(facts.HasGradleWrapperIn("apps/api"));
        Assert.True(facts.HasGradleWrapperIn("./apps/api/"));
        Assert.False(facts.HasGradleWrapperIn("apps"));
        Assert.False(WorkspaceBaseFacts.Empty.HasGradleWrapperIn("."));

        // Una sesión que no es del Sandbox real (sin hechos del commit base) nunca abre GitHub.
        var registry = new SandboxGatewayRegistry();
        var session = new FakeSandboxSession(Guid.NewGuid());
        registry.Register(session.RunId);
        var runner = new ProjectTestRunner(registry);
        var java = new ProjectProfile(ProjectProfileKind.Java, ProjectProfileOrigin.Detected, ".", null, null, "./gradlew test", null, null);
        using (runner.OpenProfileStepHosts(session, java))
        {
            Assert.False(registry.IsTemporarilyAllowed(session.RunId, "github.com:443"));
        }
    }

    [Fact]
    public async Task Versioned_node_modules_has_its_own_digest_of_exactly_the_tracked_paths()
    {
        static async Task<WorkspaceArchiveContent> UploadAsync(params string[] files)
        {
            using var source = new MemoryStream();
            await using (var writer = new TarWriter(source, TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var file in files)
                {
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, file) { DataStream = new MemoryStream("x"u8.ToArray()) };
                    await writer.WriteEntryAsync(entry);
                }
            }

            source.Position = 0;
            var content = new WorkspaceArchiveContent(source);
            using var sink = new MemoryStream();
            await content.CopyToAsync(sink);
            return content;
        }

        using var plain = await UploadAsync("index.js");
        Assert.Empty(plain.BaseFacts.NodeModulesPaths);

        using var versioned = await UploadAsync("index.js", "node_modules/.keep", "gradle/wrapper/gradle-wrapper.properties", "svc/gradle/wrapper/gradle-wrapper.properties");
        Assert.Equal(["node_modules/.keep"], versioned.BaseFacts.NodeModulesPaths);
        Assert.True(versioned.BaseFacts.HasGradleWrapperIn("."));
        Assert.True(versioned.BaseFacts.HasGradleWrapperIn("svc"));
        Assert.False(plain.BaseFacts.HasGradleWrapperIn("."));

        // La salida de NodeModulesRecordsScript (registros \0, en varias ejecuciones) da la misma huella.
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("x"u8));
        var record = System.Text.Encoding.UTF8.GetBytes($"{hash}  ./node_modules/.keep\0");
        Assert.Equal(versioned.BaseFacts.NodeModulesDigest, WorkspaceManifest.DigestOfRecordsOutput([record]));
        Assert.Equal(versioned.BaseFacts.NodeModulesDigest, WorkspaceManifest.DigestOfRecordsOutput([[], record]));

        // Borrado (sin salida) o contenido distinto: otra huella.
        Assert.NotEqual(versioned.BaseFacts.NodeModulesDigest, WorkspaceManifest.DigestOfRecordsOutput([]));
        var changed = System.Text.Encoding.UTF8.GetBytes($"{new string('0', 64)}  ./node_modules/.keep\0");
        Assert.NotEqual(versioned.BaseFacts.NodeModulesDigest, WorkspaceManifest.DigestOfRecordsOutput([changed]));

        var manifest = new WorkspaceManifest();
        manifest.AddFile("index.js", System.Security.Cryptography.SHA256.HashData("x"u8));
        manifest.AddFile("node_modules/.keep", System.Security.Cryptography.SHA256.HashData("x"u8));
        Assert.Equal(plain.BaseDigest, manifest.ComputeDigest());
        Assert.Equal(versioned.BaseFacts.NodeModulesDigest, manifest.ComputeNodeModulesDigest());
        Assert.DoesNotContain("node_modules/.keep", WorkspaceManifest.Script, StringComparison.Ordinal);

        Assert.Equal([2, 2, 1], WorkspaceManifest.Chunk(["a", "b", "c", "d", "e"], maxCount: 2).Select(c => c.Length));
        Assert.Equal([1, 1], WorkspaceManifest.Chunk(["aaaa", "bbbb"], maxBytes: 6).Select(c => c.Length));
    }
}

/// <summary>
/// Historia 9.3 contra el Docker real y la imagen del Sandbox (se saltan si Docker o la imagen no están):
/// <list type="bullet">
/// <item>la imagen trae Python, uv, poetry, JDK 21, Maven y Gradle, y la JVM no escribe avisos de <c>JAVA_TOOL_OPTIONS</c>;</item>
/// <item>un repositorio que versiona <c>node_modules</c> no lo pierde en la exportación ni en el diff;</item>
/// <item>con <c>CODENETIX_TEST_NETWORK=1</c> (necesita Internet): pytest con pip, uv y poetry, Maven, Gradle sin wrapper y
/// con Gradle Wrapper descargan por el proxy <c>CONNECT</c> real con su perfil, y un host privado bloqueado se explica.</item>
/// </list>
/// </summary>
[Collection(nameof(SandboxGatewayRelayCollection))]
public sealed class PythonJavaSandboxTests(SandboxDockerFixture fixture) : IAsyncLifetime, IClassFixture<SandboxDockerFixture>
{
    private const string TestLabel = "codenetix.test";
    private const string Token = "ghp_testtoken0123456789abcdefghijklmn";
    private const string Owner = "pyjava";

    private readonly string _marker = "pyjava-" + Guid.NewGuid().ToString("N")[..12];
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

    // Sin CODENETIX_TEST_NETWORK=1 la prueba no hace nada (Assert.Skip se registraría como fallo en CI).
    private static bool NoNetwork() => Environment.GetEnvironmentVariable("CODENETIX_TEST_NETWORK") != "1";

    private static void Log(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    // --- Sin red ---------------------------------------------------------------------------------

    [Fact]
    public async Task Image_has_python_and_java_tools_and_the_jvm_prints_no_tool_options_warning()
    {
        var gateway = new SandboxGatewayRegistry();
        var (manager, runId, _, _) = await PrepareRunAsync(new Dictionary<string, string> { ["pyproject.toml"] = "[project]\nname = \"x\"\nversion = \"0.1.0\"\n" }, gateway);
        await using var session = await manager.CreateForRunAsync(runId, Ct);

        var versions = await session.ExecAsync(new SandboxCommand("sh", ["-c",
            "python3 --version && python --version && python3 -m pip --version && uv --version && poetry --version && java -version && javac -version && mvn -v && gradle --version"])
        {
            Timeout = TimeSpan.FromMinutes(2),
        }, Ct);
        var output = versions.StdOut + versions.StdErr;
        Assert.True(versions.ExitCode == 0, output);
        Assert.Contains("Python 3.12", output, StringComparison.Ordinal);
        Assert.Contains("openjdk version \"21", output, StringComparison.Ordinal);
        Assert.Contains("Apache Maven 3.9", output, StringComparison.Ordinal);
        Assert.Contains("Gradle 8.", output, StringComparison.Ordinal);
        Assert.Contains("Poetry (version 2", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Picked up", output, StringComparison.Ordinal);

        // Las cachés y el venv se crean en /tmp (la raíz es de solo lectura).
        var venv = await session.ExecAsync(new SandboxCommand("sh", ["-c",
            "python3 -m venv /tmp/codenetix-venv && . /tmp/codenetix-venv/bin/activate && python -c 'import sys; print(sys.prefix)' && mkdir -p \"$PIP_CACHE_DIR\" \"$UV_CACHE_DIR\" \"$POETRY_CACHE_DIR\" \"$GRADLE_USER_HOME\""]), Ct);
        Assert.True(venv.ExitCode == 0, venv.StdOut + venv.StdErr);
        Assert.Contains("/tmp/codenetix-venv", venv.StdOut, StringComparison.Ordinal);

        // Con las herramientas en la imagen, el perfil se resuelve (ya no "la imagen aún no trae sus herramientas").
        var resolution = await new ProjectTestRunner(gateway).ResolveProfileAsync(session, null, Ct);
        var profile = Assert.IsType<ProjectProfile>(resolution?.Profile);
        Assert.Equal(ProjectProfileKind.Python, profile.Kind);
        Assert.Equal(ProjectProfileKind.Python, gateway.GetProjectProfile(runId));
    }

    [Fact]
    public async Task Versioned_node_modules_survives_npm_ci_and_only_its_exact_paths_reach_export_and_diff()
    {
        var gateway = new SandboxGatewayRegistry();
        var (manager, runId, workspace, baseSha) = await PrepareRunAsync(new Dictionary<string, string>
        {
            ["package.json"] = """{ "name": "vendored", "version": "1.0.0" }""",
            ["package-lock.json"] = """{ "name": "vendored", "version": "1.0.0", "lockfileVersion": 3, "requires": true, "packages": { "": { "name": "vendored", "version": "1.0.0" } } }""",
            ["index.js"] = "module.exports = require('left-pad');\n",
            ["node_modules/.keep"] = string.Empty,
            ["node_modules/left-pad/index.js"] = "module.exports = (s) => s;\n",
        }, gateway);
        await using var session = await manager.CreateForRunAsync(runId, Ct);
        Assert.Equal(["node_modules/.keep", "node_modules/left-pad/index.js"], ((SandboxSession)session).BaseFacts.NodeModulesPaths.Order(StringComparer.Ordinal));
        Assert.False(await session.HasChangesAsync(Ct));

        // npm ci (sin dependencias: no necesita red) vacía node_modules; luego se simula una instalación grande.
        var runner = new ProjectTestRunner(gateway);
        var profile = await ResolveAsync(runner, session, new ProjectSettings(
            Profile: ProjectProfileKind.Node,
            Install: "npm ci --no-audit --no-fund && mkdir -p node_modules/instalado && for i in $(seq 1 2000); do echo \"// $i\" > node_modules/instalado/f$i.js; done",
            Test: "true"));
        var run = await runner.RunAsync(session, profile, TestBaseline.Empty, Ct);
        Assert.True(run.BuildSucceeded, run.BuildOutput);
        var installed = await session.ExecAsync(new SandboxCommand("sh", ["-c", "ls node_modules/instalado | wc -l; cat node_modules/left-pad/index.js; test -f node_modules/.keep"]), Ct);
        Assert.True(installed.ExitCode == 0, installed.StdOut + installed.StdErr);
        Assert.StartsWith("2000", installed.StdOut.Trim(), StringComparison.Ordinal);
        Assert.False(await session.HasChangesAsync(Ct));

        // El tar exportado no lleva lo instalado: solo las rutas versionadas.
        var entries = await ExportEntriesAsync(session, "export-sin-cambios.tar");
        Assert.Contains("workspace/node_modules/.keep", entries.Names);
        Assert.Contains("workspace/node_modules/left-pad/index.js", entries.Names);
        Assert.DoesNotContain(entries.Names, n => n.Contains("instalado", StringComparison.Ordinal));
        Assert.True(entries.Size < 256 * 1024, $"tar de {entries.Size.ToString(CultureInfo.InvariantCulture)} bytes");

        // Cambiar un archivo versionado de node_modules sí es un cambio; borrar .keep, también (y llega como borrado).
        await ExecInAsync(session, ".", "echo 'module.exports = (s) => s + 1;' > node_modules/left-pad/index.js");
        Assert.True(await session.HasChangesAsync(Ct));
        await ExecInAsync(session, ".", "echo '// cambio' >> index.js && rm node_modules/.keep");

        var changed = await ExportEntriesAsync(session, "export.tar");
        Assert.DoesNotContain("workspace/node_modules/.keep", changed.Names);
        await using (var diffTar = File.OpenRead(changed.Path))
        {
            var diff = await workspace.ComputeDiffAsync(runId, diffTar, baseSha, Ct);
            Assert.Equal(["index.js", "node_modules/.keep", "node_modules/left-pad/index.js"], diff.ChangedFiles.Order(StringComparer.Ordinal));
            Assert.Contains("deleted file", diff.UnifiedDiff, StringComparison.Ordinal);
            Assert.DoesNotContain("instalado", diff.UnifiedDiff, StringComparison.Ordinal);
        }
    }

    private async Task<(string Path, long Size, List<string> Names)> ExportEntriesAsync(ISandboxSession session, string name)
    {
        Directory.CreateDirectory(_root);
        var tarPath = Path.Combine(_root, name);
        await using (var tar = File.Create(tarPath))
        {
            await session.ExportWorkspaceAsync(tar, Ct);
        }

        var names = new List<string>();
        await using (var read = File.OpenRead(tarPath))
        {
            await using var reader = new TarReader(read);
            while (await reader.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
            {
                names.Add(entry.Name.TrimStart('.', '/'));
            }
        }

        return (tarPath, new FileInfo(tarPath).Length, names);
    }

    // --- Con red: Python -------------------------------------------------------------------------

    private static readonly Dictionary<string, string> PythonRepo = new()
    {
        // pip: requirements.txt.
        ["pip/requirements.txt"] = "pytest==8.3.5\n",
        ["pip/conftest.py"] = string.Empty,
        ["pip/calc.py"] = "def add(a, b):\n    return a + b\n",
        ["pip/tests/test_calc.py"] =
            "from calc import add\n\n\ndef test_suma():\n    assert add(1, 2) == 3\n\n\ndef test_ya_fallaba():\n    assert add(1, 1) == 3\n",

        // uv: pyproject.toml (+ uv.lock, que se genera dentro del Sandbox por el proxy).
        ["uv/pyproject.toml"] =
            "[project]\nname = \"mini-uv\"\nversion = \"0.1.0\"\nrequires-python = \">=3.12\"\ndependencies = []\n\n"
            + "[dependency-groups]\ndev = [\"pytest==8.3.5\"]\n\n[tool.uv]\npackage = false\n",
        ["uv/conftest.py"] = string.Empty,
        ["uv/calc.py"] = "def add(a, b):\n    return a + b\n",
        ["uv/tests/test_calc.py"] = "from calc import add\n\n\ndef test_suma():\n    assert add(1, 2) == 3\n",

        // poetry: pyproject.toml (+ poetry.lock, generado igual).
        ["poetry/pyproject.toml"] =
            "[project]\nname = \"mini-poetry\"\nversion = \"0.1.0\"\nrequires-python = \">=3.12\"\n\n"
            + "[tool.poetry]\npackage-mode = false\n\n[tool.poetry.group.dev.dependencies]\npytest = \"8.3.5\"\n",
        ["poetry/conftest.py"] = string.Empty,
        ["poetry/calc.py"] = "def add(a, b):\n    return a + b\n",
        ["poetry/tests/test_calc.py"] = "from calc import add\n\n\ndef test_suma():\n    assert add(1, 2) == 3\n",
    };

    private const string NewPythonTest =
        "printf 'from calc import add\\n\\n\\ndef test_negativos():\\n    assert add(-1, -2) == -3\\n' > tests/test_neg.py";

    [Fact]
    public async Task Python_with_pip_uv_and_poetry_installs_through_the_proxy_and_counts_new_pytest_tests()
    {
        if (NoNetwork())
        {
            return;
        }

        await WithProxyAsync(PythonRepo, async (session, gateway, sink) =>
        {
            var runner = new ProjectTestRunner(gateway);

            // pip: venv en /tmp, requirements y pytest con JUnit; el fallo previo no bloquea.
            var pip = await ResolveAsync(runner, session, new ProjectSettings(Workdir: "pip"));
            Assert.Equal(ProjectProfileOrigin.Detected, pip.Origin);
            Assert.Contains("pip install -r 'requirements.txt'", pip.Install, StringComparison.Ordinal);
            var baseline = await runner.CaptureBaselineAsync(session, pip, Ct);
            Assert.True(baseline.UnavailableReason is null, baseline.UnavailableReason + Blocked(sink));
            Assert.Equal(2, baseline.ExistingTests.Count);
            await ExecInAsync(session, "pip", NewPythonTest);
            var report = await runner.RunAsync(session, pip, baseline, Ct);
            Assert.True(report.Passed, report.BuildOutput + Blocked(sink));
            Assert.Contains(report.NewTests, t => t.Contains("test_negativos", StringComparison.Ordinal));
            Assert.Single(report.PreexistingFailures);

            // uv: uv.lock generado por el proxy y uv sync.
            await ExecInAsync(session, "uv", "uv lock", TimeSpan.FromMinutes(3), sink);
            var uv = await ResolveAsync(runner, session, new ProjectSettings(Workdir: "uv"));
            Assert.StartsWith("UV_PROJECT_ENVIRONMENT=/tmp/codenetix-venv uv sync", uv.Install, StringComparison.Ordinal);
            await AssertCountsNewTestAsync(runner, session, uv, "uv", NewPythonTest, "tests.test_neg.test_negativos", sink);

            // poetry: poetry.lock generado igual y poetry install.
            await ExecInAsync(session, "poetry", "poetry lock", TimeSpan.FromMinutes(3), sink);
            var poetry = await ResolveAsync(runner, session, new ProjectSettings(Workdir: "poetry"));
            Assert.Contains("poetry install", poetry.Install, StringComparison.Ordinal);
            await AssertCountsNewTestAsync(runner, session, poetry, "poetry", NewPythonTest, "tests.test_neg.test_negativos", sink);

            // Nada se ha bloqueado y nada ha ensuciado /workspace con bytecode (__pycache__).
            Assert.Empty(sink.Events.Select(e => e.Payload).OfType<EgressBlocked>());
            var dirt = await session.ExecAsync(new SandboxCommand("sh", ["-c", "find . -name __pycache__"]), Ct);
            Assert.Equal(string.Empty, dirt.StdOut.Trim());

            // Host privado: falla con el host bloqueado y cómo ampliarlo.
            var custom = await ResolveAsync(runner, session, new ProjectSettings(
                Profile: ProjectProfileKind.Python,
                Workdir: "pip",
                Install: "python3 -m venv /tmp/privado && /tmp/privado/bin/pip install --retries 0 --timeout 10 --index-url https://pypi.corp.example/simple paquete-privado",
                Test: "true"));
            var blocked = await runner.RunAsync(session, custom, TestBaseline.Empty, Ct);
            Assert.False(blocked.BuildSucceeded);
            Assert.Contains("pypi.corp.example:443", blocked.BuildOutput, StringComparison.Ordinal);
            Assert.Contains("CODENETIX__Sandbox__ExtraAllowedHosts", blocked.BuildOutput, StringComparison.Ordinal);
            var egress = sink.Events.Select(e => e.Payload).OfType<EgressBlocked>().Single(b => b.Target == "pypi.corp.example:443");
            Assert.Contains("CODENETIX__Sandbox__ExtraAllowedHosts", egress.Reason, StringComparison.Ordinal);

            await LogTmpUsageAsync(session);
        });
    }

    // --- Con red: Java ---------------------------------------------------------------------------

    private const string CalcJava = "package demo;\n\npublic class Calc {\n    public static int add(int a, int b) { return a + b; }\n}\n";

    private const string CalcTestJava =
        "package demo;\n\nimport static org.junit.jupiter.api.Assertions.assertEquals;\nimport org.junit.jupiter.api.Test;\n\n"
        + "class CalcTest {\n    @Test void suma() { assertEquals(3, Calc.add(1, 2)); }\n\n    @Test void yaFallaba() { assertEquals(3, Calc.add(1, 1)); }\n}\n";

    private const string NewJavaTest =
        "printf 'package demo;\\n\\nimport static org.junit.jupiter.api.Assertions.assertEquals;\\nimport org.junit.jupiter.api.Test;\\n\\nclass NegTest {\\n    @Test void negativos() { assertEquals(-3, Calc.add(-1, -2)); }\\n}\\n' > src/test/java/demo/NegTest.java";

    private static readonly Dictionary<string, string> JavaRepo = new()
    {
        ["maven/pom.xml"] =
            """
            <project xmlns="http://maven.apache.org/POM/4.0.0">
              <modelVersion>4.0.0</modelVersion>
              <groupId>demo</groupId>
              <artifactId>mini</artifactId>
              <version>1.0</version>
              <properties>
                <maven.compiler.release>21</maven.compiler.release>
                <project.build.sourceEncoding>UTF-8</project.build.sourceEncoding>
              </properties>
              <dependencies>
                <dependency>
                  <groupId>org.junit.jupiter</groupId>
                  <artifactId>junit-jupiter</artifactId>
                  <version>5.11.4</version>
                  <scope>test</scope>
                </dependency>
              </dependencies>
              <build>
                <plugins>
                  <plugin>
                    <groupId>org.apache.maven.plugins</groupId>
                    <artifactId>maven-surefire-plugin</artifactId>
                    <version>3.5.2</version>
                  </plugin>
                </plugins>
              </build>
            </project>
            """,
        ["maven/src/main/java/demo/Calc.java"] = CalcJava,
        ["maven/src/test/java/demo/CalcTest.java"] = CalcTestJava,

        ["gradle/settings.gradle"] = "rootProject.name = 'mini'\n",
        ["gradle/build.gradle"] =
            """
            plugins { id 'java' }
            repositories { mavenCentral() }
            dependencies {
                testImplementation 'org.junit.jupiter:junit-jupiter:5.11.4'
                testRuntimeOnly 'org.junit.platform:junit-platform-launcher'
            }
            test { useJUnitPlatform() }
            """,
        ["gradle/src/main/java/demo/Calc.java"] = CalcJava,
        ["gradle/src/test/java/demo/CalcTest.java"] = CalcTestJava,
    };

    [Fact]
    public async Task Java_with_maven_gradle_and_the_gradle_wrapper_downloads_through_the_proxy_and_counts_new_junit_tests()
    {
        if (NoNetwork())
        {
            return;
        }

        const string ProjectCache = "--project-cache-dir " + ProjectProfileResolver.GradleProjectCacheDir;
        string[] wrapperPaths = ["gradlew", "gradle/wrapper/gradle-wrapper.jar", "gradle/wrapper/gradle-wrapper.properties"];
        var wrapperFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        await WithProxyAsync(JavaRepo, async (session, gateway, sink) =>
        {
            var runner = new ProjectTestRunner(gateway);

            // Maven: Maven Central por el proxy (settings.xml del punto de entrada) e informes de Surefire.
            var maven = await ResolveAsync(runner, session, new ProjectSettings(Workdir: "maven"));
            Assert.Equal("mvn -B -q -DskipTests install", maven.Install);
            await AssertCountsNewTestAsync(runner, session, maven, "maven", NewJavaTest, "demo.NegTest.negativos", sink, expectedPreexisting: 1);

            // Si el agente borra ~/.m2/settings.xml, el ejecutor lo vuelve a escribir antes de los pasos.
            await ExecInAsync(session, "maven", "rm -f \"$HOME/.m2/settings.xml\" && rm -rf /tmp/m2");
            var mavenAgain = await runner.RunAsync(session, maven, TestBaseline.Empty, Ct);
            Assert.True(mavenAgain.BuildSucceeded, mavenAgain.BuildOutput + Blocked(sink));

            // Gradle sin wrapper: el gradle de la imagen; la caché del proyecto va a /tmp, no a /workspace.
            var gradle = await ResolveAsync(runner, session, new ProjectSettings(Workdir: "gradle"));
            Assert.Equal($"gradle {ProjectCache} test", gradle.Test);
            await AssertCountsNewTestAsync(runner, session, gradle, "gradle", NewJavaTest, "demo.NegTest.negativos()", sink, expectedPreexisting: 1);
            await ExecInAsync(session, "gradle", "test ! -e .gradle");
            Assert.Empty(sink.Events.Select(e => e.Payload).OfType<EgressBlocked>());

            // Un wrapper que no está en el commit base (lo genera el agente, sin comprobar la URL porque GitHub está
            // cerrado): la descarga sigue sin poder salir y el fallo lo explica.
            await ExecInAsync(session, "gradle", $"rm -f src/test/java/demo/NegTest.java && gradle {ProjectCache} wrapper --gradle-version 8.14.3 --distribution-type bin --no-validate-url -q", TimeSpan.FromMinutes(3), sink);
            var generated = await ResolveAsync(runner, session, new ProjectSettings(Workdir: "gradle"));
            Assert.Equal($"./gradlew {ProjectCache} test", generated.Test);
            var refused = await runner.CaptureBaselineAsync(session, generated, Ct);
            Assert.Contains("github.com:443", refused.UnavailableReason ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("comprueba que es un registro legítimo", refused.UnavailableReason ?? string.Empty, StringComparison.Ordinal);
            Assert.All(sink.Events.Select(e => e.Payload).OfType<EgressBlocked>(), b => Assert.Equal("github.com:443", b.Target));

            // Esos archivos se versionan en el segundo repositorio.
            foreach (var path in wrapperPaths)
            {
                var read = await session.ExecAsync(new SandboxCommand("sh", ["-c", "base64 -w0 -- \"$1\"", "sh", path]) { WorkingDirectory = $"{SandboxManager.WorkspacePath}/gradle" }, Ct);
                Assert.True(read.ExitCode == 0 && !read.Truncated, path + read.StdErr);
                wrapperFiles["gradle/" + path] = Convert.FromBase64String(read.StdOut.Trim());
            }
        });

        // Gradle Wrapper versionado en el commit base: su distribución baja por el proxy (services.gradle.org →
        // github.com → release-assets.githubusercontent.com) solo durante los pasos del ejecutor.
        await WithProxyAsync(JavaRepo, async (session, gateway, sink) =>
        {
            var runner = new ProjectTestRunner(gateway);
            Assert.True(((SandboxSession)session).BaseFacts.HasGradleWrapperIn("gradle"));
            Assert.False(gateway.IsTemporarilyAllowed(session.RunId, "github.com:443"));

            var wrapper = await ResolveAsync(runner, session, new ProjectSettings(Workdir: "gradle"));
            Assert.Equal($"./gradlew {ProjectCache} test", wrapper.Test);
            await AssertCountsNewTestAsync(runner, session, wrapper, "gradle", NewJavaTest, "demo.NegTest.negativos()", sink, expectedPreexisting: 1);
            var dist = await session.ExecAsync(new SandboxCommand("sh", ["-c", "ls \"$GRADLE_USER_HOME/wrapper/dists\""]), Ct);
            Assert.Contains("gradle-8.14.3-bin", dist.StdOut, StringComparison.Ordinal);
            await ExecInAsync(session, "gradle", "test ! -e .gradle");

            // Fuera de los pasos (sesión del agente), GitHub vuelve a estar cerrado.
            Assert.False(gateway.IsTemporarilyAllowed(session.RunId, "github.com:443"));
            Assert.False(gateway.IsTemporarilyAllowed(session.RunId, "release-assets.githubusercontent.com:443"));
            Assert.Empty(sink.Events.Select(e => e.Payload).OfType<EgressBlocked>());
            await LogTmpUsageAsync(session);
        }, wrapperFiles, ["gradle/gradlew"]);
    }

    // --- Utilidades ------------------------------------------------------------------------------

    private static async Task<ProjectProfile> ResolveAsync(ProjectTestRunner runner, ISandboxSession session, ProjectSettings settings)
    {
        var resolution = await runner.ResolveProfileAsync(session, settings, Ct);
        Assert.True(resolution?.Profile is not null, resolution?.Error);
        return resolution!.Profile!;
    }

    private static async Task AssertCountsNewTestAsync(
        ProjectTestRunner runner,
        ISandboxSession session,
        ProjectProfile profile,
        string workdir,
        string addTest,
        string expectedNewTest,
        SecurityFireEventSink sink,
        int expectedPreexisting = 0)
    {
        var baseline = await runner.CaptureBaselineAsync(session, profile, Ct);
        Assert.True(baseline.UnavailableReason is null, baseline.UnavailableReason + Blocked(sink));
        Assert.NotEmpty(baseline.ExistingTests);

        await ExecInAsync(session, workdir, addTest);
        var report = await runner.RunAsync(session, profile, baseline, Ct);
        Assert.True(report.Passed, $"{profile.Test}: {report.BuildOutput}{Blocked(sink)}");
        Assert.True(report.TestsCounted);
        Assert.Contains(expectedNewTest, report.NewTests);
        Assert.Equal(expectedPreexisting, report.PreexistingFailures.Count);
        Assert.DoesNotContain("Picked up", report.BuildOutput ?? string.Empty, StringComparison.Ordinal);
    }

    private static async Task ExecInAsync(ISandboxSession session, string workdir, string script, TimeSpan? timeout = null, SecurityFireEventSink? sink = null)
    {
        var result = await session.ExecAsync(new SandboxCommand("sh", ["-c", script])
        {
            WorkingDirectory = $"{SandboxManager.WorkspacePath}/{workdir}",
            Timeout = timeout ?? TimeSpan.FromMinutes(1),
        }, Ct);
        Assert.True(result.ExitCode == 0, $"{script} (código {result.ExitCode.ToString(CultureInfo.InvariantCulture)}):\n{result.StdOut}\n{result.StdErr}{(sink is null ? string.Empty : Blocked(sink))}");
    }

    private static string Blocked(SecurityFireEventSink sink) =>
        "\nBloqueados: " + string.Join(", ", sink.Events.Select(e => e.Payload).OfType<EgressBlocked>().Select(b => b.Target));

    /// <summary>Anota cuánto ocupa <c>/tmp</c> (tmpfs de 2 GiB) tras las descargas.</summary>
    private static async Task LogTmpUsageAsync(ISandboxSession session)
    {
        var du = await session.ExecAsync(new SandboxCommand("sh", ["-c", "du -sh /tmp 2>/dev/null | cut -f1; df -h /tmp | tail -1"]), Ct);
        Log("Uso de /tmp: " + du.StdOut.Trim().Replace('\n', ' '));    }

    private async Task WithProxyAsync(
        IReadOnlyDictionary<string, string> files,
        Func<ISandboxSession, SandboxGatewayRegistry, SecurityFireEventSink, Task> body,
        IReadOnlyDictionary<string, byte[]>? binaryFiles = null,
        IReadOnlyList<string>? executables = null)
    {
        var sink = new SecurityFireEventSink();
        var gateway = new SandboxGatewayRegistry();
        var proxyOptions = new StaticOptionsMonitor<SandboxOptions>(new SandboxOptions { ConnectProxyPort = 0 });
        await using var proxy = new NuGetConnectProxy(gateway, sink, proxyOptions, NullLogger<NuGetConnectProxy>.Instance);
        await proxy.StartAsync(Ct);
        string? relay = null;
        try
        {
            relay = await SandboxGatewayRelay.StartIfNeededAsync(Docker, TestLabel, _marker, proxy.BoundPort, Ct);
            var (manager, runId, _, _) = await PrepareRunAsync(files, gateway, relay, proxy.BoundPort, binaryFiles, executables);
            await using (var session = await manager.CreateForRunAsync(runId, Ct))
            {
                await body(session, gateway, sink);
            }
        }
        finally
        {
            // El relé tiene nombre fijo por prueba: se quita para poder abrir otro proxy en la misma prueba.
            if (relay is not null)
            {
                await Docker.RemoveContainerAsync(relay, Ct);
            }

            await proxy.StopAsync(Ct);
        }
    }

    private async Task<(SandboxManager Manager, Guid RunId, RepositoryWorkspace Workspace, string BaseSha)> PrepareRunAsync(
        IReadOnlyDictionary<string, string> files,
        SandboxGatewayRegistry gateway,
        string? hostContainer = null,
        int connectProxyPort = SandboxOptions.DefaultConnectProxyPort,
        IReadOnlyDictionary<string, byte[]>? binaryFiles = null,
        IReadOnlyList<string>? executables = null)
    {
        var repo = "r" + Guid.NewGuid().ToString("N")[..8];
        _repos.Create(Owner, repo, files);
        if (binaryFiles is { Count: > 0 })
        {
            // Segundo commit con archivos binarios (p. ej. gradle-wrapper.jar) y bits de ejecución (gradlew).
            var path = _repos.PathOf(Owner, repo);
            foreach (var (name, bytes) in binaryFiles)
            {
                var file = Path.Combine(path, name);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, bytes, Ct);
            }

            LocalGitRepos.Git(path, "add", "-A");
            foreach (var executable in executables ?? [])
            {
                LocalGitRepos.Git(path, "update-index", "--chmod=+x", executable);
            }

            LocalGitRepos.Git(path, "commit", "-q", "-m", "wrapper");
        }
        var workspace = new RepositoryWorkspace(
            Options.Create(new GitHubOptions { Token = Token, CloneBaseUrl = _repos.BaseUrl, WorkspacesDirectory = Path.Combine(_root, "workspaces") }),
            NullLogger<RepositoryWorkspace>.Instance);
        var runId = Guid.CreateVersion7();
        var prepared = await workspace.PrepareAsync(runId, Owner, repo, Ct);

        var options = new SandboxOptions
        {
            Image = SandboxDockerFixture.Image,
            DockerEndpoint = SandboxDockerFixture.Endpoint,
            HostContainer = hostContainer,
            ConnectProxyPort = connectProxyPort,
            MaxLifetimeMinutes = 30,
        };
        options.ExtraLabels[TestLabel] = _marker;
        return (new SandboxManager(Docker, workspace, Options.Create(options), NullLoggerFactory.Instance, gateway), runId, workspace, prepared.BaseSha);
    }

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
