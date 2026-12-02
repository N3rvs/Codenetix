using System.Collections.Immutable;
using CodeNetix.Contracts;

namespace CodeNetix.Pipeline.Features.ResolveConfig;

/// <summary>
/// Calcula la <see cref="EffectiveConfig"/> (AD-10). El repositorio solo puede restringir:
/// <list type="bullet">
/// <item>Límites: el mínimo entre la instancia y el repositorio (un presupuesto del repositorio limita una instancia sin límite).</item>
/// <item>Rutas protegidas: las de por defecto más las del repositorio; las de por defecto nunca se quitan.</item>
/// <item>Revisores: los del repositorio o, si no los define, los de por defecto. Modelos: los del repositorio o nulos.</item>
/// </list>
/// </summary>
internal static class EffectiveConfigCalculator
{
    public static EffectiveConfig Calculate(InstanceLimits instance, RepoConfigFile? repo)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var protectedPaths = EffectiveConfig.DefaultProtectedPaths
            .Concat(repo?.ProtectedPaths ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToImmutableArray();

        var reviewers = repo?.Reviewers is { Count: > 0 } names
            ? names.Select(ParseReviewer).Distinct().ToImmutableArray()
            : EffectiveConfig.DefaultReviewers;

        var models = repo?.Models is { } m && (m.Analyst ?? m.Coder ?? m.Reviewers) is not null
            ? new AgentModels(m.Analyst, m.Coder, m.Reviewers)
            : null;

        return new EffectiveConfig(
            protectedPaths,
            reviewers,
            Min(instance.MaxReviewRounds, repo?.MaxReviewRounds),
            Min(instance.MaxCodingAttempts, repo?.MaxCodingAttempts),
            MinBudget(instance.BudgetUsd, repo?.BudgetUsd),
            models,
            repo is null ? ConfigSource.Defaults : ConfigSource.File,
            ToProjectSettings(repo?.Project));
    }

    /// <summary>Sección <c>project</c> (historia 9.2) tal cual: el repositorio describe cómo probarse, no amplía límites.</summary>
    internal static ProjectSettings? ToProjectSettings(RepoConfigProject? project)
    {
        if (project is null)
        {
            return null;
        }

        return new ProjectSettings(
            project.Profile switch
            {
                null => null,
                "dotnet" => ProjectProfileKind.Dotnet,
                "node" => ProjectProfileKind.Node,
                "python" => ProjectProfileKind.Python,
                "java" => ProjectProfileKind.Java,
                "custom" => ProjectProfileKind.Custom,
                _ => throw new ArgumentOutOfRangeException(nameof(project), project.Profile, "Perfil no admitido (el esquema debería haberlo rechazado)."),
            },
            NormalizeWorkdir(project.Workdir),
            Blank(project.Install),
            Blank(project.Build),
            Blank(project.Test),
            Blank(project.TestResults),
            project.TestFormat switch
            {
                null => null,
                "junit" => TestResultFormat.Junit,
                "trx" => TestResultFormat.Trx,
                "jest-json" => TestResultFormat.JestJson,
                _ => throw new ArgumentOutOfRangeException(nameof(project), project.TestFormat, "Formato no admitido (el esquema debería haberlo rechazado)."),
            },
            project.TimeoutMinutes);
    }

    /// <summary><c>./apps/web/</c> → <c>apps/web</c>; <c>.</c> o vacío → <c>null</c> (la raíz).</summary>
    private static string? NormalizeWorkdir(string? workdir)
    {
        if (string.IsNullOrWhiteSpace(workdir))
        {
            return null;
        }

        var segments = workdir.Trim()
            .Split('/', '\\')
            .Where(s => s.Length > 0 && s != ".")
            .ToArray();
        return segments.Length == 0 ? null : string.Join('/', segments);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int Min(int instance, int? repo) => repo is { } value ? Math.Min(instance, value) : instance;

    private static decimal? MinBudget(decimal? instance, decimal? repo) => (instance, repo) switch
    {
        ({ } a, { } b) => Math.Min(a, b),
        (null, { } b) => b,
        _ => instance,
    };

    private static ReviewerKind ParseReviewer(string name) => name switch
    {
        "security" => ReviewerKind.Security,
        "quality" => ReviewerKind.Quality,
        "tests" => ReviewerKind.Tests,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Revisor no admitido (el esquema debería haberlo rechazado)."),
    };
}
