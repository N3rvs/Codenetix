using System.Text.Json;
using CodeNetix.Contracts;

namespace CodeNetix.Sandbox.Testing;

/// <summary>
/// Lo que el Sandbox sabe del proyecto para resolver su perfil (historia 9.2), reunido dentro del contenedor.
/// </summary>
/// <param name="WorkdirStatus">Si <c>workdir</c> existe y está dentro de <c>/workspace</c>.</param>
/// <param name="Files">Nombres de archivos y carpetas del primer nivel de <c>workdir</c>.</param>
/// <param name="PackageJson">Contenido de <c>package.json</c> (recortado), o <c>null</c>.</param>
/// <param name="YarnLockHead">Primeros bytes de <c>yarn.lock</c>, o <c>null</c>.</param>
/// <param name="Tools">Herramientas presentes en el <c>PATH</c> de la imagen.</param>
internal sealed record ProjectFacts(
    WorkdirStatus WorkdirStatus,
    IReadOnlySet<string> Files,
    string? PackageJson,
    string? YarnLockHead,
    IReadOnlySet<string> Tools)
{
    /// <summary>Contenido de los <c>global.json</c> de la raíz del repositorio y de <c>workdir</c> (recortados).</summary>
    public IReadOnlyList<string> GlobalJsons { get; init; } = [];

    /// <summary>
    /// Paquetes de pruebas .NET que aparecen en los <c>csproj</c>, <c>Directory.Packages.props</c> y
    /// <c>Directory.Build.props</c>, en minúsculas (<c>xunit.v3</c>, <c>mstest</c>, <c>microsoft.testing.extensions.trxreport</c>).
    /// </summary>
    public IReadOnlySet<string> DotnetTestPackages { get; init; } = new HashSet<string>(StringComparer.Ordinal);
}

internal enum WorkdirStatus
{
    Ok,
    Missing,
    OutsideWorkspace,
}

/// <summary>
/// Resolución pura del perfil de proyecto (historia 9.2): la sección <c>project</c> de <c>codenetix.yml</c> manda y lo que
/// falta se detecta sobre <c>workdir</c>, en este orden: dotnet (<c>*.sln</c>, <c>*.slnx</c>, <c>*.csproj</c>), node
/// (<c>package.json</c>), python (<c>pyproject.toml</c>, <c>setup.py</c>, <c>requirements*.txt</c>) y java
/// (<c>pom.xml</c>, <c>build.gradle(.kts)</c>). Los comandos se ejecutarán con <c>sh -c</c> dentro del Sandbox.
/// </summary>
internal static class ProjectProfileResolver
{
    public const string NoTestMessage =
        "No sé cómo probar este proyecto: añade `project.test` en codenetix.yml (ver documentación)";

    /// <summary>Carpeta de resultados (variable de entorno de cada comando).</summary>
    public const string ResultsVariable = "CODENETIX_RESULTS";

    /// <summary>Comandos .NET por defecto: los mismos que <see cref="DotnetTestRunner"/> (artefactos fuera de <c>/workspace</c>).</summary>
    public const string DotnetBuild =
        "dotnet build --nologo -v minimal -p:UseArtifactsOutput=true -p:ArtifactsPath=" + DotnetTestRunner.ArtifactsPath;

    private const string DotnetTestPrefix =
        "dotnet test --no-build --nologo -p:UseArtifactsOutput=true -p:ArtifactsPath=" + DotnetTestRunner.ArtifactsPath
        + " --results-directory \"$CODENETIX_RESULTS\" ";

    public const string DotnetTest = DotnetTestPrefix + "--logger trx";

    /// <summary>Valor de <c>test.runner</c> en <c>global.json</c> que activa Microsoft.Testing.Platform.</summary>
    public const string MtpRunner = "Microsoft.Testing.Platform";

    /// <summary>Opción de informe TRX de xunit.v3 en Microsoft.Testing.Platform.</summary>
    public const string MtpXunitTrxOption = "--report-xunit-trx";

    /// <summary>Opción de informe TRX de la extensión Microsoft.Testing.Extensions.TrxReport (incluida en MSTest).</summary>
    public const string MtpTrxOption = "--report-trx";

    /// <summary>Código de salida de Microsoft.Testing.Platform cuando no se ha ejecutado ningún test.</summary>
    public const int MtpZeroTestsExitCode = 8;

