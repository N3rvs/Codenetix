import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  ApiHttpError,
  createGitHubAppManifest,
  describeGitHubReturn,
  fetchGitHubConnection,
  fetchGitHubIssues,
  fetchGitHubRepositories,
  filterRepositories,
  GITHUB_RETURN_MESSAGES,
  stripGitHubReturnParams,
  submitManifestForm,
  type FormDocument,
} from '../api/client'
import type {
  GitHubConnectionResponse,
  GitHubIssueResponse,
  GitHubRepositoryResponse,
  SecretSettingResponse,
} from '../api/generated'
import { GitHubReturnBanner } from '../App'
import {
  chooseReposUrl,
  describeGitHubMode,
  GitHubConnection,
  startGitHubConnect,
} from '../components/GitHubConnection'
import { LaunchWorkModal } from '../components/LaunchWorkModal'
import { IssueList, NO_ISSUES_MESSAGE, NO_REPOS_MESSAGE, RepoIssuePicker } from '../components/RepoIssuePicker'
import { describeSecretStatus, SecretsSettings, TOKEN_IGNORED_NOTICE } from '../components/SecretsSettings'

const NOT_CONNECTED: GitHubConnectionResponse = {
  mode: 'None',
  tokenSource: 'None',
  tokenVariable: null,
  panelTokenIgnored: false,
  app: null,
  installations: [],
  installationsError: null,
}

const CONNECTED: GitHubConnectionResponse = {
  mode: 'App',
  tokenSource: 'Panel',
  tokenVariable: null,
  panelTokenIgnored: true,
  app: {
    slug: 'codenetix-a1b2c3',
    account: 'octocat',
    accountType: 'User',
    htmlUrl: 'https://github.com/apps/codenetix-a1b2c3',
    installUrl: 'https://github.com/apps/codenetix-a1b2c3/installations/new',
    settingsUrl: 'https://github.com/settings/apps/codenetix-a1b2c3',
    installed: true,
  },
  installations: [
    {
      id: 99,
      account: 'acme',
      accountType: 'Organization',
      allRepositories: false,
      suspended: false,
      manageUrl: 'https://github.com/organizations/acme/settings/installations/99',
    },
  ],
  installationsError: null,
}

const REPOS: GitHubRepositoryResponse[] = [
  { fullName: 'acme/api', owner: 'acme', name: 'api', private: true, defaultBranch: 'main', htmlUrl: 'https://github.com/acme/api' },
  { fullName: 'acme/web', owner: 'acme', name: 'web', private: false, defaultBranch: 'main', htmlUrl: 'https://github.com/acme/web' },
  { fullName: 'octo/tools', owner: 'octo', name: 'tools', private: false, defaultBranch: 'dev', htmlUrl: 'https://github.com/octo/tools' },
]

const ISSUES: GitHubIssueResponse[] = [
  { number: 12, title: 'El botón Guardar no hace nada', htmlUrl: 'https://github.com/acme/web/issues/12', labels: ['bug'], updatedAt: '2026-12-02T10:00:00Z' },
  { number: 7, title: 'Typo en la portada', htmlUrl: 'https://github.com/acme/web/issues/7', labels: [], updatedAt: '2026-12-01T10:00:00Z' },
]

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

/** Documento mínimo que registra el formulario creado y si se envió. */
function fakeDocument() {
  const appended: Array<Record<string, unknown>> = []
  const doc: FormDocument = {
    createElement(tagName) {
      const children: unknown[] = []
      const element: Record<string, unknown> = {
        tagName,
        style: {},
        children,
        appendChild: (child: unknown) => children.push(child),
        submit: vi.fn(),
      }
      return element as unknown as HTMLElement
    },
    body: { appendChild: (node) => appended.push(node as unknown as Record<string, unknown>) },
  }
  return { doc, appended }
}

