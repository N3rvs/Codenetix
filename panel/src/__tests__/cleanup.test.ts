import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiHttpError, cleanHistory, deleteHistoryItem, UnauthorizedError } from '../api/client'
import type { CiFailureInfo, IgnoredEventSummary, RunSummary } from '../api/generated'
import { CiFailureCard, CiWatchView } from '../components/CiWatchView'
import {
  buildCleanupDone,
  buildCleanupQuestion,
  CI_FAILURES_NOUN,
  CleanupPanel,
  DeleteItemButton,
  GITHUB_UNTOUCHED_NOTE,
  IGNORED_EVENTS_NOUN,
  NOTHING_TO_CLEAN_MESSAGE,
  RUNS_NOUN,
} from '../components/HistoryCleanup'
import { IgnoredEventsList } from '../components/IgnoredEventsList'
import { RunHistoryView } from '../components/RunHistoryView'

afterEach(() => {
  vi.unstubAllGlobals()
})

function stubFetch(response: Response) {
  const fetchMock = vi.fn(async () => response.clone())
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const AUTH = { Accept: 'application/json', Authorization: 'Bearer tok' }

describe('deleteHistoryItem', () => {
  it.each([
    ['runs', '/api/runs/ab12cd34'],
    ['ignoredEvents', '/api/events/ignored/ab12cd34'],
    ['ciFailures', '/api/ci/failures/ab12cd34'],
  ] as const)('envía DELETE a la ruta de %s con el admin-token', async (kind, url) => {
    const fetchMock = stubFetch(new Response(null, { status: 204 }))

    await deleteHistoryItem('tok', kind, 'ab12cd34')

    expect(fetchMock).toHaveBeenCalledWith(url, { method: 'DELETE', signal: undefined, headers: AUTH })
  })

  it('con 409 lanza el mensaje claro del servidor (Ejecución en marcha)', async () => {
    stubFetch(
      new Response(JSON.stringify({ title: 'x', detail: 'La Ejecución #ab12cd34 sigue en marcha (Coding).' }), {
        status: 409,
      }),
    )

    const error = await deleteHistoryItem('tok', 'runs', 'ab12cd34').catch((e: unknown) => e)

    expect(error).toBeInstanceOf(ApiHttpError)
    expect((error as ApiHttpError).status).toBe(409)
    expect((error as ApiHttpError).message).toBe('La Ejecución #ab12cd34 sigue en marcha (Coding).')
  })

  it('con 404 lanza ApiHttpError y con 401 UnauthorizedError', async () => {
    stubFetch(new Response('{}', { status: 404 }))
    await expect(deleteHistoryItem('tok', 'runs', 'no-existe')).rejects.toMatchObject({ status: 404 })

    stubFetch(new Response('', { status: 401 }))
    await expect(deleteHistoryItem('bad', 'runs', 'x')).rejects.toBeInstanceOf(UnauthorizedError)
  })
})

describe('cleanHistory', () => {
  it.each([
    [7, false, '/api/runs?olderThanDays=7'],
    [30, false, '/api/runs?olderThanDays=30'],
    ['all', false, '/api/runs'],
    [7, true, '/api/runs?olderThanDays=7&dryRun=true'],
    ['all', true, '/api/runs?dryRun=true'],
  ] as const)('criterio %s (solo contar: %s) pide %s', async (scope, dryRun, url) => {
    const fetchMock = stubFetch(new Response(JSON.stringify({ count: 4, dryRun }), { status: 200 }))

    const count = await cleanHistory('tok', 'runs', scope, dryRun)

    expect(count).toBe(4)
    expect(fetchMock).toHaveBeenCalledWith(url, { method: 'DELETE', signal: undefined, headers: AUTH })
  })

  it('usa la ruta de cada historial', async () => {
    const fetchMock = stubFetch(new Response(JSON.stringify({ count: 0, dryRun: true }), { status: 200 }))

    await cleanHistory('tok', 'ignoredEvents', 30, true)
    await cleanHistory('tok', 'ciFailures', 'all', true)

    expect(fetchMock.mock.calls.map((call) => (call as unknown[])[0])).toEqual([
      '/api/events/ignored?olderThanDays=30&dryRun=true',
      '/api/ci/failures?dryRun=true',
    ])
  })
})

describe('textos de confirmación', () => {
  it('dicen cuántos se borrarán y con qué criterio', () => {
    expect(buildCleanupQuestion(3, 7, RUNS_NOUN)).toBe('Se borrarán 3 Ejecuciones terminadas con más de 7 días.')
    expect(buildCleanupQuestion(1, 30, RUNS_NOUN)).toBe('Se borrará 1 Ejecución terminada con más de 30 días.')
    expect(buildCleanupQuestion(12, 'all', RUNS_NOUN)).toBe('Se borrarán 12 Ejecuciones terminadas.')
    expect(buildCleanupQuestion(2, 'all', IGNORED_EVENTS_NOUN)).toBe('Se borrarán 2 Eventos ignorados.')
    expect(buildCleanupQuestion(0, 7, CI_FAILURES_NOUN)).toBe(NOTHING_TO_CLEAN_MESSAGE)
    expect(buildCleanupDone(3, CI_FAILURES_NOUN)).toBe('Borrados: 3 fallos de CI.')
  })
})

describe('CleanupPanel', () => {
  const noop = () => undefined

  it('cerrado no pinta nada; abierto ofrece los tres criterios y avisa de que GitHub no se toca', () => {
    expect(
      renderToStaticMarkup(
        createElement(CleanupPanel, { noun: RUNS_NOUN, step: { kind: 'closed' }, onChoose: noop, onConfirm: noop, onClose: noop }),
      ),
    ).toBe('')

    const html = renderToStaticMarkup(
      createElement(CleanupPanel, { noun: RUNS_NOUN, step: { kind: 'choose' }, onChoose: noop, onConfirm: noop, onClose: noop }),
    )
    expect(html).toContain('Más de 7 días')
    expect(html).toContain('Más de 30 días')
    expect(html).toContain('Todo lo terminado')
    expect(html).toContain(GITHUB_UNTOUCHED_NOTE)
  })

  it('la confirmación dice cuántos se borrarán y ofrece borrar o cancelar', () => {
    const html = renderToStaticMarkup(
      createElement(CleanupPanel, {
        noun: RUNS_NOUN,
        step: { kind: 'confirm', scope: 30, count: 5 },
        onChoose: noop,
        onConfirm: noop,
        onClose: noop,
      }),
    )
    expect(html).toContain('Se borrarán 5 Ejecuciones terminadas con más de 30 días.')
    expect(html).toContain('>Borrar 5</button>')
    expect(html).toContain('>Cancelar</button>')
    expect(html).toContain(GITHUB_UNTOUCHED_NOTE)
  })

  it('si no hay nada que borrar, no ofrece borrar', () => {
    const html = renderToStaticMarkup(
      createElement(CleanupPanel, {
        noun: IGNORED_EVENTS_NOUN,
        step: { kind: 'confirm', scope: 7, count: 0 },
        onChoose: noop,
        onConfirm: noop,
        onClose: noop,
      }),
    )
    expect(html).toContain(NOTHING_TO_CLEAN_MESSAGE)
    expect(html).not.toContain('btn-danger')
  })

  it('muestra los errores en un aviso', () => {
    const html = renderToStaticMarkup(
      createElement(CleanupPanel, {
        noun: RUNS_NOUN,
        step: { kind: 'error', message: 'No se pudo.' },
        onChoose: noop,
        onConfirm: noop,
        onClose: noop,
      }),
    )
    expect(html).toContain('role="alert"')
    expect(html).toContain('No se pudo.')
  })
})

describe('DeleteItemButton', () => {
  it('es un botón con nombre accesible; desactivado explica por qué', () => {
    const enabled = renderToStaticMarkup(
      createElement(DeleteItemButton, { what: 'la Ejecución #ab12cd34', onDelete: async () => undefined }),
    )
    expect(enabled).toContain('aria-label="Borrar la Ejecución #ab12cd34"')
    expect(enabled).not.toContain('disabled')

    const disabled = renderToStaticMarkup(
      createElement(DeleteItemButton, {
        what: 'la Ejecución #ab12cd34',
        disabledReason: 'Sigue en marcha.',
        onDelete: async () => undefined,
      }),
    )
    expect(disabled).toContain('disabled')
    expect(disabled).toContain('title="Sigue en marcha."')
  })
})

describe('listas con borrado', () => {
  const run = (shortId: string, state: RunSummary['state']): RunSummary => ({
    runId: `run-${shortId}`,
    shortId,
    state,
    failureReason: null,
    failureDetail: null,
    eventId: `e-${shortId}`,
    objectKey: `github:acme/web#${shortId.length}`,
    createdAt: '2026-12-03T09:00:00Z',
    updatedAt: '2026-12-03T09:05:00Z',
  })

  it('el historial tiene borrar por fila (desactivado si sigue en marcha) y «Limpiar historial…»', () => {
    const html = renderToStaticMarkup(
      createElement(RunHistoryView, {
        token: 'tok',
        runs: [run('aaaa1111', 'Failed'), run('bbbb2222', 'Coding')],
        loadingRuns: false,
        runsError: null,
        onRefreshRuns: () => undefined,
        onOpenLive: () => undefined,
        onLogout: () => undefined,
      }),
    )

    expect(html).toContain('>Limpiar historial…</button>')
    expect(html).toContain('aria-label="Borrar la Ejecución #aaaa1111"')
    expect(html).toContain('aria-label="Borrar la Ejecución #bbbb2222"')
    expect(html).toContain('Sigue en marcha. Cancélala y, cuando termine, podrás borrarla.')
    expect(html.match(/disabled=""/g)?.length).toBeGreaterThanOrEqual(1)
  })

  it('los eventos ignorados se pueden borrar y limpiar solo si hay token', () => {
    const event: IgnoredEventSummary = {
      eventId: '44444444-4444-4444-4444-444444444444',
      source: 'GitHub',
      objectKey: 'github:acme/web#1',
      reason: 'motivo',
      receivedAt: '2026-12-03T11:00:00Z',
    }

    const withToken = renderToStaticMarkup(
      createElement(IgnoredEventsList, { events: [event], loading: false, error: null, token: 'tok' }),
    )
    expect(withToken).toContain('aria-label="Borrar este Evento ignorado"')
    expect(withToken).toContain('>Limpiar historial…</button>')

    const without = renderToStaticMarkup(createElement(IgnoredEventsList, { events: [event], loading: false, error: null }))
    expect(without).not.toContain('Borrar este Evento')
  })

  const failure: CiFailureInfo = {
    id: '55555555-5555-5555-5555-555555555555',
    repository: 'acme/api',
    workflowId: 1,
    workflow: 'ci',
    workflowRunId: 77,
    runNumber: 9,
    branch: 'main',
    headSha: 'abcdef1234',
    event: 'push',
    conclusion: 'failure',
    runUrl: 'https://github.com/acme/api/actions/runs/77',
    failedAt: '2026-12-03T10:00:00Z',
    detectedAt: '2026-12-03T10:01:00Z',
    outcome: 'Duplicate',
    detail: null,
    eventId: null,
    runId: null,
  }

  it('cada fallo de CI se puede borrar y la pestaña CI ofrece «Limpiar historial…»', () => {
    const card = renderToStaticMarkup(
      createElement(CiFailureCard, { failure, onOpenRun: () => undefined, onDelete: async () => undefined }),
    )
    expect(card).toContain('aria-label="Borrar este fallo del registro"')

    const view = renderToStaticMarkup(
      createElement(CiWatchView, {
        token: 'tok',
        onOpenRun: () => undefined,
        onOpenRepoPicker: () => undefined,
        onLogout: () => undefined,
        initialOverview: { watchedRepositories: [], failures: [failure], permissionWarning: null },
      }),
    )
    expect(view).toContain('>Limpiar historial…</button>')
    expect(view).toContain('aria-label="Borrar este fallo del registro"')
  })
})
