using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace CodeNetix.Contracts;

/// <summary>Perfil de proyecto (historia 9.2): cómo se instala, se compila y se prueba un repositorio.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProjectProfileKind>))]
public enum ProjectProfileKind
{
    [JsonStringEnumMemberName("dotnet")]
    Dotnet,

    [JsonStringEnumMemberName("node")]
    Node,

    [JsonStringEnumMemberName("python")]
    Python,

    [JsonStringEnumMemberName("java")]
    Java,

    [JsonStringEnumMemberName("custom")]
    Custom,
}

/// <summary>Origen del perfil: <c>config</c> (<c>project.profile</c> en <c>codenetix.yml</c>) o <c>detected</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProjectProfileOrigin>))]
public enum ProjectProfileOrigin
{
    [JsonStringEnumMemberName("config")]
    Config,

    [JsonStringEnumMemberName("detected")]
    Detected,
}

/// <summary>Formato del informe de resultados de pruebas.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TestResultFormat>))]
public enum TestResultFormat
{
    [JsonStringEnumMemberName("junit")]
    Junit,

    [JsonStringEnumMemberName("trx")]
    Trx,

    [JsonStringEnumMemberName("jest-json")]
    JestJson,
}

/// <summary>
/// Sección <c>project</c> de <c>codenetix.yml</c> (ya validada contra el esquema). Todos los campos son opcionales:
/// lo que falta se detecta en el Sandbox a partir de los archivos del repositorio.
/// </summary>
/// <param name="Workdir">Subcarpeta relativa (sin <c>..</c>) donde se ejecutan los comandos; <c>null</c> = raíz.</param>
/// <param name="TimeoutMinutes">Tiempo máximo de cada comando (1–30).</param>
public sealed record ProjectSettings(
    ProjectProfileKind? Profile = null,
    string? Workdir = null,
    string? Install = null,
    string? Build = null,
    string? Test = null,
    string? TestResults = null,
    TestResultFormat? TestFormat = null,
    int? TimeoutMinutes = null);

/// <summary>
/// Perfil de proyecto ya resuelto para una Ejecución: los comandos que se ejecutan dentro del Sandbox con
/// <c>sh -c</c> (nunca en el host), en <see cref="Workdir"/> y como el usuario <c>sandbox</c>.
/// </summary>
/// <param name="Workdir">Carpeta relativa a <c>/workspace</c> (<c>.</c> = la raíz).</param>
/// <param name="Install">Instalación de dependencias, o <c>null</c>.</param>
/// <param name="Build">Compilación, o <c>null</c>.</param>
/// <param name="Test">Comando de pruebas (siempre presente).</param>
/// <param name="TestResults">
/// Glob de los informes (relativo a <see cref="Workdir"/> o con <c>$CODENETIX_RESULTS</c>); <c>null</c> = sin informe: se
/// decide por el código de salida y las pruebas no se cuentan.
/// </param>
/// <param name="TestFormat">Formato de los informes; <c>null</c> = se deduce del contenido.</param>
/// <param name="TimeoutMinutes">Tiempo máximo de cada comando.</param>
public sealed record ProjectProfile(
    ProjectProfileKind Kind,
    ProjectProfileOrigin Origin,
    string Workdir,
    string? Install,
    string? Build,
    string Test,
    string? TestResults,
    TestResultFormat? TestFormat,
    int TimeoutMinutes = ProjectProfile.DefaultTimeoutMinutes)
{
    public const int DefaultTimeoutMinutes = 10;

    /// <summary><c>true</c> si hay informe de resultados: las pruebas se cuentan y se comparan con la línea base.</summary>
    public bool TestsCounted => TestResults is not null;
}

