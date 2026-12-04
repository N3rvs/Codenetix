using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CodeNetix.Contracts;
using CodeNetix.Sandbox.Gateway;

namespace CodeNetix.Sandbox.Testing;

/// <summary>
/// <see cref="ITestRunner"/> con perfiles de proyecto (historia 9.2). Resuelve el perfil dentro del Sandbox
/// (<see cref="ProjectProfileResolver"/>) y ejecuta sus comandos con <c>sh -c</c> en <c>workdir</c>, como el usuario
/// <c>sandbox</c> y nunca en el host. El perfil .NET por defecto delega en <see cref="DotnetTestRunner"/>: mismos
/// comandos y mismo TRX que antes. Los informes (JUnit XML, TRX o Jest JSON) se leen de una carpeta vacía en
/// <c>/tmp</c> (<c>$CODENETIX_RESULTS</c>) o del glob configurado, con un máximo de <see cref="MaxResultFiles"/>
/// archivos de <see cref="SafeXml.MaxDocumentBytes"/> bytes.
/// </summary>
internal sealed class ProjectTestRunner(SandboxGatewayRegistry? gateway = null) : ITestRunner
{
    /// <summary>Máximo de informes de resultados por ejecución de pruebas.</summary>
    internal const int MaxResultFiles = 200;

    /// <summary>Bytes leídos por llamada (en base64 caben de sobra en el límite de 1 MiB de salida de un exec).</summary>
    internal const int ReadChunkBytes = 600_000;

    /// <summary>Máximo de bytes de <c>package.json</c> que se leen para detectar el perfil.</summary>
    private const int MaxPackageJsonBytes = 256 * 1024;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Marca de inicio de las pruebas dentro de <c>$CODENETIX_RESULTS</c>.</summary>
    internal const string StartMarker = ".start";

    private readonly DotnetTestRunner _dotnet = new();

    // --- Sin perfil: comportamiento .NET original --------------------------------------------------

    public Task<TestBaseline> CaptureBaselineAsync(ISandboxSession session, CancellationToken cancellationToken) =>
        _dotnet.CaptureBaselineAsync(session, cancellationToken);

    public Task<TestReport> RunAsync(ISandboxSession session, TestBaseline baseline, CancellationToken cancellationToken) =>
        _dotnet.RunAsync(session, baseline, cancellationToken);

    // --- Perfiles ------------------------------------------------------------------------------------

    public async Task<ProjectProfileResolution?> ResolveProfileAsync(ISandboxSession session, ProjectSettings? settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);

        var facts = await GatherFactsAsync(session, settings?.Workdir ?? ".", cancellationToken).ConfigureAwait(false);
        var resolution = ProjectProfileResolver.Resolve(settings, facts);
        if (resolution.Profile is { } profile)
        {
            // La salida de red del Sandbox pasa a ser la del perfil (registros de npm para node, NuGet para dotnet…).
            gateway?.SetProjectProfile(session.RunId, profile.Kind);
        }

