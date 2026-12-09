using CodeNetix.Contracts;
using CodeNetix.GitHub.Data;
using CodeNetix.GitHub.Features.CleanHistory;
using CodeNetix.GitHub.Features.ListLabeledIssues;
using CodeNetix.GitHub.Features.NotifyIssue;
using CodeNetix.GitHub.Features.PublishPullRequest;
using CodeNetix.GitHub.Features.TrackSentryIssue;
using CodeNetix.GitHub.Features.WatchWorkflowRuns;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodeNetix.GitHub;

public static class GitHubServiceCollectionExtensions
{
    /// <summary>
    /// Registra el módulo GitHub: <see cref="IGitHubIdentity"/>, <see cref="IRepositoryPermissions"/>,
    /// <see cref="IRepositoryWorkspace"/>, <see cref="IIssueReader"/>, <see cref="IIssueNotifier"/>,
    /// <see cref="IPullRequestPublisher"/>, <see cref="ILabeledIssueSource"/>, <see cref="ISentryTrackingIssues"/>,
    /// <see cref="IGitHubAppSetup"/> e <see cref="IGitHubRepositoryBrowser"/> (historia 9.1) (AD-8: ningún otro módulo llama a la API ni clona), más su
    /// <c>DbContext</c> y su <see cref="IModuleDatabase"/> (<c>gh</c>). Necesita <see cref="IDatabaseConnection"/>
    /// (Persistence) e <see cref="ISecretRedactor"/> (Host). Las <see cref="GitHubOptions"/> las enlaza Host
    /// (incluido <see cref="GitHubOptions.WorkspacesDirectory"/>).
    /// </summary>
    public static IServiceCollection AddCodeNetixGitHub(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddDbContextFactory<GitHubDbContext>((sp, options) =>
            GitHubDbContext.Configure(options, sp.GetRequiredService<IDatabaseConnection>().ConnectionString));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IModuleDatabase, GitHubModuleDatabase>();
        services.AddOptions<GitHubOptions>();
        services.TryAddSingleton(sp => new GitHubCredentials(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubOptions>>(),
            sp.GetRequiredService<ISecretRedactor>(),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<GitHubApiClient>();
        services.TryAddSingleton<GitHubAppConnection>();
        services.TryAddSingleton<IGitHubAppSetup>(sp => sp.GetRequiredService<GitHubAppConnection>());
        services.TryAddSingleton<IGitHubRepositoryBrowser>(sp => sp.GetRequiredService<GitHubAppConnection>());
        services.TryAddSingleton<IGitHubUserAuth, GitHubUserAuth>();
        services.TryAddSingleton<GitSafetyGuard>();
        services.TryAddSingleton<IGitHubIdentity, GitHubIdentity>();
        services.TryAddSingleton<IRepositoryPermissions, RepositoryPermissions>();
        services.TryAddSingleton<RepositoryWorkspace>();
        services.TryAddSingleton<IRepositoryWorkspace>(sp => sp.GetRequiredService<RepositoryWorkspace>());
        services.TryAddSingleton<IIssueReader, IssueReader>();
        services.TryAddSingleton<IIssueNotifier, IssueNotifier>();
        services.TryAddSingleton<IPullRequestPublisher, PullRequestPublisher>();
        services.AddSingleton<IRunDataPurger, GitHubRunDataPurger>();
        services.TryAddSingleton<ILabeledIssueSource, LabeledIssueSource>();
        services.TryAddSingleton<ISentryTrackingIssues, SentryTrackingIssues>();
        services.TryAddSingleton<WorkflowRunSource>();
        services.TryAddSingleton<IWorkflowRunSource>(sp => sp.GetRequiredService<WorkflowRunSource>());
        services.TryAddSingleton<ICommitChecksReader>(sp => sp.GetRequiredService<WorkflowRunSource>());
        return services;
    }
}
