import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  fetchCiWatchOverview,
  fetchRunChecks,
  PR_CHECKS_MAX_POLL_DURATION_MS,
  PR_CHECKS_POLL_INTERVAL_MS,
  setCiWatchedRepository,
  UnauthorizedError,
} from '../api/client'
import type {
  CiFailureInfo,
  CiWatchOverviewResponse,
  GitHubRepositoryResponse,
  IgnoredEventSummary,
  RunChecksResponse,
  RunResponse,
  RunSummary,
} from '../api/generated'
import {
  CI_APP_PERMISSION_ADVICE,
  CI_OUTCOME_LABELS,
  CiFailureCard,
  CiWatchView,
  NO_WATCHED_REPOS_MESSAGE,
} from '../components/CiWatchView'
import { IgnoredEventsList } from '../components/IgnoredEventsList'
import {
  COMMIT_CHECKS_STATE_LABELS,
  pollPullRequestChecks,
  PullRequestChecks,
} from '../components/PullRequestChecks'
import {
  executeToggleCiWatch,
  RepoIssuePicker,
  RepoWatchSwitch,
} from '../components/RepoIssuePicker'
import { RunHistoryDetail, RunHistoryView } from '../components/RunHistoryView'
import { filterHistoryRuns, getRunOrigin, RUN_ORIGIN_LABELS } from '../history/runMetrics'
import { buildStageIdToNodeMap } from '../terminal/stageOutput'

const REPOS: GitHubRepositoryResponse[] = [
  {
    fullName: 'acme/api',
    owner: 'acme',
    name: 'api',
    private: true,
    defaultBranch: 'main',
    htmlUrl: 'https://github.com/acme/api',
  },
  {
    fullName: 'acme/web',
    owner: 'acme',
    name: 'web',
    private: false,
    defaultBranch: 'main',
    htmlUrl: 'https://github.com/acme/web',
  },
]

const RUN_ID = '11111111-1111-1111-1111-111111111111'

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

function makeChecks(overrides: Partial<RunChecksResponse> = {}): RunChecksResponse {
  return {
    state: 'Pending',
    total: 2,
    succeeded: 1,
    failed: 0,
    pending: 1,
    commitSha: 'abcdef0123456789',
    checksUrl: 'https://github.com/acme/api/pull/12/checks',
    checks: [
      { name: 'build', state: 'Success', url: 'https://github.com/acme/api/runs/100' },
      { name: 'deploy-preview', state: 'Pending', url: 'https://github.com/acme/api/runs/101' },
    ],
    missingPermission: false,
    reason: null,
    permissionAdvice: null,
    appSettingsUrl: null,
    ...overrides,
  }
}

