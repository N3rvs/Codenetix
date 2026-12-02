using CodeNetix.Contracts;

namespace CodeNetix.Sandbox.Testing;

/// <summary>Resultado intermedio de uno o varios informes de pruebas ya leídos (TRX, JUnit XML o Jest JSON).</summary>
internal sealed record ParsedTestRun(
    IReadOnlyList<TestCaseResult> Results,
    int TotalTests,
    int PassedTests,
    int FailedTests,
    int SkippedTests,
    TimeSpan Duration);

/// <summary>
/// Comparación con la línea base (historia 9.2), común a todos los formatos: la línea base guarda el resultado de cada
/// test y solo bloquea un test que pasaba (o es nuevo) y ahora falla. Un test que ya fallaba y sigue fallando se informa
/// en <see cref="TestReport.PreexistingFailures"/> sin bloquear; uno que fallaba y ahora pasa, en
/// <see cref="TestReport.FixedTests"/>.
/// </summary>
internal static class TestOutcomes
{
    public const string PassedOutcome = "Passed";
    public const string FailedOutcome = "Failed";
    public const string SkippedOutcome = "Skipped";

    /// <summary>Test que pasaba en la línea base y ya no aparece en el informe.</summary>
    public const string MissingOutcome = "Missing";

    public const string MissingMessage =
        "el test pasaba antes del cambio y ya no aparece en el informe (¿su proyecto de tests ha dejado de ejecutarse?)";

    public static bool IsPassed(string outcome) => outcome.Equals(PassedOutcome, StringComparison.OrdinalIgnoreCase);

    public static bool IsSkipped(string outcome) =>
        outcome.Equals("NotExecuted", StringComparison.OrdinalIgnoreCase)
        || outcome.Equals(SkippedOutcome, StringComparison.OrdinalIgnoreCase)
        || outcome.Equals("Pending", StringComparison.OrdinalIgnoreCase);

    public static bool IsFailed(string outcome) => !IsPassed(outcome) && !IsSkipped(outcome);

    /// <summary>Construye un <see cref="ParsedTestRun"/> contando los resultados de <paramref name="results"/>.</summary>
    public static ParsedTestRun FromResults(IReadOnlyList<TestCaseResult> results, TimeSpan duration)
    {
        var passed = results.Count(r => IsPassed(r.Outcome));
        var skipped = results.Count(r => IsSkipped(r.Outcome));
        return new ParsedTestRun(results, results.Count, passed, results.Count - passed - skipped, skipped, duration);
    }

    /// <summary>Combina varios informes (soluciones con varios proyectos de test, varios archivos JUnit…).</summary>
    public static ParsedTestRun Merge(IEnumerable<ParsedTestRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);

        var results = new List<TestCaseResult>();
        var total = 0;
        var passed = 0;
        var failed = 0;
        var skipped = 0;
        var duration = TimeSpan.Zero;
        foreach (var run in runs)
        {
            results.AddRange(run.Results);
            total += run.TotalTests;
            passed += run.PassedTests;
            failed += run.FailedTests;
            skipped += run.SkippedTests;
            duration += run.Duration;
        }

