using System.Net;
using System.Text;
using CodeNetix.Contracts;
using CodeNetix.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 9.1, modo App en el módulo GitHub con <see cref="FakeGitHub"/> (Kestrel): el clon y el push usan el token de
/// instalación del dueño correcto (en <c>http.extraHeader</c>, como <c>x-access-token</c>) y un 401 descarta el token para
/// que la siguiente petición pida otro.
/// </summary>
public sealed class GitHubAppWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-tests-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Clone_in_App_mode_sends_the_installation_token_of_the_repository_owner()
    {
        await using var github = await StartGitHubAsync();
        var options = AppOptions(github, cloneBaseUrl: github.BaseUrl);
        using var credentials = new GitHubCredentials(Options.Create(options), new NoOpRedactor(), TimeProvider.System);
        var workspace = Workspace(options, credentials);

        // El servidor falso no habla el protocolo de git: el clon falla, pero la petición deja ver la credencial enviada.
        await Assert.ThrowsAsync<RepositoryPreparationException>(() => workspace.PrepareAsync(Guid.CreateVersion7(), "octo", "x", Ct));

        var gitRequest = Assert.Single(github.Requests.Where(r => r.Path.StartsWith("/octo/x.git/", StringComparison.Ordinal)).Take(1));
        var token = TokenOfBasic(gitRequest.Authorization);
        Assert.StartsWith("ghs_", token, StringComparison.Ordinal);
        Assert.Equal(22, github.InstallationOfToken(token));
    }

    [Fact]
    public async Task Push_in_App_mode_sends_the_installation_token_of_the_owner_passed_by_the_publisher()
    {
        using var repos = new LocalGitRepos();
        var baseSha = repos.Create("acme", "web");
        await using var github = await StartGitHubAsync();
        var options = AppOptions(github, cloneBaseUrl: repos.BaseUrl);
        using var credentials = new GitHubCredentials(Options.Create(options), new NoOpRedactor(), TimeProvider.System);
        var workspace = Workspace(options, credentials);
        var runId = Guid.CreateVersion7();

        var prepared = await workspace.PrepareAsync(runId, "acme", "web", Ct);
        LocalGitRepos.Git(prepared.WorkspacePath, "remote", "set-url", "origin", $"{github.BaseUrl.TrimEnd('/')}/acme/web.git");
        await File.WriteAllTextAsync(Path.Combine(prepared.WorkspacePath, "README.md"), "# cambiado\n", Ct);

        var ex = await Assert.ThrowsAsync<PullRequestPublishException>(() =>
            workspace.CommitAndPushBranchAsync(runId, "acme", "web", baseSha, PullRequestBranch.For(runId), "fix: cambio", Ct));

        var pushRequest = github.Requests.First(r => r.Path.StartsWith("/acme/web.git/", StringComparison.Ordinal));
        var token = TokenOfBasic(pushRequest.Authorization);
        Assert.Equal(11, github.InstallationOfToken(token));
        Assert.DoesNotContain(token, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, await File.ReadAllTextAsync(Path.Combine(prepared.WorkspacePath, ".git", "config"), Ct), StringComparison.Ordinal);

        // Un dueño sin instalación: fallo claro antes de tocar git.
        var notInstalled = await Assert.ThrowsAsync<PullRequestPublishException>(() =>
            workspace.CommitAndPushBranchAsync(runId, "otro", "repo", baseSha, PullRequestBranch.For(runId), "fix: cambio", Ct));
        Assert.Equal("La app de GitHub no tiene acceso a otro/repo: añádelo desde «Elegir repos»", notInstalled.Message);
    }

    [Fact]
    public async Task A_401_discards_the_installation_token_and_the_next_request_gets_a_new_one()
    {
        await using var github = await StartGitHubAsync();
        var options = AppOptions(github, cloneBaseUrl: github.BaseUrl);
        using var credentials = new GitHubCredentials(Options.Create(options), new NoOpRedactor(), TimeProvider.System);
        using var client = new GitHubApiClient(Options.Create(options), new GitSafetyGuard(NullLogger<GitSafetyGuard>.Instance), TimeSpan.FromSeconds(10), credentials);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("repos/acme/web", Ct)).Status);
        var first = Assert.Single(github.IssuedInstallationTokens);
        Assert.Equal(1, github.AccessTokenPosts);

        github.RevokedTokens[first] = true;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("repos/acme/web", Ct)).Status);
        Assert.Equal(1, github.AccessTokenPosts);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("repos/acme/web", Ct)).Status);
        Assert.Equal(2, github.AccessTokenPosts);
        var second = Assert.Single(github.IssuedInstallationTokens, t => t != first);
        Assert.Contains(github.Requests, r => r.Kind == "repo:acme/web" && r.Authorization == "Bearer " + second);
    }

    private static async Task<FakeGitHub> StartGitHubAsync()
    {
        var github = await FakeGitHub.StartAsync(Ct);
        github.Installations[11] = new FakeGitHub.FakeInstallation("acme", "User", ["web"]);
        github.Installations[22] = new FakeGitHub.FakeInstallation("octo", "Organization", ["x"]);
        return github;
    }

    private GitHubOptions AppOptions(FakeGitHub github, string cloneBaseUrl)
    {
        var options = new GitHubOptions
        {
            ApiUrl = github.BaseUrl,
            CloneBaseUrl = cloneBaseUrl,
            WorkspacesDirectory = Path.Combine(_root, "ws-" + Guid.NewGuid().ToString("N")[..8]),
        };
        options.UseApp(new GitHubAppCredentials(FakeGitHub.AppId, FakeGitHub.AppSlug, FakeGitHub.AppPem));
        return options;
    }

    private static RepositoryWorkspace Workspace(GitHubOptions options, GitHubCredentials credentials) =>
        new(Options.Create(options), NullLogger<RepositoryWorkspace>.Instance, new GitSafetyGuard(NullLogger<GitSafetyGuard>.Instance), new NoOpRedactor(), credentials);

    /// <summary><c>Basic base64(x-access-token:&lt;token&gt;)</c> → token.</summary>
    private static string TokenOfBasic(string authorization)
    {
        Assert.StartsWith("Basic ", authorization, StringComparison.Ordinal);
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization["Basic ".Length..]));
        Assert.StartsWith("x-access-token:", decoded, StringComparison.Ordinal);
        return decoded["x-access-token:".Length..];
    }

    public void Dispose() => LocalGitRepos.DeleteDirectory(_root);

    private sealed class NoOpRedactor : ISecretRedactor
    {
        public string Redact(string value) => value;
    }
}
