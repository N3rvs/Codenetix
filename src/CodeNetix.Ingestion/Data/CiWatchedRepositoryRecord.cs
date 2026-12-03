using CodeNetix.Contracts;

namespace CodeNetix.Ingestion.Data;

/// <summary>Fila de <c>ing_ci_watched_repos</c>: repositorio marcado como «Vigilar CI» desde el Panel (historia 9.4).</summary>
internal sealed class CiWatchedRepositoryRecord
{
    public Guid Id { get; set; }

    /// <summary><c>owner/repo</c> en minúsculas.</summary>
    public string FullName { get; set; } = string.Empty;

    public string Owner { get; set; } = string.Empty;

    public string Repo { get; set; } = string.Empty;

    public DateTimeOffset WatchedSince { get; set; }

    public CiRepositoryStatus Status { get; set; }

    public string? Branch { get; set; }

    public string? Message { get; set; }

    public DateTimeOffset? LastCheckedAt { get; set; }

    public CiWatchedRepository ToInfo() => new(
        FullName,
        WatchedSince,
        Status,
        Branch,
        Message,
        LastCheckedAt);
}
