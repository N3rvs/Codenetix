using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.Host.Access;
using CodeNetix.Host.Features.Auth;
using CodeNetix.Host.Features.ConnectGitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Pruebas de la historia 10.6: inicio de sesión con GitHub (OAuth user-to-server con PKCE y <c>state</c>),
/// cookie HttpOnly firmada, anti-CSRF en mutaciones, propietaria y lista blanca / organización.
/// </summary>
public sealed class GitHubLoginTests : IAsyncDisposable
{
    private const string Origin = "http://localhost";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-auth-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _dataDirectory;
    private readonly string _webRoot;

    public GitHubLoginTests()
    {
        _dataDirectory = Path.Combine(_root, "data");
        _webRoot = Path.Combine(_root, "wwwroot");
        Directory.CreateDirectory(_webRoot);
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><html><body>Panel</body></html>");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Owner_can_login_with_github_receives_httponly_cookie_and_accesses_api()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);

        using var browser = CreateBrowser(factory);
        var (state, codeChallenge) = await StartLoginAsync(browser);
        Assert.False(string.IsNullOrWhiteSpace(codeChallenge));

        // La propietaria de la app en FakeGitHub es "octocat".
        var code = "oauth_owner_" + Guid.NewGuid().ToString("N");
        factory.GitHub!.OAuthCodes[code] = new FakeGitHub.FakeOAuthUser(1, "octocat", "https://avatars.example/octocat.png");

        using var callback = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={code}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location!.ToString());

        var setCookies = callback.Headers.GetValues("Set-Cookie").ToList();
        var sessionCookie = Assert.Single(setCookies, c => c.StartsWith(GitHubSessionService.SessionCookieName + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", sessionCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", sessionCookie, StringComparison.OrdinalIgnoreCase);

        // GET /api/auth/session devuelve el usuario sin token de GitHub.
        using var sessionResp = await browser.GetAsync(AuthEndpoint.SessionRoute, Ct);
        Assert.Equal(HttpStatusCode.OK, sessionResp.StatusCode);
        var session = await sessionResp.Content.ReadFromJsonAsync<AuthSessionResponse>(Ct);
        Assert.NotNull(session);
        Assert.True(session.Authenticated);
        Assert.Equal("github", session.Method);
        Assert.True(session.GitHubConnected);
        Assert.Equal("octocat", session.OwnerLogin);
        Assert.NotNull(session.User);
        Assert.Equal("octocat", session.User.Login);
        Assert.True(session.User.IsOwner);
        Assert.False(string.IsNullOrWhiteSpace(session.CsrfToken));

        // Con la cookie de sesión puede leer /api/runs.
        using var runs = await browser.GetAsync("/api/runs", Ct);
        Assert.Equal(HttpStatusCode.OK, runs.StatusCode);
    }