    /// <summary>Código de salida de Microsoft.Testing.Platform por un fallo de arranque o de opciones (p. ej. falta el reportero TRX).</summary>
    public const int MtpInvalidOptionsExitCode = 5;

    public const string MtpNoReportMessage =
        "El proyecto usa Microsoft.Testing.Platform y no ha producido ningún informe TRX: necesita un reportero TRX "
        + "(el paquete Microsoft.Testing.Extensions.TrxReport, o el de su framework de pruebas). También puedes "
        + "indicar `project.test` y `test_results` en codenetix.yml.";

    /// <summary>Comando de pruebas de Microsoft.Testing.Platform con <paramref name="reportOption"/>.</summary>
    public static string DotnetTestMtp(string reportOption) => DotnetTestPrefix + reportOption;

    /// <summary><c>true</c> si <paramref name="testCommand"/> es un comando de pruebas MTP generado por CodeNetix.</summary>
    public static bool IsMtpTestCommand(string testCommand) =>
        testCommand.StartsWith(DotnetTestPrefix, StringComparison.Ordinal) && !testCommand.EndsWith("--logger trx", StringComparison.Ordinal);

    /// <summary><c>true</c> si algún <c>global.json</c> declara <c>test.runner</c> = Microsoft.Testing.Platform (sin distinguir mayúsculas).</summary>
    public static bool IsMtpRepo(IEnumerable<string> globalJsons)
    {
        foreach (var json in globalJsons)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(
                    json.TrimStart('﻿'),
                    new JsonDocumentOptions { MaxDepth = 16, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("test", out var test)
                    && test.ValueKind == JsonValueKind.Object
                    && test.TryGetProperty("runner", out var runner)
                    && runner.ValueKind == JsonValueKind.String
                    && string.Equals(runner.GetString()?.Trim(), MtpRunner, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // global.json mal formado: no activa MTP.
            }
        }

        return false;
    }

    /// <summary>Comando de pruebas .NET para <paramref name="facts"/>: VSTest (<c>--logger trx</c>) o MTP con el reportero que corresponde.</summary>
    internal static string DotnetTestFor(ProjectFacts facts)
    {
        if (!IsMtpRepo(facts.GlobalJsons))
        {
            return DotnetTest;
        }

        return DotnetTestMtp(facts.DotnetTestPackages.Contains("xunit.v3") ? MtpXunitTrxOption : MtpTrxOption);
    }

    /// <summary><c>true</c> si <paramref name="files"/> parece un proyecto .NET (solución o csproj).</summary>
    internal static bool HasDotnetFiles(IEnumerable<string> files) =>
        files.Any(f => HasExtension(f, ".sln") || HasExtension(f, ".slnx") || HasExtension(f, ".csproj"));

    public const string DotnetResults = "$CODENETIX_RESULTS/**/*.trx";

    /// <summary>Venv de Python fuera de <c>/workspace</c> (no ensucia el diff).</summary>
    public const string PythonVenv = "/tmp/codenetix-venv";

    /// <summary>Caché de proyecto de Gradle (<c>--project-cache-dir</c>) fuera de <c>/workspace</c> (historia 9.3).</summary>
    public const string GradleProjectCacheDir = "/tmp/gradle-project";

    /// <summary>Herramientas que se buscan en la imagen.</summary>
    public static readonly IReadOnlyList<string> ProbedTools =
        ["dotnet", "node", "npm", "npx", "corepack", "python3", "uv", "poetry", "java", "mvn", "gradle"];

    private const string NpmInitTestScript = "echo \"Error: no test specified\" && exit 1";

    /// <summary>Perfil .NET por defecto: el comportamiento original de CodeNetix, sin ningún cambio.</summary>
    public static ProjectProfile DotnetDefault(ProjectProfileOrigin origin) =>
        new(ProjectProfileKind.Dotnet, origin, ".", null, DotnetBuild, DotnetTest, DotnetResults, TestResultFormat.Trx);

    /// <summary><c>true</c> si <paramref name="profile"/> es exactamente el perfil .NET por defecto (sin comandos propios).</summary>
    public static bool IsDefaultDotnet(ProjectProfile profile) =>
        profile == DotnetDefault(profile.Origin);

    public static ProjectProfileResolution Resolve(ProjectSettings? settings, ProjectFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var workdir = settings?.Workdir ?? ".";
        switch (facts.WorkdirStatus)
        {
            case WorkdirStatus.Missing:
                return ProjectProfileResolution.ConfigurationError($"codenetix.yml: project.workdir '{workdir}' no existe en el repositorio");
            case WorkdirStatus.OutsideWorkspace:
                return ProjectProfileResolution.ConfigurationError($"codenetix.yml: project.workdir '{workdir}' sale del repositorio");
        }

        var origin = settings?.Profile is null ? ProjectProfileOrigin.Detected : ProjectProfileOrigin.Config;

        // Con project.test y sin project.profile, el perfil es custom: no se detecta nada (ni instalación ni compilación
        // por defecto), se ejecuta exactamente lo que dice la configuración.
        var kind = settings?.Profile
            ?? (settings?.Test is not null ? ProjectProfileKind.Custom : Detect(facts));
        if (settings?.Profile is null && settings?.Test is not null)
        {
            origin = ProjectProfileOrigin.Config;
        }

        if (kind is null)
        {
            return ProjectProfileResolution.ConfigurationError(NoTestMessage);
        }

        var defaults = DefaultsFor(kind.Value, facts);
        if (defaults.MissingTool is { } toolError)
        {
            return ProjectProfileResolution.Unsupported(toolError);
        }

        string? test;
        string? results;
        TestResultFormat? format;
        if (settings?.Test is { } customTest)
        {
            // Comando propio: solo hay informe si la configuración dice dónde está.
            test = customTest;
            results = settings.TestResults;
            format = settings.TestFormat;
        }
        else
        {
            test = defaults.Test;
            results = settings?.TestResults ?? defaults.TestResults;
            format = settings?.TestFormat ?? (settings?.TestResults is null ? defaults.Format : null);
        }

        if (test is null)
        {
            return ProjectProfileResolution.ConfigurationError(NoTestMessage);
        }

        if (results is null)
        {
            format = null;
        }

        var timeout = settings?.TimeoutMinutes ?? ProjectProfile.DefaultTimeoutMinutes;
        return ProjectProfileResolution.Resolved(new ProjectProfile(
            kind.Value,
            origin,
            workdir,
            settings?.Install ?? defaults.Install,
            settings?.Build ?? defaults.Build,
            test,
            results,
            format,
            timeout));
    }

    /// <summary>Detección en orden: dotnet, node, python, java; <c>null</c> si nada encaja.</summary>
    internal static ProjectProfileKind? Detect(ProjectFacts facts)
    {
        var files = facts.Files;
        if (files.Any(f => HasExtension(f, ".sln") || HasExtension(f, ".slnx") || HasExtension(f, ".csproj")))
        {
            return ProjectProfileKind.Dotnet;
        }

        if (files.Contains("package.json"))
        {
            return ProjectProfileKind.Node;
        }

        if (files.Contains("pyproject.toml") || files.Contains("setup.py") || files.Any(IsRequirementsFile))
        {
            return ProjectProfileKind.Python;
        }

        if (files.Contains("pom.xml") || files.Contains("build.gradle") || files.Contains("build.gradle.kts"))
        {
            return ProjectProfileKind.Java;
        }

        return null;
    }

    private sealed record ProfileDefaults(
        string? Install,
        string? Build,
        string? Test,
        string? TestResults,
        TestResultFormat? Format,
        string? MissingTool = null);

    private static ProfileDefaults DefaultsFor(ProjectProfileKind kind, ProjectFacts facts) => kind switch
    {
        ProjectProfileKind.Dotnet => new ProfileDefaults(null, DotnetBuild, DotnetTestFor(facts), DotnetResults, TestResultFormat.Trx,
            Missing(facts, ".NET", "dotnet")),
        ProjectProfileKind.Node => NodeDefaults(facts),
        ProjectProfileKind.Python => PythonDefaults(facts),
        ProjectProfileKind.Java => JavaDefaults(facts),
        _ => new ProfileDefaults(null, null, null, null, null),
    };

    // --- Node -----------------------------------------------------------------------------------

    private static ProfileDefaults NodeDefaults(ProjectFacts facts)
    {
        var package = ReadPackageJson(facts.PackageJson);
        var files = facts.Files;

        string install;
        string exec;
        string? build;
        string testScript;
        if (files.Contains("pnpm-lock.yaml"))
        {
            install = "corepack pnpm install --frozen-lockfile";
            exec = "corepack pnpm exec";
            build = "corepack pnpm run --if-present build";
            testScript = "corepack pnpm test";
        }
        else if (files.Contains("yarn.lock"))
        {
            var classic = IsYarnClassic(facts.YarnLockHead, package.PackageManager);
            install = classic ? "corepack yarn install --frozen-lockfile" : "corepack yarn install --immutable";
            exec = "corepack yarn";
            build = package.Scripts.ContainsKey("build") ? "corepack yarn run build" : null;
            testScript = "corepack yarn test";
        }
        else
        {
            install = files.Contains("package-lock.json") ? "npm ci" : "npm install";
            exec = "npx --no";
            build = "npm run build --if-present";
            testScript = "npm test";
        }

        var missing = Missing(facts, "Node", "node", "npm")
            ?? (install.StartsWith("corepack ", StringComparison.Ordinal) ? Missing(facts, "Node", "corepack") : null);

        if (package.Dependencies.Contains("vitest"))
        {
            return new ProfileDefaults(install, build,
                $"{exec} vitest run --reporter=junit --outputFile=\"$CODENETIX_RESULTS/vitest.xml\"",
                "$CODENETIX_RESULTS/vitest.xml", TestResultFormat.Junit, missing);
        }

        if (package.Dependencies.Contains("jest"))
        {
            return new ProfileDefaults(install, build,
                $"{exec} jest --ci --json --outputFile=\"$CODENETIX_RESULTS/jest.json\"",
                "$CODENETIX_RESULTS/jest.json", TestResultFormat.JestJson, missing);
        }

        if (package.Scripts.TryGetValue("test", out var script)
            && !string.IsNullOrWhiteSpace(script)
            && !string.Equals(script.Trim(), NpmInitTestScript, StringComparison.Ordinal))
        {
            // Script de pruebas sin framework conocido: sin informe, se decide por el código de salida.
            return new ProfileDefaults(install, build, testScript, null, null, missing);
        }

        return new ProfileDefaults(install, build, null, null, null, missing);
    }

    /// <summary>yarn 1 (classic) si el lockfile es el v1 o <c>packageManager</c> pide <c>yarn@1</c>.</summary>
    internal static bool IsYarnClassic(string? yarnLockHead, string? packageManager)
    {
        if (packageManager is { } pm && pm.StartsWith("yarn@", StringComparison.Ordinal))
        {
            return pm.StartsWith("yarn@1.", StringComparison.Ordinal);
        }

        if (yarnLockHead is null)
        {
            return true;
        }

        return yarnLockHead.Contains("yarn lockfile v1", StringComparison.Ordinal)
            || !yarnLockHead.Contains("__metadata:", StringComparison.Ordinal);
    }

    private sealed record PackageInfo(IReadOnlySet<string> Dependencies, IReadOnlyDictionary<string, string> Scripts, string? PackageManager);

    /// <summary>Lee <c>package.json</c> con tolerancia: un archivo ilegible equivale a uno vacío.</summary>
    private static PackageInfo ReadPackageJson(string? json)
    {
        var dependencies = new HashSet<string>(StringComparer.Ordinal);
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        string? packageManager = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return new PackageInfo(dependencies, scripts, null);
        }

        try
        {
            using var document = JsonDocument.Parse(json.TrimStart('﻿'), new JsonDocumentOptions { MaxDepth = 32, AllowTrailingCommas = true });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new PackageInfo(dependencies, scripts, null);
            }

            foreach (var section in new[] { "dependencies", "devDependencies" })
            {
                if (root.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
                {
                    foreach (var dep in deps.EnumerateObject())
                    {
                        dependencies.Add(dep.Name);
                    }
                }
            }

            if (root.TryGetProperty("scripts", out var scriptsElement) && scriptsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in scriptsElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.String)
                    {
                        scripts[entry.Name] = entry.Value.GetString()!;
                    }
                }
            }

