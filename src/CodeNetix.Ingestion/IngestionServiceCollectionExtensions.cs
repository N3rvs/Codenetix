using CodeNetix.Contracts;
using CodeNetix.Ingestion.Data;
using CodeNetix.Ingestion.Features.CleanHistory;
using CodeNetix.Ingestion.Features.DispatchEvents;
using CodeNetix.Ingestion.Features.PollGitHub;
using CodeNetix.Ingestion.Features.ReadSentryContext;
using CodeNetix.Ingestion.Features.ReceiveGitHubWebhook;
using CodeNetix.Ingestion.Features.ReceiveSentryWebhook;
using CodeNetix.Ingestion.Features.RecordLabelEvent;
using CodeNetix.Ingestion.Features.SubmitGitHubActionEvent;
using CodeNetix.Ingestion.Features.SubmitManualEvent;
using CodeNetix.Ingestion.Features.WatchCi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeNetix.Ingestion;

public static class IngestionServiceCollectionExtensions
{
    /// <summary>
    /// Registra Ingestion: su <c>DbContext</c> (sobre el <see cref="IDatabaseConnection"/> que aporta
    /// Persistence), su <see cref="IModuleDatabase"/>, <see cref="IManualEventIngestion"/>, <see cref="IGitHubActionEventIngestion"/>, <see cref="IAcceptedEventSource"/>
    /// e <see cref="IEventReader"/>. Necesita un <see cref="IEventDispatchSignal"/> (lo aporta Pipeline).
    /// </summary>
    public static IServiceCollection AddCodeNetixIngestion(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddDbContextFactory<IngestionDbContext>((sp, options) =>
            IngestionDbContext.Configure(options, sp.GetRequiredService<IDatabaseConnection>().ConnectionString));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IModuleDatabase, IngestionModuleDatabase>();

        // Sentry (historia 7.4): API, contexto para el Analista y fix <url-de-sentry>. Las opciones (y el mapa proyecto →
        // repositorio de SentryWebhookOptions) las rellena Host; sin token, todo queda desactivado.
        services.AddOptions<SentryApiOptions>();
        services.AddOptions<SentryWebhookOptions>();
        services.TryAddSingleton<SentryApiClient>();
        services.TryAddSingleton<SentryEventRecorder>();
        services.TryAddSingleton<SentryIssueLocks>();
        services.TryAddSingleton<ISentryContextProvider, SentryContextProvider>();
        services.TryAddSingleton<ManualSentryEventIngestion>();

        services.AddSingleton<IManualEventIngestion, ManualEventIngestion>();
        services.AddSingleton<IGitHubActionEventIngestion, GitHubActionEventIngestion>();
        services.TryAddSingleton<LabelEventRecorder>();

        // Vigilancia de CI (historia 9.4): servicio del Panel, evaluador común (sondeo + webhook) y contexto para el Analista.
        services.AddOptions<CiWatchOptions>();
        services.TryAddSingleton<CiFailureRecorder>();
        services.TryAddSingleton<ICiWatchService, CiWatchService>();
        services.TryAddSingleton<ICiFailureContextProvider, CiFailureContextProvider>();

        // Borrado del historial (historia 10.2): Eventos ignorados, fallos de CI y lo que cuelga de las Ejecuciones borradas.
        services.TryAddSingleton<IngestionHistory>();
        services.TryAddSingleton<IIgnoredEventHistory>(sp => sp.GetRequiredService<IngestionHistory>());
        services.TryAddSingleton<ICiFailureHistory>(sp => sp.GetRequiredService<IngestionHistory>());
        services.AddSingleton<IRunDataPurger>(sp => sp.GetRequiredService<IngestionHistory>());

        services.AddSingleton<AcceptedEventSource>();
        services.AddSingleton<IAcceptedEventSource>(sp => sp.GetRequiredService<AcceptedEventSource>());
        services.AddSingleton<IEventReader>(sp => sp.GetRequiredService<AcceptedEventSource>());
        services.AddSingleton<IIgnoredEventReader>(sp => sp.GetRequiredService<AcceptedEventSource>());
        return services;
    }

    /// <summary>
    /// Registra el webhook de Sentry (FR-7, FR-8): <see cref="SentryWebhookOptions"/> (las rellena Host),
    /// <see cref="ISentryWebhookIngestion"/> (firma, filtro, correspondencia y cola) y el <c>BackgroundService</c> que procesa
    /// la cola. Solo para <c>serve</c>; necesita <see cref="ISentryTrackingIssues"/> (módulo GitHub) e
    /// <see cref="IInstanceHealth"/> (Host).
    /// </summary>
    public static IServiceCollection AddCodeNetixSentryWebhooks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<SentryWebhookOptions>();
        services.TryAddSingleton<SentryEventRecorder>();
        services.TryAddSingleton<SentryWebhookIngestion>();
        services.TryAddSingleton<ISentryWebhookIngestion>(sp => sp.GetRequiredService<SentryWebhookIngestion>());
        services.TryAddSingleton<SentryWebhookProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<SentryWebhookProcessor>());
        return services;
    }

    /// <summary>
    /// Registra el sondeo de issues etiquetadas (FR-6): <see cref="GitHubPollingOptions"/> (las rellena Host) y su
    /// <c>BackgroundService</c>. Solo para <c>serve</c>; necesita <see cref="ILabeledIssueSource"/> (módulo GitHub) e
    /// <see cref="IInstanceHealth"/> (Host), además de lo que registra <see cref="AddCodeNetixIngestion"/>.
    /// </summary>
    public static IServiceCollection AddCodeNetixGitHubPolling(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<GitHubPollingOptions>();
        services.TryAddSingleton<GitHubPoller>();
        services.TryAddSingleton<IGitHubPollCycle>(sp => sp.GetRequiredService<GitHubPoller>());
        services.AddHostedService<GitHubPollingService>();
        return services;
    }

    /// <summary>
    /// Registra el webhook de GitHub (FR-7): <see cref="GitHubWebhookOptions"/> (las rellena Host),
    /// <see cref="IGitHubWebhookIngestion"/> (firma, filtro y cola) y el <c>BackgroundService</c> que procesa la cola. Solo
    /// para <c>serve</c>; necesita <see cref="ILabeledIssueSource"/> (módulo GitHub) e <see cref="IInstanceHealth"/> (Host).
    /// </summary>
    public static IServiceCollection AddCodeNetixGitHubWebhooks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<GitHubWebhookOptions>();
        services.TryAddSingleton<GitHubWebhookIngestion>();
        services.TryAddSingleton<IGitHubWebhookIngestion>(sp => sp.GetRequiredService<GitHubWebhookIngestion>());
        services.TryAddSingleton<GitHubWebhookProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<GitHubWebhookProcessor>());
        return services;
    }

    /// <summary>
    /// Registra el sondeo de ejecuciones de GitHub Actions (historia 9.4): <see cref="CiWatchPoller"/> y
    /// <see cref="CiWatchPollingService"/>. Solo para <c>serve</c>.
    /// </summary>
    public static IServiceCollection AddCodeNetixCiWatchPolling(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<CiWatchOptions>();
        services.TryAddSingleton<CiFailureRecorder>();
        services.TryAddSingleton<CiWatchPoller>();
        services.TryAddSingleton<ICiWatchPollCycle>(sp => sp.GetRequiredService<CiWatchPoller>());
        services.Replace(ServiceDescriptor.Singleton<ICiWatchService>(sp => new CiWatchService(
            sp.GetRequiredService<IDbContextFactory<IngestionDbContext>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<CiWatchPoller>())));
        services.AddHostedService<CiWatchPollingService>();
        return services;
    }
}