    [Fact]
    public async Task Invalid_or_expired_state_is_rejected_and_state_is_single_use()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);

        using var browser = CreateBrowser(factory);
        var (state, _) = await StartLoginAsync(browser);

        using var invalid = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code=any&state=inventado", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // Consumir una vez el state válido y reintentar con el mismo state → rechazo.
        var code = "oauth_once_" + Guid.NewGuid().ToString("N");
        factory.GitHub!.OAuthCodes[code] = new FakeGitHub.FakeOAuthUser(1, "octocat", "https://avatars.example/octocat.png");
        using var first = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={code}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);

        using var replay = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={code}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task Disallowed_user_gets_403_with_owner_contact_message()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);

        using var browser = CreateBrowser(factory);
        var (state, _) = await StartLoginAsync(browser);

        var code = "oauth_stranger_" + Guid.NewGuid().ToString("N");
        factory.GitHub!.OAuthCodes[code] = new FakeGitHub.FakeOAuthUser(99, "intruso", "https://avatars.example/intruso.png");

        using var callback = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={code}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, callback.StatusCode);
        var body = await callback.Content.ReadAsStringAsync(Ct);
        Assert.Contains("No tienes acceso a este CodeNetix. Pide acceso a octocat", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Allowed_user_and_org_member_can_login_but_only_owner_can_edit_access_policy()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);

        using var admin = factory.CreateAuthorizedClient();
        using var putPolicy = await admin.PutAsJsonAsync(
            AuthEndpoint.AccessPolicyRoute,
            new UpdateAccessPolicyRequest(["alice"], "acme-org"),
            Ct);
        Assert.Equal(HttpStatusCode.OK, putPolicy.StatusCode);

        // "alice" está en la lista blanca → entra, pero no es propietaria → 403 al editar acceso.
        using var aliceBrowser = CreateBrowser(factory);
        var (aliceState, _) = await StartLoginAsync(aliceBrowser);
        var aliceCode = "oauth_alice_" + Guid.NewGuid().ToString("N");
        factory.GitHub!.OAuthCodes[aliceCode] = new FakeGitHub.FakeOAuthUser(2, "alice", "https://avatars.example/alice.png");
        using var aliceCb = await aliceBrowser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={aliceCode}&state={aliceState}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, aliceCb.StatusCode);

        var aliceSession = await aliceBrowser.GetFromJsonAsync<AuthSessionResponse>(AuthEndpoint.SessionRoute, Ct);
        Assert.NotNull(aliceSession);
        Assert.False(aliceSession.User!.IsOwner);

        using var aliceEdit = new HttpRequestMessage(HttpMethod.Put, AuthEndpoint.AccessPolicyRoute)
        {
            Content = JsonContent.Create(new UpdateAccessPolicyRequest(["alice", "bob"], null)),
        };
        aliceEdit.Headers.Add(GitHubSessionService.CsrfHeaderName, aliceSession.CsrfToken);
        using var aliceEditResp = await aliceBrowser.SendAsync(aliceEdit, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, aliceEditResp.StatusCode);

        // "bob" es miembro de "acme-org" → entra.
        using var bobBrowser = CreateBrowser(factory);
        var (bobState, _) = await StartLoginAsync(bobBrowser);
        var bobCode = "oauth_bob_" + Guid.NewGuid().ToString("N");
        factory.GitHub!.OAuthCodes[bobCode] = new FakeGitHub.FakeOAuthUser(3, "bob", "https://avatars.example/bob.png", ["acme-org"]);
        using var bobCb = await bobBrowser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={bobCode}&state={bobState}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, bobCb.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_api_request_returns_401_and_admin_token_still_works()
    {
        await using var factory = CreateFactory();
        using var anonymous = factory.CreateClient();
        using var unauth = await anonymous.GetAsync("/api/runs", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using var admin = factory.CreateAuthorizedClient();
        using var ok = await admin.GetAsync("/api/runs", Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task State_changing_requests_with_cookie_require_valid_csrf_token_and_logout_clears_session()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);

        using var browser = CreateBrowser(factory);
        var (state, _) = await StartLoginAsync(browser);
        var code = "oauth_csrf_" + Guid.NewGuid().ToString("N");
        factory.GitHub!.OAuthCodes[code] = new FakeGitHub.FakeOAuthUser(1, "octocat", "https://avatars.example/octocat.png");
        using var cb = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={code}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);

        var session = await browser.GetFromJsonAsync<AuthSessionResponse>(AuthEndpoint.SessionRoute, Ct);
        Assert.NotNull(session?.CsrfToken);

        // POST/PUT sin X-CSRF-Token → 403 Forbidden.
        using var missingCsrf = await browser.PutAsJsonAsync(
            AuthEndpoint.AccessPolicyRoute,
            new UpdateAccessPolicyRequest(["alice"], null),
            Ct);
        Assert.Equal(HttpStatusCode.Forbidden, missingCsrf.StatusCode);

        // PUT con X-CSRF-Token válido → 200 OK.
        using var validPut = new HttpRequestMessage(HttpMethod.Put, AuthEndpoint.AccessPolicyRoute)
        {
            Content = JsonContent.Create(new UpdateAccessPolicyRequest(["alice"], null)),
        };
        validPut.Headers.Add(GitHubSessionService.CsrfHeaderName, session.CsrfToken);
        using var validResp = await browser.SendAsync(validPut, Ct);
        Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);

        // Cerrar sesión con CSRF → 204 y la siguiente petición a /api/runs da 401.
        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, AuthEndpoint.LogoutRoute);
        logoutReq.Headers.Add(GitHubSessionService.CsrfHeaderName, session.CsrfToken);
        using var logoutResp = await browser.SendAsync(logoutReq, Ct);
        Assert.Equal(HttpStatusCode.NoContent, logoutResp.StatusCode);

        using var afterLogout = await browser.GetAsync("/api/runs", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [Fact]
    public async Task Callback_error_other_than_access_denied_redirects_with_reason_callback()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);
        using var browser = CreateBrowser(factory);

        async Task<string> RedirectOfAsync(string error)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{AuthEndpoint.GitHubCallbackRoute}?error={error}");
            request.Headers.Add("Accept", "text/html");
            using var response = await browser.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            return response.Headers.Location!.ToString();
        }

        Assert.Equal("/?auth=error&reason=callback", await RedirectOfAsync("redirect_uri_mismatch"));
        Assert.Equal("/?auth=error&reason=denied", await RedirectOfAsync("access_denied"));
    }

    [Fact]
    public async Task Login_redirect_does_not_send_scope_even_with_an_allowed_organization()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);
        using var admin = factory.CreateAuthorizedClient();
        using var put = await admin.PutAsJsonAsync(AuthEndpoint.AccessPolicyRoute, new UpdateAccessPolicyRequest([], "acme-org"), Ct);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var browser = CreateBrowser(factory);
        using var login = await browser.GetAsync(AuthEndpoint.GitHubLoginRoute, Ct);
        Assert.False(QueryHelpers.ParseQuery(login.Headers.Location!.Query).ContainsKey("scope"));
    }

    [Fact]
    public async Task Hub_negotiate_with_session_cookie_does_not_need_csrf_but_api_posts_still_do()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);
        using var browser = await LoginAsync(factory, new FakeGitHub.FakeOAuthUser(1, "octocat", "https://avatars.example/octocat.png"));

        using var negotiate = await browser.PostAsync("/hubs/runs/negotiate?negotiateVersion=1", null, Ct);
        Assert.NotEqual(HttpStatusCode.Forbidden, negotiate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);

        // Solo la ruta exacta de negotiate: otro POST bajo /hubs o a /api sin CSRF sigue dando 403.
        using var otherHub = await browser.PostAsync("/hubs/runs/otra", null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, otherHub.StatusCode);
        using var api = await browser.PutAsJsonAsync(AuthEndpoint.AccessPolicyRoute, new UpdateAccessPolicyRequest(["alice"], null), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, api.StatusCode);
    }

    [Fact]
    public async Task Organization_owned_app_has_no_owner_until_the_admin_token_sets_a_person()
    {
        await using var factory = CreateFactory();
        factory.GitHub!.AppOwnerLogin = "acme-org";
        factory.GitHub.AppOwnerType = "Organization";
        await ConnectAppAsync(factory);

        using var admin = factory.CreateAuthorizedClient();
        var policy = await admin.GetFromJsonAsync<AccessPolicyResponse>(AuthEndpoint.AccessPolicyRoute, Ct);
        Assert.NotNull(policy);
        Assert.Null(policy.OwnerLogin);
        Assert.True(policy.CanEditOwner);

        // La organización no puede entrar como propietaria.
        using var orgBrowser = CreateBrowser(factory);
        var (orgState, _) = await StartLoginAsync(orgBrowser);
        var orgCode = "oauth_org_" + Guid.NewGuid().ToString("N");
        factory.GitHub.OAuthCodes[orgCode] = new FakeGitHub.FakeOAuthUser(50, "acme-org", "https://avatars.example/acme.png");
        using var orgCb = await orgBrowser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={orgCode}&state={orgState}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, orgCb.StatusCode);

        // El token fija a una persona como propietaria.
        using var setOwner = await admin.PutAsJsonAsync(
            AuthEndpoint.AccessPolicyRoute,
            new UpdateAccessPolicyRequest([], null, "@carol"),
            Ct);
        Assert.Equal(HttpStatusCode.OK, setOwner.StatusCode);
        Assert.Equal("carol", (await setOwner.Content.ReadFromJsonAsync<AccessPolicyResponse>(Ct))!.OwnerLogin);

        using var invalid = await admin.PutAsJsonAsync(
            AuthEndpoint.AccessPolicyRoute,
            new UpdateAccessPolicyRequest([], null, "no es válido!"),
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var carol = await LoginAsync(factory, new FakeGitHub.FakeOAuthUser(60, "carol", "https://avatars.example/carol.png"));
        var session = await carol.GetFromJsonAsync<AuthSessionResponse>(AuthEndpoint.SessionRoute, Ct);
        Assert.True(session!.User!.IsOwner);

        using var edit = new HttpRequestMessage(HttpMethod.Put, AuthEndpoint.AccessPolicyRoute)
        {
            Content = JsonContent.Create(new UpdateAccessPolicyRequest(["alice"], null)),
        };
        edit.Headers.Add(GitHubSessionService.CsrfHeaderName, session.CsrfToken);
        using var editResp = await carol.SendAsync(edit, Ct);
        Assert.Equal(HttpStatusCode.OK, editResp.StatusCode);
        Assert.False((await editResp.Content.ReadFromJsonAsync<AccessPolicyResponse>(Ct))!.CanEditOwner);

        // Una sesión de GitHub, aunque sea la propietaria, no puede cambiar la propietaria.
        using var steal = new HttpRequestMessage(HttpMethod.Put, AuthEndpoint.AccessPolicyRoute)
        {
            Content = JsonContent.Create(new UpdateAccessPolicyRequest(["alice"], null, "mallory")),
        };
        steal.Headers.Add(GitHubSessionService.CsrfHeaderName, session.CsrfToken);
        using var stealResp = await carol.SendAsync(steal, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, stealResp.StatusCode);
        var after = await admin.GetFromJsonAsync<AccessPolicyResponse>(AuthEndpoint.AccessPolicyRoute, Ct);
        Assert.Equal("carol", after!.OwnerLogin);
    }

    [Fact]
    public async Task Organization_membership_is_checked_with_the_memberships_endpoint_and_only_active_counts()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);
        using var admin = factory.CreateAuthorizedClient();
        using var put = await admin.PutAsJsonAsync(AuthEndpoint.AccessPolicyRoute, new UpdateAccessPolicyRequest([], "acme-org"), Ct);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        async Task<HttpStatusCode> CallbackOfAsync(FakeGitHub.FakeOAuthUser user)
        {
            using var browser = CreateBrowser(factory);
            var (state, _) = await StartLoginAsync(browser);
            var code = "oauth_m_" + Guid.NewGuid().ToString("N");
            factory.GitHub!.OAuthCodes[code] = user;
            using var cb = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={code}&state={state}", Ct);
            return cb.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Redirect, await CallbackOfAsync(new(10, "active-member", "x", ["acme-org"])));
        Assert.Equal(HttpStatusCode.Forbidden, await CallbackOfAsync(new(11, "pending-member", "x", null, ["acme-org"])));
        Assert.Equal(HttpStatusCode.Forbidden, await CallbackOfAsync(new(12, "outsider", "x")));
    }

    private static async Task<HttpClient> LoginAsync(CodeNetixFactory factory, FakeGitHub.FakeOAuthUser user)
    {
        var browser = CreateBrowser(factory);
        var (state, _) = await StartLoginAsync(browser);
        var code = "oauth_login_" + Guid.NewGuid().ToString("N");
        factory.GitHub!.OAuthCodes[code] = user;
        using var cb = await browser.GetAsync($"{AuthEndpoint.GitHubCallbackRoute}?code={code}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);
        return browser;
    }

    private CodeNetixFactory CreateFactory()
    {
        var fake = _fakeGitHub ??= FakeGitHub.StartAsync().GetAwaiter().GetResult();
        var settings = new Dictionary<string, string?>(CodeNetixFactory.CompleteSettings)
        {
            [CodeNetixFactory.CloneBaseUrlKey] = fake.BaseUrl,
        };
        return new CodeNetixFactory(_dataDirectory, _webRoot, settings, gitHub: fake);
    }

    private FakeGitHub? _fakeGitHub;

    private static HttpClient CreateBrowser(CodeNetixFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
        });

    private static async Task ConnectAppAsync(CodeNetixFactory factory)
    {
        using var admin = factory.CreateAuthorizedClient();
        using var manifestResp = await admin.PostAsJsonAsync(ConnectGitHubEndpoint.ManifestRoute, new { origin = Origin }, Ct);
        manifestResp.EnsureSuccessStatusCode();
        var manifest = JsonDocument.Parse(await manifestResp.Content.ReadAsStringAsync(Ct)).RootElement;
        var state = manifest.GetProperty("state").GetString()!;

        using var browser = CreateBrowser(factory);
        using var callback = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
    }

    private static async Task<(string State, string CodeChallenge)> StartLoginAsync(HttpClient browser)
    {
        using var login = await browser.GetAsync(AuthEndpoint.GitHubLoginRoute, Ct);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var location = login.Headers.Location!;
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        return (query["state"].ToString(), query["code_challenge"].ToString());
    }

    public async ValueTask DisposeAsync()
    {
        if (_fakeGitHub is not null)
        {
            await _fakeGitHub.DisposeAsync();
        }
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Limpieza de mejor esfuerzo.
        }

        return;
    }
}
