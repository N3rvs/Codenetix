using System.Globalization;
using System.Text;
using CodeNetix.Contracts;

namespace CodeNetix.Pipeline.Features.RunPipeline;

/// <summary>
/// Construye título, mensaje de commit y cuerpo Markdown trazable del Pull Request (FR-17, AD-8),
/// aplicando <see cref="ISecretRedactor"/> a todo el contenido generado.
/// </summary>
internal static class PullRequestBodyBuilder
{
    private const int MaxTitleLength = 200;
    private const int MaxFallbackTitleLength = 72;
    private const int MaxSummarySentences = 2;
    private const int MaxSummaryChars = 300;
    private const int MaxNewTestsListed = 50;
    private const int MaxProtectedPathsListed = 50;

    public const string NeedsAttentionTitlePrefix = "[Requiere atención] ";

    /// <summary>
    /// Título corto (historia 10.1): <c>fix(#N): {summary}</c>; sin <paramref name="summary"/> se recorta el título
    /// anterior (<c>fix(#N): {issueTitle}</c>) a 72 caracteres con «…».
    /// </summary>
    public static string BuildTitle(long issueNumber, string issueTitle, ISecretRedactor redactor, PolicyResult? policy = null, string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        var cleanSummary = CollapseSingleLine(summary);
        var cleanIssueTitle = CollapseSingleLine(issueTitle);
        var prefix = string.Create(CultureInfo.InvariantCulture, $"fix(#{issueNumber}): ");
        var raw = cleanSummary.Length > 0
            ? prefix + cleanSummary
            : string.IsNullOrEmpty(cleanIssueTitle)
                ? string.Create(CultureInfo.InvariantCulture, $"fix: resolver #{issueNumber}")
                : prefix + cleanIssueTitle;
        return FinishTitle(raw, redactor, policy);
    }

    /// <summary>Como <see cref="BuildTitle"/> para un fallo de CI: <c>fix(ci): {summary}</c>.</summary>
    public static string BuildCiTitle(CiFailureInfo ciFailure, string problem, ISecretRedactor redactor, PolicyResult? policy = null, string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(ciFailure);
        ArgumentNullException.ThrowIfNull(redactor);
        var workflow = CollapseSingleLine(ciFailure.Workflow);
        var cleanProblem = CollapseSingleLine(problem);
        var cleanSummary = CollapseSingleLine(summary);
        var raw = cleanSummary.Length > 0
            ? $"fix(ci): {cleanSummary}"
            : string.IsNullOrEmpty(cleanProblem)
                ? string.Create(CultureInfo.InvariantCulture, $"fix(ci): arreglar fallo en {workflow} (#{ciFailure.RunNumber})")
                : $"fix(ci): {workflow} — {cleanProblem}";
        return FinishTitle(raw, redactor, policy);
    }

    private static string FinishTitle(string raw, ISecretRedactor redactor, PolicyResult? policy)
    {
        // Se redacta primero (un secreto no puede quedar partido por el recorte) y después se recorta a 72.
        var title = TextLimits.Truncate(redactor.Redact(raw), MaxFallbackTitleLength);
        if (policy?.RiskClass == RiskClass.NeedsAttention)
        {
            title = NeedsAttentionTitlePrefix + title;
        }

        return TextLimits.Truncate(title, MaxTitleLength);
    }

    public static string BuildCommitMessage(Guid runId, long issueNumber, string issueTitle, ISecretRedactor redactor, string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        var subject = BuildTitle(issueNumber, issueTitle, redactor, summary: summary);
        var raw = string.Create(
            CultureInfo.InvariantCulture,
            $"{subject}\n\nRefs #{issueNumber}\n{CodeNetixCommitIdentity.RunTrailer} {runId:D}");
        return redactor.Redact(raw);
    }