describe('Conectar con GitHub', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('pide el manifest con el origen del Panel y envía el formulario POST a GitHub', async () => {
    const fetchMock = vi.fn().mockResolvedValueOnce(
      jsonResponse({
        postUrl: 'https://github.com/organizations/acme/settings/apps/new?state=abc',
        manifest: '{"name":"CodeNetix-a1b2c3"}',
        state: 'abc',
      }),
    )
    vi.stubGlobal('fetch', fetchMock)
    const { doc, appended } = fakeDocument()

    await startGitHubConnect({ token: 'tok', organization: '  acme ', origin: 'http://localhost:5000', doc })

    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit]
    expect(url).toBe('/api/github/app/manifest')
    expect(init.method).toBe('POST')
    expect((init.headers as Record<string, string>).Authorization).toBe('Bearer tok')
    expect(JSON.parse(String(init.body))).toEqual({ organization: 'acme', origin: 'http://localhost:5000' })

    expect(appended).toHaveLength(1)
    const form = appended[0]
    expect(form.method).toBe('post')
    expect(form.action).toBe('https://github.com/organizations/acme/settings/apps/new?state=abc')
    const field = (form.children as Array<Record<string, unknown>>)[0]
    expect(field).toMatchObject({ type: 'hidden', name: 'manifest', value: '{"name":"CodeNetix-a1b2c3"}' })
    expect(form.submit).toHaveBeenCalledTimes(1)
  })

  it('sin organización envía null; un 409 (ya conectada) llega como error y no envía nada', async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(jsonResponse({ postUrl: 'https://github.com/settings/apps/new?state=s', manifest: '{}', state: 's' }))
      .mockResolvedValueOnce(jsonResponse({ detail: 'Ya hay una app de GitHub conectada.' }, 409))
    vi.stubGlobal('fetch', fetchMock)

    await createGitHubAppManifest('tok', { organization: '   ', origin: 'http://x' })
    expect(JSON.parse(String((fetchMock.mock.calls[0] as [string, RequestInit])[1].body))).toEqual({ organization: null, origin: 'http://x' })

    const { doc, appended } = fakeDocument()
    const err = await startGitHubConnect({ token: 'tok', organization: '', origin: 'http://x', doc }).catch((e: unknown) => e)
    expect(err).toBeInstanceOf(ApiHttpError)
    expect(err).toMatchObject({ status: 409, message: 'Ya hay una app de GitHub conectada.' })
    expect(appended).toHaveLength(0)
  })

  it('nunca envía el formulario a una dirección que no sea http(s)', () => {
    const { doc, appended } = fakeDocument()
    expect(() => submitManifestForm('javascript:alert(1)', '{}', doc)).toThrow()
    expect(appended).toHaveLength(0)
  })

  it('sin app: botón «Conectar con GitHub» y campo opcional de organización', () => {
    const html = renderToStaticMarkup(
      createElement(GitHubConnection, { token: 'tok', initialConnection: NOT_CONNECTED, onLogout: () => undefined }),
    )

    expect(html).toContain('>Conectar con GitHub</button>')
    expect(html).toContain('En una organización (opcional)')
    expect(html).toContain('id="github-organization"')
    expect(html).toContain('Sin conectar')
    expect(html).not.toContain('Desconectar')
  })

  it('conectada: nombre de la app, cuentas instaladas, «Elegir repos» y «Desconectar»; avisa de que el token se ignora', () => {
    const html = renderToStaticMarkup(
      createElement(GitHubConnection, { token: 'tok', initialConnection: CONNECTED, onLogout: () => undefined }),
    )

    expect(html).toContain('codenetix-a1b2c3')
    expect(html).toContain('acme (organización): los repos elegidos')
    expect(html).toContain('href="https://github.com/organizations/acme/settings/installations/99"')
    expect(html).toContain('>Elegir repos</a>')
    expect(html).toContain('>Desconectar</button>')
    expect(html).toContain('El token personal guardado se ignora mientras la app esté conectada.')
    expect(html).not.toContain('>Conectar con GitHub</button>')
  })

  it('con el token del entorno, el Panel dice que manda el entorno; sin instalaciones, «Elegir repos» va a la instalación', () => {
    const envWins: GitHubConnectionResponse = {
      ...CONNECTED,
      mode: 'Token',
      tokenSource: 'Environment',
      tokenVariable: 'CODENETIX__GitHub__Token',
      panelTokenIgnored: false,
      installations: [],
    }
    const html = renderToStaticMarkup(createElement(GitHubConnection, { token: 'tok', initialConnection: envWins, onLogout: () => undefined }))

    expect(html).toContain('La variable CODENETIX__GitHub__Token')
    expect(html).toContain('tiene prioridad')
    expect(chooseReposUrl(envWins)).toBe(CONNECTED.app!.installUrl)
    expect(chooseReposUrl(CONNECTED)).toBe(CONNECTED.installations[0].manageUrl)
  })

  it('describe el token detectado en el equipo y sigue ofreciendo «Conectar con GitHub»', () => {
    const detected: GitHubConnectionResponse = { ...NOT_CONNECTED, mode: 'Token', tokenSource: 'StandardVariable', tokenVariable: 'GITHUB_TOKEN' }

    expect(describeGitHubMode(detected)).toContain('detectado en tu equipo (GITHUB_TOKEN)')
    const html = renderToStaticMarkup(createElement(GitHubConnection, { token: 'tok', initialConnection: detected, onLogout: () => undefined }))
    expect(html).toContain('>Conectar con GitHub</button>')
  })

  it('GET /api/github/connection con Bearer', async () => {
    const fetchMock = vi.fn().mockResolvedValueOnce(jsonResponse(CONNECTED))
    vi.stubGlobal('fetch', fetchMock)

    expect(await fetchGitHubConnection('tok')).toEqual(CONNECTED)
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit]
    expect(url).toBe('/api/github/connection')
    expect((init.headers as Record<string, string>).Authorization).toBe('Bearer tok')
  })
})