/// <summary>
/// Resultado de <see cref="ITestRunner.ResolveProfileAsync"/>: el <see cref="Profile"/> o el motivo (en español) por el
/// que no se puede probar el proyecto. <see cref="IsConfigurationError"/> indica que se arregla en <c>codenetix.yml</c>.
/// </summary>
public sealed record ProjectProfileResolution(ProjectProfile? Profile, string? Error, bool IsConfigurationError = false)
{
    public static ProjectProfileResolution Resolved(ProjectProfile profile) => new(profile, null);

    /// <summary>El proyecto necesita configuración (p. ej. falta <c>project.test</c> o el <c>workdir</c> no existe).</summary>
    public static ProjectProfileResolution ConfigurationError(string reason) => new(null, reason, IsConfigurationError: true);

    /// <summary>El Sandbox no puede probar el proyecto (p. ej. la imagen no trae sus herramientas).</summary>
    public static ProjectProfileResolution Unsupported(string reason) => new(null, reason);
}

/// <summary>Resultado de un test en la línea base.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BaselineTestOutcome>))]
public enum BaselineTestOutcome
{
    Passed,
    Failed,
    Skipped,
}

/// <summary>
/// Línea base de tests existentes en el repositorio antes de que el Programador realice cambios (AD-6, FR-12).
/// </summary>
/// <param name="ExistingTests">Conjunto de nombres de tests detectados en la ejecución base.</param>
public sealed record TestBaseline(IReadOnlySet<string> ExistingTests)
{
    private static readonly IReadOnlyDictionary<string, BaselineTestOutcome> NoOutcomes =
        FrozenDictionary<string, BaselineTestOutcome>.Empty;

    public static TestBaseline Empty { get; } = new(new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// Resultado de cada test en la línea base (historia 9.2). Un test de <see cref="ExistingTests"/> sin entrada aquí
    /// cuenta como que pasaba (líneas base anteriores, que solo guardaban nombres).
    /// </summary>
    public IReadOnlyDictionary<string, BaselineTestOutcome> Outcomes { get; init; } = NoOutcomes;

    /// <summary>
    /// Motivo por el que no se pudo obtener la línea base (p. ej. el proyecto no compila antes del cambio), o
    /// <c>null</c>. Sin línea base, cualquier test que falle bloquea, como antes de la historia 9.2.
    /// </summary>
    public string? UnavailableReason { get; init; }

    /// <summary><c>true</c> si <paramref name="testName"/> ya fallaba en la línea base.</summary>
    public bool WasFailing(string testName) =>
        Outcomes.TryGetValue(testName, out var outcome) && outcome == BaselineTestOutcome.Failed;
}

/// <summary>Resultado individual de un caso de prueba extraído del informe (TRX, JUnit XML o Jest JSON).</summary>
/// <param name="Name">Nombre completamente cualificado del test.</param>
/// <param name="Outcome">Resultado (<c>Passed</c>, <c>Failed</c>, <c>NotExecuted</c>, …).</param>
/// <param name="ErrorMessage">Mensaje de error del fallo, si lo hay.</param>
/// <param name="StackTrace">Traza de pila del fallo, si la hay.</param>
public sealed record TestCaseResult(
    string Name,
    string Outcome,
    string? ErrorMessage = null,
    string? StackTrace = null);

/// <summary>
/// Informe estructurado de compilación y tests producido por <see cref="ITestRunner"/> (AD-6, FR-12).
/// La decisión de aprobación siempre deriva de <see cref="Passed"/> y nunca de afirmaciones del agente.
/// </summary>
/// <param name="FailedTests">Tests que bloquean: pasaban (o son nuevos) y ahora fallan. No incluye <see cref="PreexistingFailures"/>.</param>
/// <param name="FailedTestCases">Detalle de <paramref name="FailedTests"/>.</param>
public sealed record TestReport(
    bool BuildSucceeded,
    int TotalTests,
    int PassedTests,
    int FailedTests,
    int SkippedTests,
    IReadOnlyList<string> NewTests,
    IReadOnlyList<TestCaseResult> FailedTestCases,
    TimeSpan Duration,
    string? BuildOutput = null)
{
    /// <summary>Tests que ya fallaban en la línea base y siguen fallando (historia 9.2): se informan, pero no bloquean.</summary>
    public IReadOnlyList<TestCaseResult> PreexistingFailures { get; init; } = [];

    /// <summary>Tests que fallaban en la línea base y ahora pasan: cuentan como mejora.</summary>
    public IReadOnlyList<string> FixedTests { get; init; } = [];

    /// <summary>
    /// <c>false</c> si el perfil no produce informe de resultados: se decide por el código de salida y no hay tests
    /// nuevos medibles (evidencia débil: la PR y el Panel lo indican).
    /// </summary>
    public bool TestsCounted { get; init; } = true;

    /// <summary>
    /// <c>true</c> solo si la compilación tuvo éxito, no falló ningún test que pasaba (o era nuevo) y existe al menos un
    /// test nuevo que pasa o un test arreglado (fallaba en la línea base y ahora pasa). Sin informe
    /// (<see cref="TestsCounted"/> = <c>false</c>) basta con que las pruebas terminen con código 0.
    /// </summary>
    public bool Passed => BuildSucceeded && FailedTests == 0 && (NewTests.Count > 0 || FixedTests.Count > 0 || !TestsCounted);
}

/// <summary>
/// Ejecutor de compilación y tests dentro del Sandbox (AD-1, AD-6). Solo lo implementa el módulo Sandbox.
/// Los métodos sin <see cref="ProjectProfile"/> son el comportamiento .NET original (<c>dotnet build</c> y
/// <c>dotnet test</c> en <c>/workspace</c>).
/// </summary>
public interface ITestRunner
{
    /// <summary>
    /// Resuelve el perfil de proyecto (historia 9.2) a partir de <paramref name="settings"/> (<c>project</c> en
    /// <c>codenetix.yml</c>) y de los archivos de <paramref name="session"/>. Devuelve <c>null</c> si el ejecutor no
    /// distingue perfiles (se usa el comportamiento .NET original). Lanza <see cref="SandboxUnavailableException"/> si
    /// el Sandbox falla.
    /// </summary>
    Task<ProjectProfileResolution?> ResolveProfileAsync(ISandboxSession session, ProjectSettings? settings, CancellationToken cancellationToken) =>
        Task.FromResult<ProjectProfileResolution?>(null);