    public static string BuildCiCommitMessage(Guid runId, CiFailureInfo ciFailure, string problem, ISecretRedactor redactor, string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(ciFailure);
        ArgumentNullException.ThrowIfNull(redactor);
        var subject = BuildCiTitle(ciFailure, problem, redactor, summary: summary);
        var raw = string.Create(
            CultureInfo.InvariantCulture,
            $"{subject}\n\nOrigen: fallo de CI en {CollapseSingleLine(ciFailure.Workflow)} (#{ciFailure.RunNumber}, rama {CollapseSingleLine(ciFailure.Branch)})\n{CollapseSingleLine(ciFailure.RunUrl)}\n{CodeNetixCommitIdentity.RunTrailer} {runId:D}");
        return redactor.Redact(raw);
    }

    /// <summary>
    /// Cuerpo corto (historia 10.1): arriba un resumen de 5 líneas como mucho, debajo los avisos de severidad media o
    /// superior y, en bloques <c>&lt;details&gt;</c> plegados, todo lo demás (no se pierde información).
    /// </summary>
    public static string BuildBody(
        Guid runId,
        Guid eventId,
        string owner,
        string repo,
        long issueNumber,
        Spec spec,
        IReadOnlyList<RunVerdict> verdicts,
        TestReport testReport,
        ISecretRedactor redactor,
        decimal? costUsd = null,
        PolicyResult? policy = null,
        RunCostSummary? cost = null,
        ProjectProfile? profile = null,
        CiFailureInfo? ciFailure = null,
        TimeSpan? elapsed = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(verdicts);
        ArgumentNullException.ThrowIfNull(testReport);
        ArgumentNullException.ThrowIfNull(redactor);

        var sb = new StringBuilder(2048);

        // 1. Resumen de cabecera (≤ 5 líneas).
        sb.AppendLine($"**Qué fallaba:** {FirstSentences(spec.Problem, 1)}");
        sb.AppendLine($"**Qué cambia:** {FirstSentences(spec.ProposedChange, MaxSummarySentences)}");
        sb.AppendLine($"**Pruebas:** {TestsSummary(testReport)}");
        if (ReviewSummary(verdicts) is { } review)
        {
            sb.AppendLine($"**Revisión:** {review}");
        }

        if (CostSummary(cost, costUsd, elapsed) is { } costLine)
        {
            sb.AppendLine($"**Coste:** {costLine}");
        }

        sb.AppendLine();

        // 2. Origen mínimo: el enlace que cierra la issue (o el fallo de CI) tiene que verse sin desplegar nada.
        if (ciFailure is not null)
        {
            sb.AppendLine($"Origen: fallo de CI — {CollapseSingleLine(ciFailure.RunUrl)}");
        }
        else
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Closes #{issueNumber}"));
        }

        sb.AppendLine();

        // 3. Avisos de severidad media o superior (la última ronda de cada revisor), uno por línea.
        var important = LatestRound(verdicts)
            .SelectMany(v => v.Findings.Select(f => (Verdict: v, Finding: f)))
            .Where(x => IsMediumOrHigher(x.Finding.Severity))
            .ToList();
        if (important.Count > 0)
        {
            sb.AppendLine("**Avisos de los revisores (media o superior):**");
            foreach (var (verdict, finding) in important)
            {
                sb.AppendLine($"- {InlineCode($"[{CollapseSingleLine(finding.Severity)}]")} {InlineCode(CollapseSingleLine(Location(finding)))} — {CollapseSingleLine(finding.Message)} ({ReviewerLabel(verdict.Reviewer)})");
            }

            sb.AppendLine();
        }

