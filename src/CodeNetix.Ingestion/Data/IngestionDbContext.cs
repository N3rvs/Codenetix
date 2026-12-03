using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CodeNetix.Ingestion.Data;

/// <summary>
/// <c>DbContext</c> de Ingestion (AD-11): dueño de <c>ing_events</c>, con su propio historial de
/// migraciones <see cref="MigrationsHistoryTable"/>. Las migraciones se generan con <c>dotnet-ef</c>
/// y no se editan a mano.
/// </summary>
internal sealed class IngestionDbContext(DbContextOptions<IngestionDbContext> options) : DbContext(options)
{
    public const string Prefix = "ing";
    public const string MigrationsHistoryTable = "__ef_migrations_" + Prefix;
    public const string EventsTable = Prefix + "_events";
    public const string DedupKeyIndex = "ux_" + EventsTable + "_dedup_key";
    public const string CiWatchedReposTable = Prefix + "_ci_watched_repos";
    public const string CiWatchedReposFullNameIndex = "ux_" + CiWatchedReposTable + "_full_name";
    public const string CiFailuresTable = Prefix + "_ci_failures";
    public const string CiFailuresRepoRunIndex = "ux_" + CiFailuresTable + "_repo_run_id";
    public const string CiFailuresDetectedIndex = "ix_" + CiFailuresTable + "_detected_at";

    public DbSet<EventRecord> Events => Set<EventRecord>();

    public DbSet<CiWatchedRepositoryRecord> CiWatchedRepositories => Set<CiWatchedRepositoryRecord>();

    public DbSet<CiFailureRecord> CiFailures => Set<CiFailureRecord>();

    /// <summary>Configura SQLite con el historial de migraciones del módulo.</summary>
    public static void Configure(DbContextOptionsBuilder builder, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSqlite(connectionString, sqlite => sqlite.MigrationsHistoryTable(MigrationsHistoryTable));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var events = modelBuilder.Entity<EventRecord>();
        events.ToTable(EventsTable);
        events.HasKey(e => e.Id).HasName("pk_" + EventsTable);

        events.Property(e => e.Id).HasColumnName("id");
        events.Property(e => e.Source).HasColumnName("source").HasConversion<string>().IsRequired();
        events.Property(e => e.ObjectKey).HasColumnName("object_key").IsRequired();
        events.Property(e => e.DedupKey).HasColumnName("dedup_key").IsRequired();
        events.Property(e => e.Actor).HasColumnName("actor");
        events.Property(e => e.PayloadJson).HasColumnName("payload_json").IsRequired();
        events.Property(e => e.Status).HasColumnName("status").HasConversion<string>().IsRequired();
        events.Property(e => e.IgnoredReason).HasColumnName("ignored_reason");
        // EF Sqlite no ordena ni compara DateTimeOffset guardado como TEXT: se guarda en ticks UTC (INTEGER).
        events.Property(e => e.ReceivedAt)
            .HasColumnName("received_at")
            .HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        events.Property(e => e.DispatchedAt)
            .HasColumnName("dispatched_at")
            .HasConversion<long?>(
                v => v.HasValue ? v.Value.UtcTicks : null,
                v => v.HasValue ? new DateTimeOffset(v.Value, TimeSpan.Zero) : null);
        events.Property(e => e.RunId).HasColumnName("run_id");

        // La deduplicación la garantiza el índice, no una consulta previa (AD-4).
        events.HasIndex(e => e.DedupKey).IsUnique().HasDatabaseName(DedupKeyIndex);

        var watched = modelBuilder.Entity<CiWatchedRepositoryRecord>();
        watched.ToTable(CiWatchedReposTable);
        watched.HasKey(w => w.Id).HasName("pk_" + CiWatchedReposTable);
        watched.Property(w => w.Id).HasColumnName("id").ValueGeneratedNever();
        watched.Property(w => w.FullName).HasColumnName("full_name").IsRequired();
        watched.Property(w => w.Owner).HasColumnName("owner").IsRequired();
        watched.Property(w => w.Repo).HasColumnName("repo").IsRequired();
        watched.Property(w => w.WatchedSince)
            .HasColumnName("watched_since")
            .HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        watched.Property(w => w.Status).HasColumnName("status").HasConversion<string>().IsRequired();
        watched.Property(w => w.Branch).HasColumnName("branch");
        watched.Property(w => w.Message).HasColumnName("message");
        watched.Property(w => w.LastCheckedAt)
            .HasColumnName("last_checked_at")
            .HasConversion<long?>(
                v => v.HasValue ? v.Value.UtcTicks : null,
                v => v.HasValue ? new DateTimeOffset(v.Value, TimeSpan.Zero) : null);
        watched.HasIndex(w => w.FullName).IsUnique().HasDatabaseName(CiWatchedReposFullNameIndex);

        var failures = modelBuilder.Entity<CiFailureRecord>();
        failures.ToTable(CiFailuresTable);
        failures.HasKey(f => f.Id).HasName("pk_" + CiFailuresTable);
        failures.Property(f => f.Id).HasColumnName("id").ValueGeneratedNever();
        failures.Property(f => f.Repository).HasColumnName("repository").IsRequired();
        failures.Property(f => f.WorkflowId).HasColumnName("workflow_id");
        failures.Property(f => f.Workflow).HasColumnName("workflow").IsRequired();
        failures.Property(f => f.WorkflowRunId).HasColumnName("workflow_run_id");
        failures.Property(f => f.RunNumber).HasColumnName("run_number");
        failures.Property(f => f.Branch).HasColumnName("branch").IsRequired();
        failures.Property(f => f.HeadSha).HasColumnName("head_sha").IsRequired();
        failures.Property(f => f.Event).HasColumnName("event").IsRequired();
        failures.Property(f => f.Conclusion).HasColumnName("conclusion").IsRequired();
        failures.Property(f => f.RunUrl).HasColumnName("run_url").IsRequired();
        failures.Property(f => f.FailedAt)
            .HasColumnName("failed_at")
            .HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        failures.Property(f => f.DetectedAt)
            .HasColumnName("detected_at")
            .HasConversion(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
        failures.Property(f => f.Outcome).HasColumnName("outcome").HasConversion<string>().IsRequired();
        failures.Property(f => f.Detail).HasColumnName("detail");
        failures.Property(f => f.EventId).HasColumnName("event_id");
        failures.HasIndex(f => new { f.Repository, f.WorkflowRunId }).IsUnique().HasDatabaseName(CiFailuresRepoRunIndex);
        failures.HasIndex(f => f.DetectedAt).HasDatabaseName(CiFailuresDetectedIndex);
    }
}

/// <summary>Solo para <c>dotnet-ef migrations add</c>: no se usa en tiempo de ejecución.</summary>
internal sealed class IngestionDesignTimeDbContextFactory : IDesignTimeDbContextFactory<IngestionDbContext>
{
    public IngestionDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<IngestionDbContext>();
        IngestionDbContext.Configure(builder, "Data Source=design-time.db");
        return new IngestionDbContext(builder.Options);
    }
}