        return new ParsedTestRun(results, total, passed, failed, skipped, duration);
    }

    /// <summary>
    /// Línea base con el resultado de cada test. Si un mismo nombre aparece varias veces (tests parametrizados), basta
    /// con que una instancia falle para que cuente como que ya fallaba.
    /// </summary>
    public static TestBaseline ToBaseline(ParsedTestRun parsed)
    {
        ArgumentNullException.ThrowIfNull(parsed);

        var names = new HashSet<string>(StringComparer.Ordinal);
        var outcomes = new Dictionary<string, BaselineTestOutcome>(StringComparer.Ordinal);
        foreach (var result in parsed.Results)
        {
            names.Add(result.Name);
            var outcome = IsPassed(result.Outcome)
                ? BaselineTestOutcome.Passed
                : IsSkipped(result.Outcome) ? BaselineTestOutcome.Skipped : BaselineTestOutcome.Failed;
            if (!outcomes.TryGetValue(result.Name, out var previous) || Rank(outcome) > Rank(previous))
            {
                outcomes[result.Name] = outcome;
            }
        }

        return new TestBaseline(names) { Outcomes = outcomes };

        static int Rank(BaselineTestOutcome outcome) => outcome switch
        {
            BaselineTestOutcome.Failed => 2,
            BaselineTestOutcome.Passed => 1,
            _ => 0,
        };
    }

    /// <summary>Construye un <see cref="TestReport"/> comparando <paramref name="parsed"/> con <paramref name="baseline"/>.</summary>
    public static TestReport ToReport(ParsedTestRun parsed, TestBaseline baseline, TimeSpan? elapsedOverride = null)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(baseline);

        // Solo cuentan como tests nuevos los tests en verde que no existían en la línea base
        // (evita que un test omitido o con Skip satisfaga el requisito de test nuevo).
        var newTests = parsed.Results
            .Where(r => IsPassed(r.Outcome) && !baseline.ExistingTests.Contains(r.Name))
            .Select(r => r.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        // Un nombre repetido en el informe (p. ej. tests homónimos de archivos distintos) es ambiguo: nunca se trata
        // como fallo previo, para que una regresión no se esconda tras otro test que ya fallaba.
        var duplicated = parsed.Results
            .GroupBy(r => r.Name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        bool IsPreexisting(TestCaseResult r) => baseline.WasFailing(r.Name) && !duplicated.Contains(r.Name);

        var failing = parsed.Results.Where(r => IsFailed(r.Outcome)).ToArray();
        var preexisting = failing.Where(IsPreexisting).ToArray();

        // Un test que pasaba en la línea base y ya no aparece en el informe bloquea: si un proyecto de tests deja de
        // cargar, sus tests desaparecen y no pueden esconderse tras los fallos previos de otro proyecto.
        var reported = parsed.Results.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var missing = baseline.Outcomes
            .Where(o => o.Value == BaselineTestOutcome.Passed && !reported.Contains(o.Key))
            .Select(o => o.Key)
            .Order(StringComparer.Ordinal)
            .Select(name => new TestCaseResult(name, MissingOutcome, MissingMessage))
            .ToArray();
        var blocking = failing.Where(r => !IsPreexisting(r)).Concat(missing).ToArray();

        var stillFailing = new HashSet<string>(failing.Select(r => r.Name), StringComparer.Ordinal);
        var fixedTests = parsed.Results
            .Where(r => IsPassed(r.Outcome) && baseline.WasFailing(r.Name) && !stillFailing.Contains(r.Name))
            .Select(r => r.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var duration = parsed.Duration > TimeSpan.Zero
            ? parsed.Duration
            : elapsedOverride ?? TimeSpan.Zero;

        return new TestReport(
            BuildSucceeded: true,
            TotalTests: parsed.TotalTests + missing.Length,
            PassedTests: parsed.PassedTests,
            FailedTests: parsed.FailedTests - preexisting.Length + missing.Length,
            SkippedTests: parsed.SkippedTests,
            NewTests: newTests,
            FailedTestCases: blocking,
            Duration: duration)
        {
            PreexistingFailures = preexisting,
            FixedTests = fixedTests,
        };
    }

    /// <summary>
    /// Si las pruebas terminaron con error pero el informe no registra ningún fallo (ni previo), añade un fallo
    /// sintético con la salida para no aprobar jamás una ejecución rota (p. ej. un crash del proceso de pruebas).
    /// Los fallos previos explican el código de salida solo si no falta ningún test que pasaba: los que faltan ya
    /// están en <see cref="TestReport.FailedTestCases"/> como <see cref="MissingOutcome"/> y hacen que no se ignore.
    /// </summary>
    public static TestReport WithCrashFailure(TestReport report, int exitCode, string label, string combinedOutput)
    {
        var missing = report.FailedTestCases.Any(f => f.Outcome == MissingOutcome);
        if (exitCode == 0 || report.FailedTests > 0 || (report.PreexistingFailures.Count > 0 && !missing))
        {
            return report;
        }

        var message = string.IsNullOrWhiteSpace(combinedOutput)
            ? $"{label} terminó con código {exitCode}"
            : combinedOutput;
        return report with
        {
            TotalTests = report.TotalTests + 1,
            FailedTests = 1,
            FailedTestCases = [.. report.FailedTestCases, new TestCaseResult(label, FailedOutcome, message)],
            BuildOutput = string.IsNullOrWhiteSpace(combinedOutput) ? report.BuildOutput : combinedOutput,
        };
    }
}