        // 4. Bloques plegados.
        AppendDetails(sb, "Origen", d =>
        {
            if (ciFailure is not null)
            {
                var shortSha = ciFailure.HeadSha.Length > 8 ? ciFailure.HeadSha[..8] : ciFailure.HeadSha;
                d.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"- Fallo de CI: workflow {InlineCode(CollapseSingleLine(ciFailure.Workflow))} (ejecución #{ciFailure.RunNumber} en {InlineCode(CollapseSingleLine(ciFailure.Branch))}, commit {InlineCode(shortSha)}, conclusión {InlineCode(CollapseSingleLine(ciFailure.Conclusion))})"));
                d.AppendLine($"- Ejecución fallida: {CollapseSingleLine(ciFailure.RunUrl)}");
            }
            else
            {
                d.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"- Issue: https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/issues/{issueNumber} (Closes #{issueNumber})"));
            }

            d.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Evento: {InlineCode(eventId.ToString("D"))}"));
            d.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Ejecución: {InlineCode(runId.ToString("D"))} ({InlineCode(RunShortId.Of(runId))})"));
        });

        AppendDetails(sb, "Spec completa", d =>
        {
            d.AppendLine($"**Problema:** {spec.Problem.Trim()}");
            d.AppendLine();
            d.AppendLine($"**Causa probable:** {spec.ProbableCause.Trim()}");
            d.AppendLine();
            d.AppendLine($"**Cambio propuesto:** {spec.ProposedChange.Trim()}");
            d.AppendLine();
            d.AppendLine("**Criterios de aceptación**");
            foreach (var criterion in spec.AcceptanceCriteria)
            {
                d.AppendLine($"- {criterion.Trim()}");
            }
        });

        AppendDetails(sb, "Veredictos de revisión (todas las rondas y avisos)", d =>
        {
            if (verdicts.Count == 0)
            {
                d.AppendLine("_Sin veredictos registrados._");
                return;
            }

            foreach (var verdict in verdicts)
            {
                var reviewerName = verdict.Reviewer.ToString().ToLowerInvariant();
                var decisionName = verdict.Decision switch
                {
                    VerdictDecision.Approved => "approved",
                    VerdictDecision.ChangesRequested => "changes_requested",
                    VerdictDecision.Rejected => "rejected",
                    _ => verdict.Decision.ToString(),
                };
                d.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"- **Ronda {verdict.Round} — {reviewerName}** ({InlineCode(decisionName)} · {InlineCode(CollapseSingleLine(verdict.Model))}): {CollapseSingleLine(verdict.Summary)}"));

                foreach (var finding in verdict.Findings)
                {
                    d.AppendLine($"  - {InlineCode($"[{CollapseSingleLine(finding.Severity)}]")} {InlineCode(CollapseSingleLine(Location(finding)))}: {CollapseSingleLine(finding.Message)}");
                }
            }
        });

        AppendDetails(sb, "Informe de tests", d => AppendTestReport(d, testReport, profile));

        if (policy is not null)
        {
            AppendDetails(sb, "Clasificación de riesgo", d => AppendPolicy(d, policy));
        }

        AppendDetails(sb, "Coste", d => AppendCost(d, cost, costUsd));

        return redactor.Redact(sb.ToString().TrimEnd());
    }

    private static void AppendDetails(StringBuilder sb, string summary, Action<StringBuilder> content)
    {
        sb.AppendLine("<details>");
        sb.AppendLine($"<summary>{summary}</summary>");
        sb.AppendLine();
        content(sb);
        sb.AppendLine();
        sb.AppendLine("</details>");
        sb.AppendLine();
    }

    private static void AppendTestReport(StringBuilder sb, TestReport testReport, ProjectProfile? profile)
    {
        if (profile is not null)
        {
            var origin = profile.Origin == ProjectProfileOrigin.Config ? "configurado en codenetix.yml" : "detectado";
            sb.AppendLine($"- Perfil: {InlineCode(profile.Kind.ToString().ToLowerInvariant())} ({origin}){(profile.Workdir is "." ? string.Empty : $" en {InlineCode(CollapseSingleLine(profile.Workdir))}")}");
            sb.AppendLine($"- Comando de pruebas: {InlineCode(CollapseSingleLine(profile.Test))}");
        }

        sb.AppendLine($"- Compilación: {(testReport.BuildSucceeded ? "OK" : "Fallida")}");
        if (!testReport.TestsCounted)
        {
            sb.AppendLine("- **No se pudieron contar las pruebas:** el perfil no produce informe de resultados; se ha decidido por el código de salida (evidencia débil, revísalo a mano).");
        }
        else
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- Tests: {testReport.TotalTests} totales, {testReport.PassedTests} pasados, {testReport.FailedTests} fallidos, {testReport.SkippedTests} omitidos"));
        }

        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Tests nuevos: {testReport.NewTests.Count}"));
        foreach (var testName in testReport.NewTests.Take(MaxNewTestsListed))
        {
            sb.AppendLine($"  - {InlineCode(CollapseSingleLine(testName))}");
        }

        if (testReport.NewTests.Count > MaxNewTestsListed)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  - … y {testReport.NewTests.Count - MaxNewTestsListed} más"));
        }

        if (testReport.FixedTests.Count > 0)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Tests arreglados (fallaban antes del cambio y ahora pasan): {testReport.FixedTests.Count}"));
            foreach (var testName in testReport.FixedTests.Take(MaxNewTestsListed))
            {
                sb.AppendLine($"  - {InlineCode(CollapseSingleLine(testName))}");
            }
        }

        if (testReport.PreexistingFailures.Count > 0)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- Fallos previos que no bloquean (ya fallaban antes del cambio): {testReport.PreexistingFailures.Count}"));
            foreach (var failure in testReport.PreexistingFailures.Take(MaxNewTestsListed))
            {
                sb.AppendLine($"  - {InlineCode(CollapseSingleLine(failure.Name))}");
            }

            if (testReport.PreexistingFailures.Count > MaxNewTestsListed)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  - … y {testReport.PreexistingFailures.Count - MaxNewTestsListed} más"));
            }
        }
    }

    private static void AppendPolicy(StringBuilder sb, PolicyResult policy)
    {
        sb.AppendLine($"- Clasificación: {InlineCode(policy.RiskClass.ToString())}");
        if (policy.RiskClass == RiskClass.NeedsAttention)
        {
            if (policy.Reasons is { Count: > 0 })
            {
                sb.AppendLine("- Motivos:");
                foreach (var reason in policy.Reasons)
                {
                    sb.AppendLine($"  - {CollapseSingleLine(reason)}");
                }
            }

            if (policy.MatchedProtectedPaths is { Count: > 0 })
            {
                sb.AppendLine("- Rutas protegidas implicadas:");
                foreach (var path in policy.MatchedProtectedPaths.Take(MaxProtectedPathsListed))
                {
                    sb.AppendLine($"  - {InlineCode(CollapseSingleLine(path))}");
                }

                if (policy.MatchedProtectedPaths.Count > MaxProtectedPathsListed)
                {
                    sb.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"  - … y {policy.MatchedProtectedPaths.Count - MaxProtectedPathsListed} ruta(s) más"));
                }
            }
        }
        else if (policy.RiskClass == RiskClass.Minor)
        {
            sb.AppendLine("- Cambio menor: sin rutas protegidas, dentro del umbral de diff y aprobado por unanimidad en la ronda 1.");
        }
    }

    private static void AppendCost(StringBuilder sb, RunCostSummary? cost, decimal? costUsd)
    {
        if (cost is { IsEstimable: true, EstimatedCostUsd: { } usd })
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- Coste estimado: ${usd:F4} USD ({cost.TotalInputTokens} tokens entrada / {cost.TotalOutputTokens} tokens salida)"));
        }
        else if (cost is { HasUnpricedModels: true })
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- Coste: no estimable ({cost.TotalInputTokens} tokens entrada / {cost.TotalOutputTokens} tokens salida; modelo sin precio conocido)"));
        }
        else if (cost is null && costUsd.HasValue)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Coste estimado: ${costUsd.Value:F4} USD"));
        }
        else
        {
            sb.AppendLine("- Coste: no disponible");
        }
    }

    private static string TestsSummary(TestReport report)
    {
        var changed = report.NewTests.Count + report.FixedTests.Count;
        if (!report.BuildSucceeded)
        {
            return "❌ no compila";
        }

        if (!report.TestsCounted)
        {
            return string.Create(CultureInfo.InvariantCulture, $"⚠️ sin recuento (decidido por el código de salida) · nuevas/arregladas: {changed}");
        }

        var head = report.FailedTests > 0
            ? string.Create(CultureInfo.InvariantCulture, $"❌ {report.PassedTests} pasan, {report.FailedTests} fallan")
            : string.Create(CultureInfo.InvariantCulture, $"✅ {report.PassedTests} pasan");
        return string.Create(CultureInfo.InvariantCulture, $"{head} · nuevas/arregladas: {changed}");
    }

    private static string? ReviewSummary(IReadOnlyList<RunVerdict> verdicts)
    {
        var latest = LatestRound(verdicts);
        if (latest.Count == 0)
        {
            return null;
        }

        var approved = latest.Count(v => v.Decision == VerdictDecision.Approved);
        var names = string.Join(", ", latest.Select(v => ReviewerLabel(v.Reviewer)));
        return approved == latest.Count
            ? string.Create(CultureInfo.InvariantCulture, $"✅ {approved}/{latest.Count} aprobada ({names})")
            : string.Create(CultureInfo.InvariantCulture, $"⚠️ {approved}/{latest.Count} aprobada ({names})");
    }

    private static string? CostSummary(RunCostSummary? cost, decimal? costUsd, TimeSpan? elapsed)
    {
        var usd = cost is { IsEstimable: true, EstimatedCostUsd: { } estimated } ? estimated : cost is null ? costUsd : null;
        var parts = new List<string>(2);
        if (usd is { } value)
        {
            parts.Add(value > 0 && value < 0.01m ? "<0.01 $" : string.Create(CultureInfo.InvariantCulture, $"{value:F2} $"));
        }

        if (elapsed is { } time && time > TimeSpan.Zero)
        {
            parts.Add(time < TimeSpan.FromMinutes(1) ? "<1 min" : string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(time.TotalMinutes)} min"));
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>Veredictos de la última ronda de cada revisor, en el orden en que aparecen.</summary>
    private static List<RunVerdict> LatestRound(IReadOnlyList<RunVerdict> verdicts) =>
        verdicts
            .GroupBy(v => v.Reviewer)
            .Select(g => g.OrderByDescending(v => v.Round).First())
            .OrderBy(v => v.Reviewer)
            .ToList();

    private static bool IsMediumOrHigher(string? severity) =>
        !string.Equals(severity?.Trim(), "low", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(severity?.Trim(), "info", StringComparison.OrdinalIgnoreCase);

    private static string ReviewerLabel(ReviewerKind reviewer) => reviewer switch
    {
        ReviewerKind.Security => "seguridad",
        ReviewerKind.Quality => "calidad",
        ReviewerKind.Tests => "tests",
        _ => reviewer.ToString().ToLowerInvariant(),
    };

    private static string Location(ReviewFinding finding) =>
        finding.Line is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{finding.File}:{finding.Line.Value}")
            : finding.File;

    /// <summary>Las primeras <paramref name="count"/> frases de <paramref name="text"/>, en una línea y como mucho 300 caracteres.</summary>
    private static string FirstSentences(string? text, int count)
    {
        var clean = CollapseSingleLine(text);
        if (clean.Length == 0)
        {
            return "—";
        }

        var taken = 0;
        var end = clean.Length;
        for (var i = 0; i < clean.Length - 1; i++)
        {
            if (clean[i] is '.' or '!' or '?' && char.IsWhiteSpace(clean[i + 1]) && ++taken == count)
            {
                end = i + 1;
                break;
            }
        }

        return TextLimits.Truncate(clean[..end], MaxSummaryChars);
    }

    private static string InlineCode(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "``";
        }

        var maxRun = 0;
        var current = 0;
        foreach (var c in value)
        {
            if (c == '`')
            {
                current++;
                if (current > maxRun)
                {
                    maxRun = current;
                }
            }
            else
            {
                current = 0;
            }
        }

        var fence = new string('`', maxRun + 1);
        var pad = value[0] == '`' || value[^1] == '`' || value[0] == ' ' || value[^1] == ' ';
        return pad ? $"{fence} {value} {fence}" : $"{fence}{value}{fence}";
    }

    private static string CollapseSingleLine(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