describe('Vuelta desde GitHub (?github=)', () => {
  it('connected → éxito; error con código conocido → su mensaje; desconocido → genérico; otra URL → nada', () => {
    expect(describeGitHubReturn('?github=connected')).toEqual({ kind: 'success', message: GITHUB_RETURN_MESSAGES.connected })
    expect(describeGitHubReturn('?github=error&reason=state')).toEqual({ kind: 'error', message: GITHUB_RETURN_MESSAGES.state })
    expect(describeGitHubReturn('?github=error&reason=exchange')?.message).toBe(GITHUB_RETURN_MESSAGES.exchange)
    expect(describeGitHubReturn('?github=error&reason=installation')?.message).toBe(GITHUB_RETURN_MESSAGES.installation)
    expect(describeGitHubReturn('?github=error&reason=<script>')).toEqual({
      kind: 'error',
      message: 'No se ha podido conectar con GitHub. Vuelve a intentarlo.',
    })
    expect(describeGitHubReturn('?github=error&reason=connected')?.kind).toBe('error')
    expect(describeGitHubReturn('?tab=history')).toBeNull()
    expect(describeGitHubReturn('')).toBeNull()
  })

  it('busy, requested y la app huérfana tras storage/conflict (con slug solo si es seguro)', () => {
    expect(describeGitHubReturn('?github=error&reason=busy')).toEqual({ kind: 'error', message: GITHUB_RETURN_MESSAGES.busy })
    const requested = describeGitHubReturn('?github=error&reason=requested')
    expect(requested?.message).toBe(
      'Has solicitado la instalación; un administrador de la organización tiene que aprobarla en GitHub. Cuando la apruebe, pulsa «Elegir repos» o recarga Configuración.',
    )
    expect(requested?.kind).toBe('success')

    const storage = describeGitHubReturn('?github=error&reason=storage&app=codenetix-ab12cd')
    expect(storage?.message).toContain(GITHUB_RETURN_MESSAGES.storage)
    expect(storage?.message).toContain('la app «codenetix-ab12cd»')
    expect(storage?.message).toContain('Settings → Developer settings → GitHub Apps')

    const conflict = describeGitHubReturn('?github=error&reason=conflict&app=%3Cscript%3E')
    expect(conflict?.message).toContain('la app que acabas de crear')
    expect(conflict?.message).not.toContain('<script>')

    expect(describeGitHubReturn('?github=error&reason=state&app=codenetix-ab12cd')?.message).toBe(GITHUB_RETURN_MESSAGES.state)
  })

  it('limpia la URL sin tocar el resto de parámetros', () => {
    expect(stripGitHubReturnParams('http://localhost:5000/?github=error&reason=storage&app=codenetix-x')).toBe('/')
    expect(stripGitHubReturnParams('http://localhost:5000/?github=error&reason=state')).toBe('/')
    expect(stripGitHubReturnParams('http://localhost:5000/?tab=history&github=connected#x')).toBe('/?tab=history#x')
  })

  it('el aviso se pinta como éxito o como alerta', () => {
    const ok = renderToStaticMarkup(
      createElement(GitHubReturnBanner, { notice: { kind: 'success', message: 'GitHub conectado.' }, onDismiss: () => undefined }),
    )
    expect(ok).toContain('role="status"')
    expect(ok).toContain('GitHub conectado.')

    const ko = renderToStaticMarkup(
      createElement(GitHubReturnBanner, { notice: { kind: 'error', message: GITHUB_RETURN_MESSAGES.state }, onDismiss: () => undefined }),
    )
    expect(ko).toContain('role="alert"')
  })
})