        return resolution;
    }

    public async Task<TestBaseline> CaptureBaselineAsync(ISandboxSession session, ProjectProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(profile);
        if (ProjectProfileResolver.IsDefaultDotnet(profile))
        {
            return await _dotnet.CaptureBaselineAsync(session, cancellationToken).ConfigureAwait(false);
        }

        var resultsDir = NewResultsDirectory();
        using var wrapperHosts = OpenProfileStepHosts(session, profile);
        try
        {
            await PrepareProfileToolsAsync(session, profile, cancellationToken).ConfigureAwait(false);
            var nodeModules = await SnapshotTrackedNodeModulesAsync(session, cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var (label, command) in SetupCommands(profile))
                {
                    _ = gateway?.TakeBlockedTargets(session.RunId);
                    var setup = await RunStepAsync(session, profile, label, command, resultsDir, cancellationToken).ConfigureAwait(false);
                    if (setup.ExitCode != 0)
                    {
                        var hint = BlockedHint(session.RunId);
                        var reason = $"{label} falla antes del cambio (código {setup.ExitCode.ToString(CultureInfo.InvariantCulture)})";
                        return TestBaseline.Empty with { UnavailableReason = hint.Length == 0 ? reason : $"{reason}. {hint}" };
                    }
                }
            }
            finally
            {
                await RestoreTrackedNodeModulesAsync(session, nodeModules, cancellationToken).ConfigureAwait(false);
            }

            // Sin informe no hay nada que comparar: las pruebas de la línea base no se ejecutan.
            if (!profile.TestsCounted)
            {
                return TestBaseline.Empty;
            }

            await PrepareResultsDirectoryAsync(session, resultsDir, cancellationToken).ConfigureAwait(false);
            _ = await RunStepAsync(session, profile, "las pruebas", profile.Test, resultsDir, cancellationToken).ConfigureAwait(false);

            var parsed = await ReadResultsAsync(session, profile, resultsDir, cancellationToken).ConfigureAwait(false);
            return parsed.Count == 0 ? TestBaseline.Empty : TestOutcomes.ToBaseline(TestOutcomes.Merge(parsed));
        }
        finally
        {
            await CleanupAsync(session, resultsDir).ConfigureAwait(false);
        }
    }

    public async Task<TestReport> RunAsync(ISandboxSession session, ProjectProfile profile, TestBaseline baseline, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(baseline);
        if (ProjectProfileResolver.IsDefaultDotnet(profile))
        {
            return await _dotnet.RunAsync(session, baseline, cancellationToken).ConfigureAwait(false);
        }

        var stopwatch = Stopwatch.StartNew();
        var resultsDir = NewResultsDirectory();
        using var wrapperHosts = OpenProfileStepHosts(session, profile);
        try
        {
            await PrepareProfileToolsAsync(session, profile, cancellationToken).ConfigureAwait(false);

            // Instalación y compilación en cada intento: el Programador puede haber cambiado dependencias.
            // Lo versionado bajo node_modules se guarda antes y se restaura después (npm ci lo borraría).
            var nodeModules = await SnapshotTrackedNodeModulesAsync(session, cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var (label, command) in SetupCommands(profile))
                {
                    _ = gateway?.TakeBlockedTargets(session.RunId);
                    var setup = await RunStepAsync(session, profile, label, command, resultsDir, cancellationToken).ConfigureAwait(false);
                    if (setup.ExitCode != 0)
                    {
                        stopwatch.Stop();
                        // El aviso de destinos bloqueados va al final: CombineOutput conserva la cola si recorta.
                        var output = DotnetTestRunner.CombineOutput(DotnetTestRunner.CombineOutput(setup.StdOut, setup.StdErr), BlockedHint(session.RunId));
                        return new TestReport(
                            BuildSucceeded: false,
                            TotalTests: 0,
                            PassedTests: 0,
                            FailedTests: 0,
                            SkippedTests: 0,
                            NewTests: [],
                            FailedTestCases: [],
                            Duration: stopwatch.Elapsed,
                            BuildOutput: DotnetTestRunner.CombineOutput($"Ha fallado {label} ({command}) con código {setup.ExitCode.ToString(CultureInfo.InvariantCulture)}:", output))
                        {
                            TestsCounted = profile.TestsCounted,
                        };
                    }
                }
            }
            finally
            {
                await RestoreTrackedNodeModulesAsync(session, nodeModules, cancellationToken).ConfigureAwait(false);
            }

            await PrepareResultsDirectoryAsync(session, resultsDir, cancellationToken).ConfigureAwait(false);
            _ = gateway?.TakeBlockedTargets(session.RunId);
            var test = await RunStepAsync(session, profile, "las pruebas", profile.Test, resultsDir, cancellationToken).ConfigureAwait(false);
            var testOutput = DotnetTestRunner.CombineOutput(test.StdOut, test.StdErr);
            if (test.ExitCode != 0)
            {
                // Gradle o Maven pueden descargar dependencias en la propia fase de pruebas.
                testOutput = DotnetTestRunner.CombineOutput(testOutput, BlockedHint(session.RunId));
            }

            if (!profile.TestsCounted)
            {
                // Sin informe: decide el código de salida y no hay tests nuevos medibles (evidencia débil).
                stopwatch.Stop();
                var failed = test.ExitCode != 0;
                return new TestReport(
                    BuildSucceeded: true,
                    TotalTests: failed ? 1 : 0,
                    PassedTests: 0,
                    FailedTests: failed ? 1 : 0,
                    SkippedTests: 0,
                    NewTests: [],
                    FailedTestCases: failed
                        ? [new TestCaseResult(profile.Test, TestOutcomes.FailedOutcome, string.IsNullOrWhiteSpace(testOutput) ? $"las pruebas terminaron con código {test.ExitCode.ToString(CultureInfo.InvariantCulture)}" : testOutput)]
                        : [],
                    Duration: stopwatch.Elapsed,
                    BuildOutput: failed ? testOutput : null)
                {
                    TestsCounted = false,
                };
            }

            var parsed = await ReadResultsAsync(session, profile, resultsDir, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            if (parsed.Count == 0 && ProjectProfileResolver.IsMtpTestCommand(profile.Test))
            {
                if (test.ExitCode == ProjectProfileResolver.MtpZeroTestsExitCode)
                {
                    // MTP sale con 8 cuando no ejecuta ningún test: no es un fallo, pero tampoco hay evidencia.
                    return new TestReport(
                        BuildSucceeded: true,
                        TotalTests: 0,
                        PassedTests: 0,
                        FailedTests: 0,
                        SkippedTests: 0,
                        NewTests: [],
                        FailedTestCases: [],
                        Duration: stopwatch.Elapsed);
                }

                if (test.ExitCode == ProjectProfileResolver.MtpInvalidOptionsExitCode)
                {
                    var message = DotnetTestRunner.CombineOutput(testOutput, ProjectProfileResolver.MtpNoReportMessage);
                    var noReporter = new TestReport(
                        BuildSucceeded: true,
                        TotalTests: 0,
                        PassedTests: 0,
                        FailedTests: 0,
                        SkippedTests: 0,
                        NewTests: [],
                        FailedTestCases: [],
                        Duration: stopwatch.Elapsed,
                        BuildOutput: message);
                    return TestOutcomes.WithCrashFailure(noReporter, test.ExitCode, profile.Test, message);
                }
            }

            if (parsed.Count == 0)
            {
                var missing = $"No se encontró ningún informe de resultados en '{profile.TestResults}'.";
                var empty = new TestReport(
                    BuildSucceeded: true,
                    TotalTests: 0,
                    PassedTests: 0,
                    FailedTests: 0,
                    SkippedTests: 0,
                    NewTests: [],
                    FailedTestCases: [],
                    Duration: stopwatch.Elapsed,
                    BuildOutput: DotnetTestRunner.CombineOutput(missing, testOutput));
                return TestOutcomes.WithCrashFailure(empty, test.ExitCode, profile.Test, DotnetTestRunner.CombineOutput(missing, testOutput));
            }

            var report = TestOutcomes.ToReport(TestOutcomes.Merge(parsed), baseline, stopwatch.Elapsed);
            return TestOutcomes.WithCrashFailure(report, test.ExitCode, profile.Test, testOutput);
        }
        finally
        {
            await CleanupAsync(session, resultsDir).ConfigureAwait(false);
        }
    }

    // --- Comandos ------------------------------------------------------------------------------------

    /// <summary>Ruta absoluta de <c>workdir</c> dentro del Sandbox.</summary>
    internal static string WorkdirPath(string workdir) =>
        workdir is "." or "" ? SandboxManager.WorkspacePath : $"{SandboxManager.WorkspacePath}/{workdir.Trim('/')}";

    private static IEnumerable<(string Label, string Command)> SetupCommands(ProjectProfile profile)
    {
        if (profile.Install is { } install)
        {
            yield return ("la instalación", install);
        }

        if (profile.Build is { } build)
        {
            yield return ("la compilación", build);
        }
    }

    /// <summary>
    /// Historia 9.3: si el perfil es <c>java</c> y el commit base trae un Gradle Wrapper en <c>workdir</c>, abre
    /// <see cref="SandboxOptions.GradleWrapperDownloadHosts"/> solo para esta Ejecución y solo mientras CodeNetix ejecuta
    /// la instalación, la compilación y las pruebas (el lease se libera al terminar; durante la sesión del agente que
    /// programa siguen cerrados). En otro caso no abre nada.
    /// </summary>
    internal IDisposable OpenProfileStepHosts(ISandboxSession session, ProjectProfile profile) =>
        gateway is not null
        && profile.Kind == ProjectProfileKind.Java
        && session is SandboxSession sandbox
        && sandbox.BaseFacts.HasGradleWrapperIn(profile.Workdir)
            ? gateway.AllowTemporarily(session.RunId, SandboxOptions.GradleWrapperDownloadHosts)
            : NoHosts.Instance;

    private static Task<string?> SnapshotTrackedNodeModulesAsync(ISandboxSession session, CancellationToken cancellationToken) =>
        session is SandboxSession sandbox ? sandbox.SnapshotTrackedNodeModulesAsync(cancellationToken) : Task.FromResult<string?>(null);

    private static async Task RestoreTrackedNodeModulesAsync(ISandboxSession session, string? snapshot, CancellationToken cancellationToken)
    {
        if (snapshot is not null && session is SandboxSession sandbox)
        {
            await sandbox.RestoreTrackedNodeModulesAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class NoHosts : IDisposable
    {
        public static readonly NoHosts Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Historia 9.3: para <c>java</c>, vuelve a ejecutar el punto de entrada de la imagen, que escribe
    /// <c>~/.m2/settings.xml</c> con el proxy si falta (p. ej. si el agente lo ha borrado). De mejor esfuerzo: con una
    /// imagen antigua, sin ese script, no hace nada.
    /// </summary>
    private static async Task PrepareProfileToolsAsync(ISandboxSession session, ProjectProfile profile, CancellationToken cancellationToken)
    {
        if (profile.Kind != ProjectProfileKind.Java)
        {
            return;
        }

        _ = await session.ExecAsync(new SandboxCommand(SandboxEntrypoint, ["true"]) { Timeout = ProbeTimeout }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Punto de entrada de la imagen del Sandbox (<c>docker/sandbox-entrypoint.sh</c>).</summary>
    internal const string SandboxEntrypoint = "codenetix-sandbox-entrypoint";

    private static string NewResultsDirectory() => $"/tmp/codenetix-results-{Guid.NewGuid():N}";

    /// <summary>
    /// Aviso en español con los destinos que el proxy ha bloqueado durante el último paso (historia 9.3), o cadena vacía.
    /// Sirve para que un fallo de instalación por un registro privado diga qué host falta y cómo abrirlo.
    /// </summary>
    private string BlockedHint(Guid runId)
    {
        var blocked = gateway?.TakeBlockedTargets(runId) ?? [];
        return blocked.Count == 0
            ? string.Empty
            : BlockedHintFor(blocked);
    }

    internal static string BlockedHintFor(IReadOnlyList<string> blocked) =>
        $"El proxy del Sandbox ha bloqueado la salida a {string.Join(", ", blocked)}. Si el proyecto lo necesita, comprueba "
        + $"que es un registro legítimo antes de añadirlo a {NuGetConnectProxy.ExtraAllowedHostsVariable} (host:puerto, separados por comas).";

    /// <summary>Ejecuta <paramref name="command"/> con <c>sh -c</c> en <c>workdir</c>; un timeout es un error del Sandbox.</summary>
    private static async Task<SandboxExecResult> RunStepAsync(
        ISandboxSession session,
        ProjectProfile profile,
        string label,
        string command,
        string resultsDir,
        CancellationToken cancellationToken)
    {
        var exec = new SandboxCommand("sh", ["-c", command])
        {
            WorkingDirectory = WorkdirPath(profile.Workdir),
            Timeout = TimeSpan.FromMinutes(profile.TimeoutMinutes),
            Environment = ImmutableDictionary<string, string>.Empty
                .Add(ProjectProfileResolver.ResultsVariable, resultsDir)
                .Add("CI", "true"),
        };

        var result = await session.ExecAsync(exec, cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new SandboxUnavailableException(
                $"{label} ({command}) agotó el tiempo máximo en el Sandbox ({profile.TimeoutMinutes.ToString(CultureInfo.InvariantCulture)} min)");
        }

        return result;
    }

    private static async Task PrepareResultsDirectoryAsync(ISandboxSession session, string resultsDir, CancellationToken cancellationToken)
    {
        var result = await session.ExecAsync(
            // .start marca el comienzo de las pruebas: solo se leen informes posteriores (find -newer), así un glob
            // relativo a workdir (Surefire, Gradle…) nunca lee XML de la línea base ni de intentos anteriores.
            new SandboxCommand("sh", ["-c", "rm -rf -- \"$1\" && mkdir -p -- \"$1\" && touch -- \"$1/" + StartMarker + "\"", "sh", resultsDir])
            {
                Timeout = ProbeTimeout,
            },
            cancellationToken).ConfigureAwait(false);
        if (result.TimedOut || result.ExitCode != 0)
        {
            throw new SandboxUnavailableException("no se pudo preparar la carpeta de resultados en el Sandbox");
        }
    }

    private static async Task CleanupAsync(ISandboxSession session, string resultsDir)
    {
        try
        {
            await session.ExecAsync(new SandboxCommand("rm", ["-rf", resultsDir]) { Timeout = ProbeTimeout }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SandboxUnavailableException or OperationCanceledException)
        {
            // Limpieza de mejor esfuerzo.
        }
    }

    // --- Detección -----------------------------------------------------------------------------------

    /// <summary>Reúne dentro del Sandbox lo necesario para resolver el perfil (archivos de <c>workdir</c> y herramientas).</summary>
    private static async Task<ProjectFacts> GatherFactsAsync(ISandboxSession session, string workdir, CancellationToken cancellationToken)
    {
        var path = WorkdirPath(workdir);
        var tools = await ProbeAsync(
            session,
            new SandboxCommand("sh", ["-c", "for t in \"$@\"; do command -v \"$t\" >/dev/null 2>&1 && echo \"$t\"; done", "sh", .. ProjectProfileResolver.ProbedTools]),
            cancellationToken).ConfigureAwait(false);
        var toolSet = Lines(tools.StdOut).ToHashSet(StringComparer.Ordinal);

        // cd -P resuelve enlaces simbólicos: workdir tiene que seguir dentro de /workspace.
        var listing = await ProbeAsync(
            session,
            new SandboxCommand("sh", ["-c", "cd -P -- \"$1\" 2>/dev/null || exit 3; case \"$(pwd -P)\" in /workspace|/workspace/*) ;; *) exit 4;; esac; ls -A1", "sh", path]),
            cancellationToken).ConfigureAwait(false);
        var status = listing.ExitCode switch
        {
            0 => WorkdirStatus.Ok,
            3 => WorkdirStatus.Missing,
            4 => WorkdirStatus.OutsideWorkspace,
            _ => throw new SandboxUnavailableException($"no se pudo listar '{path}' en el Sandbox (código {listing.ExitCode.ToString(CultureInfo.InvariantCulture)})"),
        };
        var files = Lines(listing.StdOut).ToHashSet(StringComparer.Ordinal);

        string? packageJson = null;
        string? yarnLockHead = null;
        if (status == WorkdirStatus.Ok && files.Contains("package.json"))
        {
            packageJson = (await ProbeAsync(session, HeadCommand(path, "package.json", MaxPackageJsonBytes), cancellationToken).ConfigureAwait(false)).StdOut;
        }

        if (status == WorkdirStatus.Ok && files.Contains("yarn.lock"))
        {
            yarnLockHead = (await ProbeAsync(session, HeadCommand(path, "yarn.lock", 512), cancellationToken).ConfigureAwait(false)).StdOut;
        }

        var globalJsons = new List<string>();
        var testPackages = new HashSet<string>(StringComparer.Ordinal);
        if (status == WorkdirStatus.Ok && ProjectProfileResolver.HasDotnetFiles(files))
        {
            // global.json de la raíz y de workdir: decide si las pruebas usan Microsoft.Testing.Platform.
            foreach (var directory in path == SandboxManager.WorkspacePath ? [path] : new[] { SandboxManager.WorkspacePath, path })
            {
                var global = await ProbeAsync(session, HeadCommand(directory, "global.json", MaxPackageJsonBytes), cancellationToken).ConfigureAwait(false);
                if (global.ExitCode == 0 && !string.IsNullOrWhiteSpace(global.StdOut))
                {
                    globalJsons.Add(global.StdOut);
                }
            }

            if (ProjectProfileResolver.IsMtpRepo(globalJsons))
            {
                // Paquetes de pruebas referenciados (solo se leen archivos del repositorio, dentro del Sandbox).
                var packages = await ProbeAsync(
                    session,
                    new SandboxCommand("sh", [
                        "-c",
                        "{ find \"$1\" \\( -name node_modules -o -name .git -o -name bin -o -name obj \\) -prune -o -type f \\( -name '*.csproj' -o -name Directory.Packages.props -o -name Directory.Build.props \\) -print0; "
                        + "[ \"$1\" = \"$2\" ] || find \"$2\" -maxdepth 1 -type f \\( -name Directory.Packages.props -o -name Directory.Build.props \\) -print0; } 2>/dev/null "
                        + "| xargs -0 -r grep -hioE 'xunit\\.v3|Microsoft\\.Testing\\.Extensions\\.TrxReport|MSTest' 2>/dev/null | tr 'A-Z' 'a-z' | sort -u; exit 0",
                        "sh",
                        path,
                        SandboxManager.WorkspacePath,
                    ]),
                    cancellationToken).ConfigureAwait(false);
                testPackages.UnionWith(Lines(packages.StdOut));
            }
        }

        return new ProjectFacts(status, files, packageJson, yarnLockHead, toolSet)
        {
            GlobalJsons = globalJsons,
            DotnetTestPackages = testPackages,
        };
    }

    private static SandboxCommand HeadCommand(string directory, string file, int bytes) =>
        new("head", ["-c", bytes.ToString(CultureInfo.InvariantCulture), "--", $"{directory}/{file}"]) { Timeout = ProbeTimeout };

    private static async Task<SandboxExecResult> ProbeAsync(ISandboxSession session, SandboxCommand command, CancellationToken cancellationToken)
    {
        var result = await session.ExecAsync(command with { Timeout = ProbeTimeout }, cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new SandboxUnavailableException("la detección del perfil de proyecto agotó el tiempo máximo en el Sandbox");
        }

        return result;
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // --- Informes ------------------------------------------------------------------------------------

    private static async Task<List<ParsedTestRun>> ReadResultsAsync(
        ISandboxSession session,
        ProjectProfile profile,
        string resultsDir,
        CancellationToken cancellationToken)
    {
        ResultGlob glob;
        try
        {
            glob = ResultGlob.Create(profile.TestResults!, WorkdirPath(profile.Workdir), resultsDir);
        }
        catch (FormatException ex)
        {
            throw new SandboxUnavailableException(ex.Message, ex);
        }

        var listing = await ProbeAsync(
            session,
            new SandboxCommand("sh", [
                "-c",
                // Filtra en el propio find por el nombre del archivo (último segmento del glob) y por fecha: solo lo
                // escrito tras .start. Así la lista no crece con todo el árbol de un proyecto mediano.
                "[ -d \"$1\" ] || exit 0; find \"$1\" \\( -name node_modules -o -name .git \\) -prune -o -type f -name \"$2\" -newer \"$3\" -printf '%s\\t%p\\n'",
                "sh",
                glob.BaseDirectory,
                glob.FileNamePattern,
                $"{resultsDir}/{StartMarker}",
            ]),
            cancellationToken).ConfigureAwait(false);
        if (listing.ExitCode != 0 || listing.Truncated)
        {
            throw new SandboxUnavailableException($"no se pudieron listar los informes de resultados ('{profile.TestResults}')");
        }

        var files = new List<(long Size, string Path)>();
        foreach (var line in Lines(listing.StdOut))
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            if (tab <= 0 || !long.TryParse(line.AsSpan(0, tab), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            {
                continue;
            }

            var filePath = line[(tab + 1)..];
            if (glob.IsMatch(filePath))
            {
                files.Add((size, filePath));
            }
        }

        if (files.Count > MaxResultFiles)
        {
            throw new SandboxUnavailableException($"hay {files.Count.ToString(CultureInfo.InvariantCulture)} informes de resultados en '{profile.TestResults}' (máximo {MaxResultFiles.ToString(CultureInfo.InvariantCulture)})");
        }

        var parsed = new List<ParsedTestRun>(files.Count);
        foreach (var (size, filePath) in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            if (size > SafeXml.MaxDocumentBytes)
            {
                throw new SandboxUnavailableException($"el informe de resultados '{filePath}' supera {SafeXml.MaxDocumentBytes / (1024 * 1024)} MB");
            }

            if (size == 0)
            {
                continue;
            }

            var content = await ReadFileAsync(session, filePath, size, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            try
            {
                parsed.Add(Parse(content, profile.TestFormat));
            }
            catch (FormatException ex)
            {
                throw new SandboxUnavailableException($"no se pudo leer el informe de resultados '{filePath}': {ex.Message}", ex);
            }
        }

        return parsed;
    }

    /// <summary>Lee <paramref name="filePath"/> en trozos codificados en base64 (la salida de un exec está limitada a 1 MiB).</summary>
    private static async Task<string> ReadFileAsync(ISandboxSession session, string filePath, long size, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream((int)Math.Min(size, SafeXml.MaxDocumentBytes));
        for (long offset = 0; offset < size; offset += ReadChunkBytes)
        {
            var command = new SandboxCommand("sh", [
                "-c",
                "tail -c +\"$2\" -- \"$1\" | head -c \"$3\" | base64 -w 0",
                "sh",
                filePath,
                (offset + 1).ToString(CultureInfo.InvariantCulture),
                ReadChunkBytes.ToString(CultureInfo.InvariantCulture),
            ]);
            var result = await ProbeAsync(session, command, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.Truncated)
            {
                throw new SandboxUnavailableException($"no se pudo leer el informe de resultados '{filePath}'");
            }

            byte[] chunk;
            try
            {
                chunk = Convert.FromBase64String(result.StdOut.Trim());
            }
            catch (FormatException ex)
            {
                throw new SandboxUnavailableException($"no se pudo leer el informe de resultados '{filePath}'", ex);
            }

            if (chunk.Length == 0)
            {
                break;
            }

            buffer.Write(chunk);
            if (buffer.Length > SafeXml.MaxDocumentBytes)
            {
                throw new SandboxUnavailableException($"el informe de resultados '{filePath}' supera {SafeXml.MaxDocumentBytes / (1024 * 1024)} MB");
            }
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lee un informe en <paramref name="format"/> o, si es <c>null</c>, en el formato que indique su contenido.</summary>
    internal static ParsedTestRun Parse(string content, TestResultFormat? format) =>
        (format ?? Sniff(content)) switch
        {
            TestResultFormat.Trx => TrxParser.Parse(content),
            TestResultFormat.JestJson => JestJsonParser.Parse(content),
            _ => JUnitParser.Parse(content),
        };

    /// <summary><c>{</c> → Jest JSON; raíz <c>&lt;TestRun</c> → TRX; cualquier otro XML → JUnit.</summary>
    internal static TestResultFormat Sniff(string content)
    {
        var trimmed = content.AsSpan().TrimStart().TrimStart('﻿');
        if (trimmed.StartsWith("{"))
        {
            return TestResultFormat.JestJson;
        }

        return trimmed.Contains("<TestRun", StringComparison.Ordinal) && !trimmed.Contains("<testsuite", StringComparison.Ordinal)
            ? TestResultFormat.Trx
            : TestResultFormat.Junit;
    }
}
