import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it } from 'vitest'
import type { RunResponse } from '../api/generated'
import { RunHistoryDetail } from '../components/RunHistoryView'

// Historia 9.2: el Panel muestra el perfil resuelto, los fallos previos y las pruebas sin contar.
const RUN_ID = '11111111-1111-1111-1111-111111111111'
const AT = '2026-12-02T10:00:00Z'

function detail(overrides: Partial<RunResponse>): RunResponse {
  return {
    runId: RUN_ID,
    shortId: 'a1b2c3d4',
    state: 'PullRequestCreated',
    failureReason: null,
    failureDetail: null,
    eventId: '22222222-2222-2222-2222-222222222222',
    objectKey: 'github:acme/web#42',
    createdAt: AT,
    updatedAt: AT,
    spec: null,
    testReport: null,
    verdicts: [],
    pullRequest: null,
    events: [],
    ...overrides,
  }
}

describe('perfiles de proyecto en el Panel', () => {
  it('lista los fallos previos que no bloquean', () => {
    const html = renderToStaticMarkup(
      createElement(RunHistoryDetail, {
        detail: detail({
          testReport: {
            buildSucceeded: true,
            totalTests: 3,
            passedTests: 2,
            failedTests: 0,
            skippedTests: 0,
            newTests: ['sum > adds'],
            failedTestCases: [],
            duration: '00:00:01',
            preexistingFailures: [{ name: 'legacy > broken', outcome: 'Failed' }],
            testsCounted: true,
          },
        }),
        onOpenLive: () => undefined,
      }),
    )
    expect(html).toContain('Fallos previos que no bloquean (1)')
    expect(html).toContain('legacy &gt; broken')
    expect(html).not.toContain('No se pudieron contar las pruebas')
  })

  it('avisa de que las pruebas no se pudieron contar', () => {
    const html = renderToStaticMarkup(
      createElement(RunHistoryDetail, {
        detail: detail({
          testReport: {
            buildSucceeded: true,
            totalTests: 0,
            passedTests: 0,
            failedTests: 0,
            skippedTests: 0,
            newTests: [],
            failedTestCases: [],
            duration: '00:00:01',
            testsCounted: false,
          },
          events: [
            {
              type: 'ProjectProfileResolved',
              seq: 1,
              runId: RUN_ID,
              at: AT,
              profile: 'custom',
              origin: 'config',
              workdir: '.',
              install: null,
              build: null,
              test: 'make test',
              testResults: null,
              testFormat: null,
              testsCounted: false,
            },
          ],
        }),
        onOpenLive: () => undefined,
      }),
    )
    expect(html).toContain('No se pudieron contar las pruebas')
  })
})