    /// <summary>
    /// Captura la línea base de tests existentes en <paramref name="session"/> antes del bucle de programación.
    /// Lanza <see cref="SandboxUnavailableException"/> si el Sandbox falla o el comando agota su timeout.
    /// </summary>
    Task<TestBaseline> CaptureBaselineAsync(ISandboxSession session, CancellationToken cancellationToken);

    /// <summary>Captura la línea base con los comandos de <paramref name="profile"/>.</summary>
    Task<TestBaseline> CaptureBaselineAsync(ISandboxSession session, ProjectProfile profile, CancellationToken cancellationToken) =>
        CaptureBaselineAsync(session, cancellationToken);

    /// <summary>
    /// Ejecuta <c>dotnet build</c> y <c>dotnet test</c> dentro de <paramref name="session"/> y calcula el informe
    /// diferencial respecto a <paramref name="baseline"/>. Lanza <see cref="SandboxUnavailableException"/> si el
    /// Sandbox falla o algún comando agota su timeout.
    /// </summary>
    Task<TestReport> RunAsync(ISandboxSession session, TestBaseline baseline, CancellationToken cancellationToken);

    /// <summary>Ejecuta instalación, compilación y pruebas de <paramref name="profile"/> y calcula el informe diferencial.</summary>
    Task<TestReport> RunAsync(ISandboxSession session, ProjectProfile profile, TestBaseline baseline, CancellationToken cancellationToken) =>
        RunAsync(session, baseline, cancellationToken);
}