function makeFailure(overrides: Partial<CiFailureInfo> = {}): CiFailureInfo {
  return {
    id: 'fail-1',
    repository: 'acme/api',
    workflowId: 77,
    workflow: 'CI Backend',
    workflowRunId: 9001,
    runNumber: 45,
    branch: 'main',
    headSha: '9876543210fedcba',
    event: 'push',
    conclusion: 'failure',
    runUrl: 'https://github.com/acme/api/actions/runs/9001',
    failedAt: '2026-12-03T10:15:00Z',
    detectedAt: '2026-12-03T10:16:00Z',
    outcome: 'RunLaunched',
    detail: 'Evento aceptado y Ejecución lanzada.',
    eventId: '22222222-2222-2222-2222-222222222222',
    runId: RUN_ID,
    ...overrides,
  }
}

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('Interruptor «Vigilar CI» en Mis repos', () => {
  it('está apagado por defecto y expone etiqueta accesible y estado en texto', () => {
    const html = renderToStaticMarkup(
      createElement(RepoIssuePicker, {
        token: 'tok',
        onFix: () => undefined,
        onLogout: () => undefined,
        initialRepositories: REPOS,
      }),
    )

    expect(html.match(/role="switch"/g)).toHaveLength(2)
    expect(html.match(/aria-checked="false"/g)).toHaveLength(2)
    expect(html).toContain('aria-label="Vigilar CI en acme/api"')
    expect(html).toContain('aria-label="Vigilar CI en acme/web"')
    expect(html).toContain('Vigilar CI: <strong>Apagado</strong>')
  })

  it('muestra estado activado y estado de carga («Guardando…») cuando corresponde', () => {
    const html = renderToStaticMarkup(
      createElement(RepoIssuePicker, {
        token: 'tok',
        onFix: () => undefined,
        onLogout: () => undefined,
        initialRepositories: REPOS,
        initialWatchedRepositories: ['acme/api'],
        initialSavingRepositories: ['acme/web'],
      }),
    )

    expect(html).toContain('aria-checked="true"')
    expect(html).toContain('Vigilar CI: <strong>Activado</strong>')
    expect(html).toContain('aria-busy="true"')
    expect(html).toContain('Vigilar CI: <strong>Guardando…</strong>')
  })

  it('activar y desactivar envían PUT /api/ci/repositories/{owner}/{repo} y actualizan el estado', async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(jsonResponse({ fullName: 'acme/api', watched: true }))
      .mockResolvedValueOnce(jsonResponse({ fullName: 'acme/api', watched: false }))
    vi.stubGlobal('fetch', fetchMock)

    const savingStates: boolean[] = []
    const onError = vi.fn()
    const onSuccess = vi.fn()
    const onLogout = vi.fn()

    // 1) Activar a través del botón del interruptor (sin DOM).
    const onToggle = vi.fn()
    const switchOff = RepoWatchSwitch({
      repository: REPOS[0],
      watched: false,
      saving: false,
      onToggle,
    })
    ;(switchOff.props as { onClick: () => void }).onClick()
    expect(onToggle).toHaveBeenCalledWith(REPOS[0], true)

    await executeToggleCiWatch({
      token: 'tok',
      owner: 'acme',
      repo: 'api',
      watched: true,
      onSavingChange: (s) => savingStates.push(s),
      onError,
      onSuccess,
      onLogout,
    })

    expect(savingStates).toEqual([true, false])
    expect(onSuccess).toHaveBeenCalledWith('acme/api', true)
    expect(onError).toHaveBeenCalledWith(null)
    const [putUrl1, putInit1] = fetchMock.mock.calls[0] as [string, RequestInit]
    expect(putUrl1).toBe('/api/ci/repositories/acme/api')
    expect(putInit1.method).toBe('PUT')
    expect((putInit1.headers as Record<string, string>).Authorization).toBe('Bearer tok')
    expect(JSON.parse(String(putInit1.body))).toEqual({ watched: true })

    // 2) Desactivar.
    const switchOn = RepoWatchSwitch({
      repository: REPOS[0],
      watched: true,
      saving: false,
      onToggle,
    })
    ;(switchOn.props as { onClick: () => void }).onClick()
    expect(onToggle).toHaveBeenLastCalledWith(REPOS[0], false)

    await executeToggleCiWatch({
      token: 'tok',
      owner: 'acme',
      repo: 'api',
      watched: false,
      onSavingChange: (s) => savingStates.push(s),
      onError,
      onSuccess,
      onLogout,
    })

    expect(onSuccess).toHaveBeenLastCalledWith('acme/api', false)
    const [putUrl2, putInit2] = fetchMock.mock.calls[1] as [string, RequestInit]
    expect(putUrl2).toBe('/api/ci/repositories/acme/api')
    expect(JSON.parse(String(putInit2.body))).toEqual({ watched: false })
    expect(onLogout).not.toHaveBeenCalled()
  })

  it('muestra el error de forma clara cuando falla el PUT y cierra sesión ante 401', async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            title: 'Error en base de datos',
            detail: 'No se pudo guardar el repositorio vigilado.',
          }),
          { status: 503, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      )
      .mockResolvedValueOnce(new Response('', { status: 401 }))
      .mockResolvedValueOnce(new Response('', { status: 401 }))
    vi.stubGlobal('fetch', fetchMock)

    let lastError: string | null = null
    const savingStates: boolean[] = []
    const onSuccess = vi.fn()
    const onLogout = vi.fn()

    await executeToggleCiWatch({
      token: 'tok',
      owner: 'acme',
      repo: 'api',
      watched: true,
      onSavingChange: (s) => savingStates.push(s),
      onError: (msg) => {
        lastError = msg
      },
      onSuccess,
      onLogout,
    })

    expect(savingStates).toEqual([true, false])
    expect(onSuccess).not.toHaveBeenCalled()
    expect(lastError).toBe('No se pudo guardar el repositorio vigilado.')

    const htmlWithError = renderToStaticMarkup(
      createElement(RepoIssuePicker, {
        token: 'tok',
        onFix: () => undefined,
        onLogout: () => undefined,
        initialRepositories: REPOS,
        initialWatchError: lastError,
      }),
    )
    expect(htmlWithError).toContain('role="alert"')
    expect(htmlWithError).toContain('No se pudo guardar el repositorio vigilado.')

    await executeToggleCiWatch({
      token: 'expired',
      owner: 'acme',
      repo: 'api',
      watched: true,
      onSavingChange: () => undefined,
      onError: () => undefined,
      onSuccess,
      onLogout,
    })
    expect(onLogout).toHaveBeenCalledTimes(1)

    await expect(setCiWatchedRepository('expired-2', 'acme', 'api', true)).rejects.toBeInstanceOf(
      UnauthorizedError,
    )
  })
})