describe('Configuración: token como alternativa avanzada y variables del equipo', () => {
  it('el token personal queda en «Usar un token en su lugar (avanzado)» con el aviso', () => {
    const html = renderToStaticMarkup(
      createElement(SecretsSettings, {
        mode: 'modal',
        open: true,
        token: 'tok',
        initialSettings: {
          status: 'Ready',
          reasons: [],
          keysMissing: false,
          secrets: [
            { id: 'GitHubToken', configured: false, source: 'None', editable: true, environmentVariable: 'CODENETIX__GitHub__Token', hint: null, detectedVariable: null },
            { id: 'AnthropicApiKey', configured: true, source: 'StandardVariable', editable: true, environmentVariable: 'CODENETIX__Providers__Anthropic__ApiKey', hint: '…WXYZ', detectedVariable: 'ANTHROPIC_API_KEY' },
            { id: 'OpenAIApiKey', configured: false, source: 'None', editable: true, environmentVariable: 'CODENETIX__Providers__OpenAI__ApiKey', hint: null, detectedVariable: null },
          ],
          notice: null,
          checks: [],
        },
        onSaved: () => undefined,
        onLogout: () => undefined,
      }),
    )

    expect(html).toContain('<summary>Usar un token en su lugar (avanzado)</summary>')
    expect(html).toContain(TOKEN_IGNORED_NOTICE)
    expect(html).toMatch(/<details class="secret-advanced"><summary>[\s\S]*id="secret-GitHubToken"[\s\S]*<\/details>/)
    expect(html).toContain('Detectada en tu equipo (ANTHROPIC_API_KEY), termina en …WXYZ')
    expect(html).not.toMatch(/<input id="secret-AnthropicApiKey"[^>]*disabled=""/)
    // La sección de GitHub está (cargando su estado).
    expect(html).toContain('Comprobando la conexión con GitHub…')
  })

  it('describe el origen «variable del equipo» sin el valor', () => {
    const secret: SecretSettingResponse = {
      id: 'OpenAIApiKey',
      configured: true,
      source: 'StandardVariable',
      editable: true,
      environmentVariable: 'CODENETIX__Providers__OpenAI__ApiKey',
      hint: '…1234',
      detectedVariable: 'OPENAI_API_KEY',
    }
    expect(describeSecretStatus(secret)).toBe(
      'Detectada en tu equipo (OPENAI_API_KEY), termina en …1234. Si pegas otra aquí, se usará la del Panel.',
    )
  })
})