            if (root.TryGetProperty("packageManager", out var pm) && pm.ValueKind == JsonValueKind.String)
            {
                packageManager = pm.GetString();
            }
        }
        catch (JsonException)
        {
            // package.json mal formado: se detecta como node sin dependencias; la instalación dará el error real.
        }

        return new PackageInfo(dependencies, scripts, packageManager);
    }

    // --- Python ---------------------------------------------------------------------------------

    private static ProfileDefaults PythonDefaults(ProjectFacts facts)
    {
        var files = facts.Files;
        const string Test = "python -m pytest --junitxml=\"$CODENETIX_RESULTS/pytest.xml\"";
        const string Results = "$CODENETIX_RESULTS/pytest.xml";
        const string Activate = ". " + PythonVenv + "/bin/activate";

        if (files.Contains("uv.lock"))
        {
            return new ProfileDefaults(
                $"UV_PROJECT_ENVIRONMENT={PythonVenv} uv sync --frozen && {Activate} && (python -m pytest --version >/dev/null 2>&1 || uv pip install pytest)",
                null,
                $"{Activate} && {Test}",
                Results,
                TestResultFormat.Junit,
                Missing(facts, "Python", "python3", "uv"));
        }

        if (files.Contains("poetry.lock"))
        {
            const string Env = "POETRY_VIRTUALENVS_IN_PROJECT=false POETRY_VIRTUALENVS_PATH=/tmp/codenetix-poetry";
            return new ProfileDefaults(
                $"{Env} poetry install",
                null,
                $"{Env} poetry run {Test}",
                Results,
                TestResultFormat.Junit,
                Missing(facts, "Python", "python3", "poetry"));
        }

        var steps = new List<string> { $"python3 -m venv {PythonVenv}", Activate };
        steps.AddRange(files.Where(IsRequirementsFile).Order(StringComparer.Ordinal).Select(f => $"pip install -r {ShellQuote(f)}"));
        if (files.Contains("pyproject.toml") || files.Contains("setup.py"))
        {
            steps.Add("pip install -e .");
        }

        steps.Add("(python -m pytest --version >/dev/null 2>&1 || pip install pytest)");
        return new ProfileDefaults(
            string.Join(" && ", steps),
            null,
            $"{Activate} && {Test}",
            Results,
            TestResultFormat.Junit,
            Missing(facts, "Python", "python3"));
    }

    // --- Java -----------------------------------------------------------------------------------

    private static ProfileDefaults JavaDefaults(ProjectFacts facts)
    {
        var files = facts.Files;
        if (files.Contains("pom.xml"))
        {
            return new ProfileDefaults(
                "mvn -B -q -DskipTests install",
                null,
                "mvn -B test",
                "**/target/surefire-reports/*.xml",
                TestResultFormat.Junit,
                Missing(facts, "Java", "java", "mvn"));
        }

        // Historia 9.3: la caché del proyecto (.gradle/) va a /tmp para no ensuciar /workspace ni el diff.
        var wrapper = files.Contains("gradlew");
        var gradle = (wrapper ? "./gradlew" : "gradle") + " --project-cache-dir " + GradleProjectCacheDir;
        return new ProfileDefaults(
            null,
            $"{gradle} assemble",
            $"{gradle} test",
            "**/build/test-results/test/*.xml",
            TestResultFormat.Junit,
            wrapper ? Missing(facts, "Java", "java") : Missing(facts, "Java", "java", "gradle"));
    }

    // --- Utilidades -----------------------------------------------------------------------------

    /// <summary>Mensaje en español si a la imagen le falta alguna herramienta del perfil; <c>null</c> si están todas.</summary>
    private static string? Missing(ProjectFacts facts, string language, params string[] tools) =>
        tools.All(facts.Tools.Contains)
            ? null
            : $"Este proyecto es {language} y la imagen del Sandbox aún no trae sus herramientas ({string.Join(", ", tools.Where(t => !facts.Tools.Contains(t)))})";

    private static bool HasExtension(string file, string extension) =>
        file.Length > extension.Length && file.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    private static bool IsRequirementsFile(string file) =>
        file.StartsWith("requirements", StringComparison.Ordinal) && file.EndsWith(".txt", StringComparison.Ordinal);

    /// <summary>Comillas simples de <c>sh</c>: el nombre de un archivo del repositorio nunca se interpreta.</summary>
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