describe('Vista «CI» (CiWatchView)', () => {
  it('pide GET /api/ci con Bearer y límite codificado', async () => {
    const emptyOverview: CiWatchOverviewResponse = {
      watchedRepositories: [],
      failures: [],
      permissionWarning: null,
    }
    const fetchMock = vi.fn().mockResolvedValueOnce(jsonResponse(emptyOverview))
    vi.stubGlobal('fetch', fetchMock)

    expect(await fetchCiWatchOverview('tok', 25)).toEqual(emptyOverview)
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit]
    expect(url).toBe('/api/ci?limit=25')
    expect((init.headers as Record<string, string>).Authorization).toBe('Bearer tok')
  })

  it('cuando está vacía (sin repos vigilados) explica cómo activarlo', () => {
    const html = renderToStaticMarkup(
      createElement(CiWatchView, {
        token: 'tok',
        onOpenRun: () => undefined,
        onOpenRepoPicker: () => undefined,
        onLogout: () => undefined,
        initialOverview: {
          watchedRepositories: [],
          failures: [],
          permissionWarning: null,
        },
      }),
    )

    expect(html).toContain(NO_WATCHED_REPOS_MESSAGE)
    expect(html).toContain('>Activar en Mis repos</button>')
    expect(html).not.toContain('Faltan permisos para leer GitHub Actions')
  })

  it('muestra los fallos detectados con repo, workflow, rama, hora, enlace a GitHub, etiquetas en español y enlace a la ejecución del Panel', () => {
    const overview: CiWatchOverviewResponse = {
      watchedRepositories: [
        {
          fullName: 'acme/api',
          watchedSince: '2026-12-03T09:00:00Z',
          status: 'Ok',
          branch: 'main',
          message: null,
          lastCheckedAt: '2026-12-03T10:15:00Z',
        },
      ],
      failures: [
        makeFailure({ id: 'f-launched', outcome: 'RunLaunched', runId: RUN_ID }),
        makeFailure({
          id: 'f-dup',
          workflow: 'Deploy Producción',
          runNumber: 46,
          outcome: 'Duplicate',
          runId: null,
          detail: 'Ya había un Evento registrado para ese commit.',
        }),
        makeFailure({
          id: 'f-fixed',
          runNumber: 47,
          outcome: 'AlreadyFixed',
          runId: null,
        }),
        makeFailure({
          id: 'f-limit',
          runNumber: 48,
          conclusion: 'timed_out',
          outcome: 'DailyLimit',
          runId: null,
        }),
        makeFailure({
          id: 'f-self',
          runNumber: 49,
          outcome: 'SelfCaused',
          runId: null,
          runUrl: 'javascript:alert(1)',
        }),
      ],
      permissionWarning: null,
    }

    const html = renderToStaticMarkup(
      createElement(CiWatchView, {
        token: 'tok',
        onOpenRun: () => undefined,
        onOpenRepoPicker: () => undefined,
        onLogout: () => undefined,
        initialOverview: overview,
      }),
    )

    expect(html).toContain('Repositorios vigilados (1)')
    expect(html).toContain('Fallos detectados (5)')
    expect(html).toContain('acme/api')
    expect(html).toContain('CI Backend')
    expect(html).toContain('Deploy Producción')
    expect(html).toContain('Rama: <code>main</code>')
    expect(html).toContain('Commit: <code>9876543</code>')
    expect(html).toContain('Tiempo agotado')
    expect(html).toContain('href="https://github.com/acme/api/actions/runs/9001"')
    expect(html).toContain('rel="noopener noreferrer"')
    expect(html).not.toContain('javascript:alert(1)')

    for (const label of Object.values(CI_OUTCOME_LABELS)) {
      expect(html).toContain(label)
    }
    expect(html.match(/>Ver ejecución en el Panel<\/button>/g)).toHaveLength(1)

    // Al pulsar «Ver ejecución en el Panel» abre esa Ejecución.
    const onOpenRun = vi.fn()
    const card = CiFailureCard({ failure: overview.failures[0], onOpenRun })
    const buttons: Array<{ props: { onClick?: () => void; children?: unknown } }> = []
    const walk = (node: unknown) => {
      if (Array.isArray(node)) {
        node.forEach(walk)
        return
      }
      if (node && typeof node === 'object' && 'props' in node) {
        if ((node as { type?: unknown }).type === 'button') {
          buttons.push(node as never)
        }
        walk((node as { props: { children?: unknown } }).props.children)
      }
    }
    walk(card)
    buttons[0].props.onClick?.()
    expect(onOpenRun).toHaveBeenCalledWith(RUN_ID)
  })

  it('muestra el aviso de permisos con el enlace a ajustes de la app y la frase exacta requerida', () => {
    const html = renderToStaticMarkup(
      createElement(CiWatchView, {
        token: 'tok',
        onOpenRun: () => undefined,
        onOpenRepoPicker: () => undefined,
        onLogout: () => undefined,
        initialOverview: {
          watchedRepositories: [
            {
              fullName: 'acme/api',
              watchedSince: '2026-12-03T09:00:00Z',
              status: 'MissingPermission',
              branch: 'main',
              message: '403 Forbidden en GitHub Actions',
              lastCheckedAt: '2026-12-03T10:00:00Z',
            },
          ],
          failures: [],
          permissionWarning: {
            mode: 'App',
            message: CI_APP_PERMISSION_ADVICE,
            settingsUrl: 'https://github.com/settings/apps/codenetix-a1b2c3',
            manageUrl: 'https://github.com/organizations/acme/settings/installations/99',
          },
        },
      }),
    )

    expect(html).toContain('role="alert"')
    expect(html).toContain('Añade Actions: read y Checks: read, y acepta el cambio en la instalación')
    expect(html).toContain('href="https://github.com/settings/apps/codenetix-a1b2c3"')
    expect(html).toContain('>Abrir ajustes de la app</a>')
    expect(html).toContain('href="https://github.com/organizations/acme/settings/installations/99"')
    expect(html).toContain('Falta de permiso')
  })
})