describe('Mis repos', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('filtra los repos por nombre sin distinguir mayúsculas', () => {
    expect(filterRepositories(REPOS, '  ACME ').map((r) => r.fullName)).toEqual(['acme/api', 'acme/web'])
    expect(filterRepositories(REPOS, 'tools').map((r) => r.fullName)).toEqual(['octo/tools'])
    expect(filterRepositories(REPOS, '')).toHaveLength(3)
  })

  it('pide repos e issues con Bearer y codifica owner/repo', async () => {
    const fetchMock = vi.fn().mockResolvedValueOnce(jsonResponse(REPOS)).mockResolvedValueOnce(jsonResponse(ISSUES))
    vi.stubGlobal('fetch', fetchMock)

    expect(await fetchGitHubRepositories('tok')).toEqual(REPOS)
    expect(await fetchGitHubIssues('tok', 'acme', 'web')).toEqual(ISSUES)
    expect(fetchMock.mock.calls[0][0]).toBe('/api/github/repositories')
    expect(fetchMock.mock.calls[1][0]).toBe('/api/github/repositories/acme/web/issues')
  })

  it('pinta repos, issues abiertas y un botón «Arreglar» por issue', () => {
    const html = renderToStaticMarkup(
      createElement(RepoIssuePicker, {
        token: 'tok',
        onFix: () => undefined,
        onLogout: () => undefined,
        initialRepositories: REPOS,
        initialSelected: 'acme/web',
        initialIssues: ISSUES,
      }),
    )

    expect(html).toContain('placeholder="Busca por nombre…"')
    for (const repo of REPOS) {
      expect(html).toContain(repo.fullName)
    }
    expect(html).toContain('aria-selected="true"')
    expect(html).toContain('Issues abiertas de acme/web')
    expect(html).toContain('El botón Guardar no hace nada')
    expect(html).toContain('href="https://github.com/acme/web/issues/12"')
    expect(html.match(/>Arreglar<\/button>/g)).toHaveLength(2)
    expect(html).toContain('>bug<')
  })

  it('«Arreglar» lanza el trabajo con la URL de la issue; mientras se lanza, se desactiva', () => {
    const onFix = vi.fn()
    const element = IssueList({ issues: ISSUES, disabled: false, onFix })
    // Sin DOM: se busca el botón en el árbol de React y se invoca su onClick.
    const buttons: Array<{ props: { onClick?: () => void; children?: unknown; disabled?: boolean } }> = []
    const walk = (node: unknown) => {
      if (Array.isArray(node)) {
        node.forEach(walk)
        return
      }
      if (node && typeof node === 'object' && 'props' in node) {
        const props = (node as { props: { children?: unknown } }).props
        if ((node as { type?: unknown }).type === 'button') {
          buttons.push(node as never)
        }
        walk(props.children)
      }
    }
    walk(element)
    const fix = buttons.filter((b) => b.props.children === 'Arreglar')
    expect(fix).toHaveLength(2)
    fix[0].props.onClick?.()
    expect(onFix).toHaveBeenCalledWith('https://github.com/acme/web/issues/12')

    const busy = renderToStaticMarkup(
      createElement(RepoIssuePicker, {
        token: 'tok',
        disabled: true,
        onFix,
        onLogout: () => undefined,
        initialRepositories: REPOS,
        initialSelected: 'acme/web',
        initialIssues: ISSUES,
      }),
    )
    expect(busy).toMatch(/<button[^>]*disabled=""[^>]*>Arreglar<\/button>/)
  })

  it('estados: cargando, sin repos (con «Elegir repos»), sin issues', () => {
    const loading = renderToStaticMarkup(
      createElement(RepoIssuePicker, { token: 'tok', onFix: () => undefined, onLogout: () => undefined }),
    )
    expect(loading).toContain('Cargando tus repos…')

    const empty = renderToStaticMarkup(
      createElement(RepoIssuePicker, {
        token: 'tok',
        onFix: () => undefined,
        onLogout: () => undefined,
        initialRepositories: [],
        initialChooseReposUrl: CONNECTED.app!.installUrl,
      }),
    )
    expect(empty).toContain(NO_REPOS_MESSAGE)
    expect(empty).toContain(`href="${CONNECTED.app!.installUrl}"`)
    expect(empty).toContain('>Elegir repos</a>')

    const noIssues = renderToStaticMarkup(
      createElement(RepoIssuePicker, {
        token: 'tok',
        onFix: () => undefined,
        onLogout: () => undefined,
        initialRepositories: REPOS,
        initialSelected: 'octo/tools',
        initialIssues: [],
      }),
    )
    expect(noIssues).toContain(NO_ISSUES_MESSAGE)
    expect(noIssues).not.toContain('>Arreglar</button>')
  })

  it('«Lanzar trabajo» abre «Mis repos» cuando se pide y mantiene «Pegar enlace»', () => {
    const html = renderToStaticMarkup(
      createElement(LaunchWorkModal, {
        open: true,
        token: 'tok',
        initialTab: 'repos',
        onClose: () => undefined,
        onRunLaunched: () => undefined,
        onRefreshRuns: () => undefined,
        onLogout: () => undefined,
      }),
    )

    expect(html).toContain('role="tablist"')
    expect(html).toMatch(/aria-selected="true"[^>]*>Mis repos<\/button>/)
    expect(html).toContain('>Pegar enlace</button>')
    expect(html).toContain('Cargando tus repos…')
    expect(html).not.toContain('placeholder="https://github.com/owner/repo/issues/123"')
  })
})