describe('Estado de los checks de la PR y sondeo acotado', () => {
  it('renderiza pendiente, éxito, fallo y falta de permisos en el detalle de una Ejecución con PR', () => {
    const baseDetail: RunResponse = {
      runId: RUN_ID,
      shortId: 'a1b2c3d4',
      state: 'PullRequestCreated',
      failureReason: null,
      failureDetail: null,
      eventId: '22222222-2222-2222-2222-222222222222',
      objectKey: 'ci:acme/api@77',
      createdAt: '2026-12-03T10:00:00Z',
      updatedAt: '2026-12-03T10:04:00Z',
      spec: null,
      testReport: null,
      verdicts: [],
      pullRequest: {
        number: 12,
        url: 'https://github.com/acme/api/pull/12',
        branchName: 'codenetix/ci-77',
        commitSha: 'abcdef0123456789',
        title: 'fix(ci): corregir fallo en CI Backend',
        createdAt: '2026-12-03T10:04:00Z',
      },
      events: [],
    }

    const pendingHtml = renderToStaticMarkup(
      createElement(RunHistoryDetail, {
        detail: baseDetail,
        onOpenLive: () => undefined,
        initialChecks: makeChecks({ state: 'Pending' }),
      }),
    )
    expect(pendingHtml).toContain(COMMIT_CHECKS_STATE_LABELS.Pending)
    expect(pendingHtml).toContain('1 en verde · 0 con fallo · 1 en curso')
    expect(pendingHtml).toContain('href="https://github.com/acme/api/pull/12/checks"')
    expect(pendingHtml).toContain('>Ver checks en GitHub</a>')

    const successHtml = renderToStaticMarkup(
      createElement(PullRequestChecks, {
        runId: RUN_ID,
        initialChecks: makeChecks({
          state: 'Success',
          succeeded: 2,
          pending: 0,
          checks: [
            { name: 'build', state: 'Success', url: 'https://github.com/acme/api/runs/100' },
            { name: 'deploy-preview', state: 'Success', url: 'https://github.com/acme/api/runs/101' },
          ],
        }),
      }),
    )
    expect(successHtml).toContain(COMMIT_CHECKS_STATE_LABELS.Success)
    expect(successHtml).toContain('2 en verde · 0 con fallo · 0 en curso')

    const failureHtml = renderToStaticMarkup(
      createElement(PullRequestChecks, {
        runId: RUN_ID,
        initialChecks: makeChecks({
          state: 'Failure',
          succeeded: 1,
          failed: 1,
          pending: 0,
          checks: [
            { name: 'build', state: 'Success', url: 'https://github.com/acme/api/runs/100' },
            { name: 'e2e', state: 'Failure', url: 'https://github.com/acme/api/runs/102' },
          ],
        }),
      }),
    )
    expect(failureHtml).toContain(COMMIT_CHECKS_STATE_LABELS.Failure)
    expect(failureHtml).toContain('1 en verde · 1 con fallo · 0 en curso')
    expect(failureHtml).toContain('e2e')

    const missingPermHtml = renderToStaticMarkup(
      createElement(PullRequestChecks, {
        runId: RUN_ID,
        initialChecks: makeChecks({
          state: 'Unavailable',
          total: 0,
          checks: [],
          missingPermission: true,
          permissionAdvice: CI_APP_PERMISSION_ADVICE,
          appSettingsUrl: 'https://github.com/settings/apps/codenetix-a1b2c3',
        }),
      }),
    )
    expect(missingPermHtml).toContain('Añade Actions: read y Checks: read, y acepta el cambio en la instalación')
    expect(missingPermHtml).toContain('href="https://github.com/settings/apps/codenetix-a1b2c3"')
  })

  it('transición pendiente → éxito: pide al abrir, refresca a los 60 s y se detiene al pasar a éxito', async () => {
    vi.useFakeTimers()

    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(jsonResponse(makeChecks({ state: 'Pending' })))
      .mockResolvedValueOnce(
        jsonResponse(makeChecks({ state: 'Success', succeeded: 2, pending: 0 })),
      )
    vi.stubGlobal('fetch', fetchMock)

    const states: string[] = []
    const controller = new AbortController()
    const promise = pollPullRequestChecks({
      token: 'tok',
      runId: RUN_ID,
      signal: controller.signal,
      onChecks: (c) => states.push(c.state),
      onError: () => undefined,
    })

    // Petición inmediata al abrir el detalle.
    await vi.advanceTimersByTimeAsync(0)
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(fetchMock.mock.calls[0][0]).toBe(`/api/runs/${RUN_ID}/checks`)
    expect(states).toEqual(['Pending'])

    // Antes de 60 s no vuelve a pedir.
    await vi.advanceTimersByTimeAsync(PR_CHECKS_POLL_INTERVAL_MS - 1)
    expect(fetchMock).toHaveBeenCalledTimes(1)

    // Al cumplir 60 s refresca, recibe Success y termina.
    await vi.advanceTimersByTimeAsync(1)
    await promise
    expect(fetchMock).toHaveBeenCalledTimes(2)
    expect(states).toEqual(['Pending', 'Success'])
    expect(vi.getTimerCount()).toBe(0)

    // Aunque pase otra hora no hace más peticiones.
    await vi.advanceTimersByTimeAsync(60 * 60 * 1000)
    expect(fetchMock).toHaveBeenCalledTimes(2)
  })

  it('cuando el estado inicial es fallo no programa ningún sondeo posterior', async () => {
    vi.useFakeTimers()

    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(jsonResponse(makeChecks({ state: 'Failure', failed: 1, pending: 0 })))
    vi.stubGlobal('fetch', fetchMock)

    const states: string[] = []
    const controller = new AbortController()
    await pollPullRequestChecks({
      token: 'tok',
      runId: RUN_ID,
      signal: controller.signal,
      onChecks: (c) => states.push(c.state),
      onError: () => undefined,
    })

    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(states).toEqual(['Failure'])
    expect(vi.getTimerCount()).toBe(0)

    await vi.advanceTimersByTimeAsync(5 * PR_CHECKS_POLL_INTERVAL_MS)
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('para el sondeo inmediatamente al cerrar el detalle (abort sin fugas de timers)', async () => {
    vi.useFakeTimers()

    const fetchMock = vi
      .fn()
      .mockImplementation(async () => jsonResponse(makeChecks({ state: 'Pending' })))
    vi.stubGlobal('fetch', fetchMock)

    const controller = new AbortController()
    const promise = pollPullRequestChecks({
      token: 'tok',
      runId: RUN_ID,
      signal: controller.signal,
      onChecks: () => undefined,
      onError: () => undefined,
    })

    await vi.advanceTimersByTimeAsync(0)
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(vi.getTimerCount()).toBe(1)

    // Cerrar el detalle aborta la señal y limpia el temporizador al instante.
    controller.abort()
    await promise
    expect(vi.getTimerCount()).toBe(0)

    await vi.advanceTimersByTimeAsync(30 * PR_CHECKS_POLL_INTERVAL_MS)
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('para el sondeo automáticamente al alcanzar el máximo de 2 horas aunque siga pendiente', async () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-12-03T10:00:00Z'))

    const fetchMock = vi
      .fn()
      .mockImplementation(async () => jsonResponse(makeChecks({ state: 'Pending' })))
    vi.stubGlobal('fetch', fetchMock)

    const controller = new AbortController()
    const promise = pollPullRequestChecks({
      token: 'tok',
      runId: RUN_ID,
      signal: controller.signal,
      onChecks: () => undefined,
      onError: () => undefined,
    })

    await vi.advanceTimersByTimeAsync(PR_CHECKS_MAX_POLL_DURATION_MS)
    await promise

    // 1 petición inicial (t = 0) + 120 refrescos cada 60 s durante 2 h = 121 llamadas.
    const expectedCalls = 1 + PR_CHECKS_MAX_POLL_DURATION_MS / PR_CHECKS_POLL_INTERVAL_MS
    expect(expectedCalls).toBe(121)
    expect(fetchMock).toHaveBeenCalledTimes(121)
    expect(vi.getTimerCount()).toBe(0)

    // Avanzar 1 hora extra no realiza ninguna llamada más.
    await vi.advanceTimersByTimeAsync(60 * 60 * 1000)
    expect(fetchMock).toHaveBeenCalledTimes(121)

    // Y ante 401 fetchRunChecks lanza UnauthorizedError.
    fetchMock.mockResolvedValueOnce(new Response('', { status: 401 }))
    await expect(fetchRunChecks('expired', RUN_ID)).rejects.toBeInstanceOf(UnauthorizedError)
  })
})

describe('Eventos y Ejecuciones de CI en el historial y terminal', () => {
  it('identifica y muestra el origen «CI» en el historial, en el filtro y en Eventos ignorados', () => {
    expect(getRunOrigin('ci:acme/api@77')).toBe('ci')
    expect(RUN_ORIGIN_LABELS[getRunOrigin('ci:acme/api@77')!]).toBe('CI')
    expect(getRunOrigin('github:acme/web#42')).toBe('github')
    expect(getRunOrigin('sentry:acme/web:99')).toBe('sentry')

    const runs: RunSummary[] = [
      {
        runId: 'run-ci',
        shortId: '1111cccc',
        state: 'PullRequestCreated',
        failureReason: null,
        failureDetail: null,
        eventId: 'e-1',
        objectKey: 'ci:acme/api@77',
        createdAt: '2026-12-03T10:00:00Z',
        updatedAt: '2026-12-03T10:03:00Z',
      },
      {
        runId: 'run-issue',
        shortId: '2222iiii',
        state: 'PullRequestCreated',
        failureReason: null,
        failureDetail: null,
        eventId: 'e-2',
        objectKey: 'github:acme/web#42',
        createdAt: '2026-12-03T09:00:00Z',
        updatedAt: '2026-12-03T09:03:00Z',
      },
    ]

    expect(filterHistoryRuns(runs, 'all', 'CI').map((r) => r.runId)).toEqual(['run-ci'])

    const historyHtml = renderToStaticMarkup(
      createElement(RunHistoryView, {
        token: 'tok',
        runs,
        loadingRuns: false,
        runsError: null,
        onRefreshRuns: () => undefined,
        onOpenLive: () => undefined,
        onLogout: () => undefined,
      }),
    )
    expect(historyHtml).toContain('pill-origin-ci">CI</span>')
    expect(historyHtml).toContain('ci:acme/api@77')

    const ignoredCi: IgnoredEventSummary = {
      eventId: '44444444-4444-4444-4444-444444444444',
      source: 'GitHubActions',
      objectKey: 'ci:acme/api@77',
      reason: 'Límite diario de 3 Eventos de CI alcanzado.',
      receivedAt: '2026-12-03T11:00:00Z',
    }
    const ignoredHtml = renderToStaticMarkup(
      createElement(IgnoredEventsList, { events: [ignoredCi], loading: false, error: null }),
    )
    expect(ignoredHtml).toContain('<span class="pill">CI</span>')
    expect(ignoredHtml).toContain('Límite diario de 3 Eventos de CI alcanzado.')

    const stageMap = buildStageIdToNodeMap([
      {
        type: 'CiFailureContextAttached',
        seq: 2,
        runId: RUN_ID,
        stageId: 'stage-analyst',
        at: '2026-12-03T10:00:10Z',
        workflowRunId: 9001,
        workflow: 'CI Backend',
        jobs: 1,
        characters: 2048,
        truncated: false,
      },
    ])
    expect(stageMap.get('stage-analyst')).toBe('analyzing')
  })
})
