import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  cancelRun,
  deleteHistoryItem,
  fetchIgnoredEvents,
  fetchRunDetail,
  isRunCancellable,
  isSafeHttpUrl,
  UnauthorizedError,
} from '../api/client'
import type {
  IgnoredEventSummary,
  RunChecksResponse,
  RunResponse,
  RunSummary,
  VerdictDecision,
} from '../api/generated'
import { CleanupButton, DeleteItemButton, RUNS_NOUN } from './HistoryCleanup'
import { IgnoredEventsList } from './IgnoredEventsList'
import { PullRequestChecks } from './PullRequestChecks'
import { EmptyState, Icon, isRunFinished, Loading, RunStatusBadge, StatusBadge, type Tone } from './StatusBadge'
import { TextInput } from './FormFields'
import { STATE_LABELS } from '../graph/buildPipelineGraph'
import {
  aggregateTokenUsage,
  extractLatestRiskClassification,
  filterHistoryRuns,
  formatCostDisplay,
  formatCostSubtext,
  formatDateTime,
  formatDuration,
  formatShortDateTime,
  getRunOrigin,
  groupVerdictsByRound,
  HISTORY_FILTER_OPTIONS,
  REVIEWER_DISPLAY_LABELS,
  RISK_CLASS_LABELS,
  RUN_ORIGIN_LABELS,
  VERDICT_DECISION_LABELS,
  type HistoryStateFilter,
} from '../history/runMetrics'

export interface RunHistoryViewProps {
  token: string
  runs: readonly RunSummary[]
  loadingRuns: boolean
  runsError: string | null
  onRefreshRuns: () => void
  onOpenLive: (runId: string) => void
  onLogout: (reason?: string) => void
}

type DetailState =
  | { kind: 'idle' }
  | { kind: 'loading'; runId: string }
  | { kind: 'loaded'; detail: RunResponse }
  | { kind: 'error'; runId: string; message: string }

function decisionTone(decision: VerdictDecision): Tone {
  if (decision === 'approved') return 'success'
  if (decision === 'rejected') return 'danger'
  return 'warning'
}

function formatNumber(value: number): string {
  return value.toLocaleString('es-ES')
}

export function RunHistoryDetail({
  detail,
  onOpenLive,
  onCancelRun,
  cancelling = false,
  cancelError = null,
  token,
  onLogout,
  initialChecks,
}: {
  detail: RunResponse
  onOpenLive: (runId: string) => void
  onCancelRun?: (runId: string) => void
  cancelling?: boolean
  cancelError?: string | null
  token?: string
  onLogout?: (reason?: string) => void
  initialChecks?: RunChecksResponse | null
}) {
  const origin = getRunOrigin(detail.objectKey)
  const tokenUsage = useMemo(() => aggregateTokenUsage(detail.events), [detail.events])
  const verdictRounds = useMemo(() => groupVerdictsByRound(detail.verdicts), [detail.verdicts])
  const riskClassification = useMemo(
    () => extractLatestRiskClassification(detail.events),
    [detail.events],
  )
  const durationLabel = formatDuration(detail.createdAt, detail.updatedAt)
  const costDisplay = formatCostDisplay(detail.cost)
  const costSubtext = formatCostSubtext(detail.cost)
  const cancellable = isRunCancellable(detail.state)
  const cancelTitle = cancellable
    ? 'Cancelar esta Ejecución sin abrir un PR'
    : detail.state === 'Deciding'
      ? 'No se puede cancelar mientras la Ejecución está en Deciding (publicando el PR).'
      : `No se puede cancelar una Ejecución en estado ${STATE_LABELS[detail.state]}.`

  // Resumen de una línea de cada bloque plegado: se entiende sin abrirlo.
  const lastRound = verdictRounds[verdictRounds.length - 1]
  const approvedCount = lastRound ? lastRound.verdicts.filter((v) => v.decision === 'approved').length : 0
  const allApproved = lastRound !== undefined && approvedCount === lastRound.verdicts.length
  const report = detail.testReport
  const testsOk = report ? report.buildSucceeded && report.failedTests === 0 : false

  return (
    <div className="history-detail-content">
      <header className="history-detail-header">
        <div className="history-detail-title-block">
          <div className="history-detail-title-row">
            <RunStatusBadge state={detail.state} stage={STATE_LABELS[detail.state]} />
            <h1>
              Ejecución <code>#{detail.shortId}</code>
            </h1>
            {origin ? (
              <span className={origin === 'ci' ? 'pill pill-origin-ci' : 'pill'}>
                {RUN_ORIGIN_LABELS[origin]}
              </span>
            ) : null}
          </div>
          <div className="history-detail-object-key">{detail.objectKey}</div>
        </div>
        <div className="history-detail-actions">
          <button
            type="button"
            className="btn btn-danger"
            disabled={!cancellable || cancelling}
            title={cancelTitle}
            onClick={() => onCancelRun?.(detail.runId)}
          >
            {cancelling ? 'Cancelando…' : 'Cancelar'}
          </button>
          <button
            type="button"
            className={detail.pullRequest ? 'btn' : 'btn btn-primary'}
            onClick={() => onOpenLive(detail.runId)}
          >
            Ver en vivo
          </button>
        </div>
      </header>

      {cancelError ? (
        <div className="error-banner" role="alert">
          {cancelError}
        </div>
      ) : null}

      {/* Lo que pasó, primero: el fallo o la PR */}
      {detail.state === 'Failed' || detail.failureReason || detail.failureDetail ? (
        <section className="history-failure-alert" role="alert">
          <div className="history-failure-title">
            La ejecución no pudo completarse.
          </div>
          {detail.failureReason || detail.failureDetail ? (
            <details className="fold" style={{ marginTop: '0.5rem' }}>
              <summary>Detalles técnicos</summary>
              {detail.failureReason ? (
                <p className="history-failure-detail">
                  <code>{detail.failureReason}</code>
                </p>
              ) : null}
              {detail.failureDetail ? (
                <p className="history-failure-detail">{detail.failureDetail}</p>
              ) : null}
            </details>
          ) : null}
        </section>
      ) : null}

      {detail.pullRequest ? (
        <section className="history-section history-pr-card">
          <div className="history-section-head">
            <h2>Pull Request #{detail.pullRequest.number}</h2>
            {riskClassification ? (
              <StatusBadge
                tone={riskClassification.riskClass === 'Minor' ? 'success' : 'warning'}
                label={RISK_CLASS_LABELS[riskClassification.riskClass]}
              />
            ) : null}
          </div>
          <div className="history-pr-title">{detail.pullRequest.title}</div>
          <div className="history-pr-link-row">
            {isSafeHttpUrl(detail.pullRequest.url) ? (
              <a
                href={detail.pullRequest.url}
                target="_blank"
                rel="noopener noreferrer"
                className="btn btn-primary"
              >
                Abrir PR #{detail.pullRequest.number} en GitHub
                <Icon name="arrow" />
              </a>
            ) : (
              <span className="history-unsafe-url">
                Enlace omitido por esquema no permitido: <code>{detail.pullRequest.url}</code>
              </span>
            )}
          </div>
          {token || initialChecks !== undefined ? (
            <PullRequestChecks
              key={`${detail.runId}:${detail.pullRequest.commitSha}`}
              token={token}
              runId={detail.runId}
              onLogout={onLogout}
              initialChecks={initialChecks}
            />
          ) : null}
          <details className="fold">
            <summary>Detalles técnicos</summary>
            <div className="history-pr-meta">
              <span>
                Rama: <code>{detail.pullRequest.branchName}</code>
              </span>
              <span>
                Commit: <code>{detail.pullRequest.commitSha.slice(0, 8)}</code>
              </span>
              {riskClassification ? (
                <span>Diff: {formatNumber(riskClassification.diffLines)} líneas</span>
              ) : null}
            </div>
            {riskClassification && riskClassification.matchedProtectedPaths.length > 0 ? (
              <div className="history-protected-paths">
                <span className="history-sublabel">Rutas protegidas coincidentes:</span>
                <ul className="history-code-list">
                  {riskClassification.matchedProtectedPaths.map((path, idx) => (
                    <li key={`${idx}-${path}`}>
                      <code>{path}</code>
                    </li>
                  ))}
                </ul>
              </div>
            ) : null}
          </details>
        </section>
      ) : null}

      <section className="history-metrics-grid" aria-label="Resumen de ejecución">
        <div className="history-metric-card">
          <span className="history-metric-label">Duración</span>
          <strong className="history-metric-value">{durationLabel}</strong>
        </div>
        <div className="history-metric-card">
          <span className="history-metric-label">Coste estimado</span>
          <strong className="history-metric-value history-metric-value--sm">{costDisplay}</strong>
          <span className="history-metric-sub">{costSubtext}</span>
        </div>
        <div className="history-metric-card">
          <span className="history-metric-label">Tokens consumidos</span>
          <strong className="history-metric-value">{formatNumber(tokenUsage.totalTokens)}</strong>
          <span className="history-metric-sub">
            {formatNumber(tokenUsage.inputTokens)} entrada · {formatNumber(tokenUsage.outputTokens)}{' '}
            salida
          </span>
        </div>
        <div className="history-metric-card">
          <span className="history-metric-label">Inicio</span>
          <strong className="history-metric-value history-metric-value--sm">
            {formatDateTime(detail.createdAt)}
          </strong>
        </div>
      </section>

      {tokenUsage.breakdown.length > 0 ? (
        <details className="fold">
          <summary>Desglose de tokens</summary>
          <div className="history-token-breakdown">
            {tokenUsage.breakdown.map((entry) => (
              <div
                key={`${entry.role}:${entry.provider}:${entry.model}`}
                className="history-token-row"
              >
                <span className="history-token-role">{entry.role}</span>
                <span className="history-token-model">
                  {entry.provider} / <code>{entry.model}</code>
                </span>
                <span className="history-token-counts">
                  {formatNumber(entry.inputTokens)} in · {formatNumber(entry.outputTokens)} out (
                  <strong>{formatNumber(entry.totalTokens)}</strong>)
                </span>
              </div>
            ))}
          </div>
        </details>
      ) : null}

      {/* Spec */}
      <details className="history-section">
        <summary>
          <span className="summary-main">
            <h2>Spec</h2>
            {detail.spec ? (
              <span className="summary-note">
                {detail.spec.affectedFiles.length === 1
                  ? '1 archivo'
                  : `${detail.spec.affectedFiles.length} archivos`}
              </span>
            ) : null}
          </span>
        </summary>
        <div className="section-body">
          {detail.spec ? (
            <div className="history-spec-grid">
              <div className="history-spec-block">
                <h3>Problema</h3>
                <p>{detail.spec.problem}</p>
              </div>
              <div className="history-spec-block">
                <h3>Causa probable</h3>
                <p>{detail.spec.probableCause}</p>
              </div>
              <div className="history-spec-block">
                <h3>Cambio propuesto</h3>
                <p>{detail.spec.proposedChange}</p>
              </div>
              <div className="history-spec-block">
                <h3>Criterios de aceptación</h3>
                {detail.spec.acceptanceCriteria.length > 0 ? (
                  <ul className="history-bullet-list">
                    {detail.spec.acceptanceCriteria.map((criterion, idx) => (
                      <li key={`${idx}-${criterion}`}>{criterion}</li>
                    ))}
                  </ul>
                ) : (
                  <p className="history-empty-note">Sin criterios especificados.</p>
                )}
              </div>
              <div className="history-spec-block">
                <h3>Archivos afectados</h3>
                {detail.spec.affectedFiles.length > 0 ? (
                  <ul className="history-code-list">
                    {detail.spec.affectedFiles.map((file, idx) => (
                      <li key={`${idx}-${file}`}>
                        <code>{file}</code>
                      </li>
                    ))}
                  </ul>
                ) : (
                  <p className="history-empty-note">Sin archivos listados.</p>
                )}
              </div>
            </div>
          ) : (
            <p className="history-empty-note">Esta Ejecución no generó una Spec.</p>
          )}
        </div>
      </details>

      {/* Veredictos: abiertos solo si algo no salió aprobado */}
      <details className="history-section" open={lastRound !== undefined && !allApproved}>
        <summary>
          <span className="summary-main">
            <h2>Veredictos ({detail.verdicts.length})</h2>
            {lastRound ? (
              <StatusBadge
                tone={allApproved ? 'success' : 'warning'}
                label={`${approvedCount}/${lastRound.verdicts.length} aprobada`}
              />
            ) : null}
          </span>
        </summary>
        <div className="section-body">
          {verdictRounds.length > 0 ? (
            <div className="history-rounds">
              {verdictRounds.map((group) => (
                <div key={group.round} className="history-round-group">
                  <h3 className="history-round-title">Ronda {group.round}</h3>
                  <div className="history-verdicts-list">
                    {group.verdicts.map((verdict) => (
                      <article
                        key={`${verdict.stageId}-${verdict.reviewer}`}
                        className="history-verdict-card"
                      >
                        <div className="history-verdict-head">
                          <div className="history-verdict-reviewer">
                            <strong>
                              {REVIEWER_DISPLAY_LABELS[verdict.reviewer] ?? verdict.reviewer}
                            </strong>
                            <StatusBadge
                              tone={decisionTone(verdict.decision)}
                              label={VERDICT_DECISION_LABELS[verdict.decision]}
                            />
                          </div>
                          <div className="history-verdict-meta">
                            <code>{verdict.model}</code> · {verdict.attempts} intento/s
                          </div>
                        </div>
                        <p className="history-verdict-summary">{verdict.summary}</p>
                        {verdict.findings.length > 0 ? (
                          <ul className="history-findings-list">
                            {verdict.findings.map((finding, idx) => (
                              <li
                                key={`${finding.file}-${finding.line ?? 'none'}-${idx}`}
                                className="history-finding-item"
                              >
                                <div className="history-finding-head">
                                  <span className="history-finding-severity">{finding.severity}</span>
                                  <code className="history-finding-location">
                                    {finding.file}
                                    {finding.line != null ? `:${finding.line}` : ''}
                                  </code>
                                </div>
                                <p className="history-finding-message">{finding.message}</p>
                              </li>
                            ))}
                          </ul>
                        ) : (
                          <p className="history-empty-note">Sin hallazgos en esta revisión.</p>
                        )}
                      </article>
                    ))}
                  </div>
                </div>
              ))}
            </div>
          ) : (
            <p className="history-empty-note">No hay Veredictos registrados para esta Ejecución.</p>
          )}
        </div>
      </details>

      {/* Pruebas: abiertas solo si algo falló */}
      <details className="history-section" open={report !== null && report !== undefined && !testsOk}>
        <summary>
          <span className="summary-main">
            <h2>Pruebas</h2>
            {report ? (
              <StatusBadge
                tone={testsOk ? 'success' : 'danger'}
                label={
                  !report.buildSucceeded
                    ? 'No compila'
                    : report.failedTests > 0
                      ? `${report.failedTests} fallan`
                      : `${report.passedTests} pasan`
                }
              />
            ) : null}
          </span>
        </summary>
        <div className="section-body">
          {report ? (
            <div className="history-tests-box">
              <div className="history-tests-summary">
                <StatusBadge
                  tone={report.buildSucceeded ? 'success' : 'danger'}
                  label={report.buildSucceeded ? 'Compilación correcta' : 'Compilación fallida'}
                />
                <span className="history-test-stat history-test-stat--pass">
                  Pasados: <strong>{report.passedTests}</strong>
                </span>
                <span className="history-test-stat history-test-stat--fail">
                  Fallados: <strong>{report.failedTests}</strong>
                </span>
                <span className="history-test-stat">
                  Omitidos: <strong>{report.skippedTests}</strong>
                </span>
                <span className="history-test-stat">
                  Total: <strong>{report.totalTests}</strong>
                </span>
                <span className="history-test-stat">
                  Duración: <code>{report.duration}</code>
                </span>
              </div>

              {report.testsCounted === false ? (
                <p className="history-empty-note">
                  No se pudieron contar las pruebas: el perfil del proyecto no produce informe de
                  resultados y se ha decidido por el código de salida.
                </p>
              ) : null}

              {report.newTests.length > 0 ? (
                <div className="history-tests-subblock">
                  <h3>Nuevos tests ({report.newTests.length})</h3>
                  <ul className="history-code-list">
                    {report.newTests.map((testName, idx) => (
                      <li key={`${idx}-${testName}`}>
                        <code>{testName}</code>
                      </li>
                    ))}
                  </ul>
                </div>
              ) : null}

              {report.failedTestCases.length > 0 ? (
                <div className="history-tests-subblock">
                  <h3>Casos fallados ({report.failedTestCases.length})</h3>
                  <ul className="history-failed-tests-list">
                    {report.failedTestCases.map((tc, idx) => (
                      <li key={`${tc.name}-${idx}`} className="history-failed-test-item">
                        <div className="history-failed-test-head">
                          <code>{tc.name}</code>
                          <StatusBadge tone="danger" label={tc.outcome} />
                        </div>
                        {tc.errorMessage ? (
                          <pre className="history-failed-test-error">{tc.errorMessage}</pre>
                        ) : null}
                      </li>
                    ))}
                  </ul>
                </div>
              ) : null}

              {report.preexistingFailures && report.preexistingFailures.length > 0 ? (
                <div className="history-tests-subblock">
                  <h3>Fallos previos que no bloquean ({report.preexistingFailures.length})</h3>
                  <ul className="history-code-list">
                    {report.preexistingFailures.map((tc, idx) => (
                      <li key={`${tc.name}-${idx}`}>
                        <code>{tc.name}</code>
                      </li>
                    ))}
                  </ul>
                </div>
              ) : null}
            </div>
          ) : (
            <p className="history-empty-note">
              No hay informe de pruebas registrado para esta Ejecución.
            </p>
          )}
        </div>
      </details>
    </div>
  )
}

export function RunHistoryView({
  token,
  runs,
  loadingRuns,
  runsError,
  onRefreshRuns,
  onOpenLive,
  onLogout,
}: RunHistoryViewProps) {
  const [stateFilter, setStateFilter] = useState<HistoryStateFilter>('all')
  const [query, setQuery] = useState('')
  const [selectedHistoryRunId, setSelectedHistoryRunId] = useState<string | null>(
    () => runs[0]?.runId ?? null,
  )
  const [detailReloadTick, setDetailReloadTick] = useState(0)
  const [detailState, setDetailState] = useState<DetailState>({ kind: 'idle' })
  const [cancellingRunIds, setCancellingRunIds] = useState<ReadonlySet<string>>(() => new Set())
  const [cancelError, setCancelError] = useState<string | null>(null)
  const [ignoredEvents, setIgnoredEvents] = useState<readonly IgnoredEventSummary[]>([])
  const [ignoredLoading, setIgnoredLoading] = useState(true)
  const [ignoredError, setIgnoredError] = useState<string | null>(null)
  const [ignoredReloadTick, setIgnoredReloadTick] = useState(0)

  // Eventos ignorados (FR-8): se cargan al abrir el Historial y con «Actualizar».
  useEffect(() => {
    const controller = new AbortController()
    setIgnoredLoading(true)
    void fetchIgnoredEvents(token, 20, controller.signal)
      .then((events) => {
        if (controller.signal.aborted) return
        setIgnoredEvents(events)
        setIgnoredError(null)
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        setIgnoredError(err instanceof Error ? err.message : 'No se pudieron cargar los Eventos ignorados.')
      })
      .finally(() => {
        if (!controller.signal.aborted) setIgnoredLoading(false)
      })
    return () => {
      controller.abort()
    }
  }, [token, ignoredReloadTick, onLogout])

  const selectedRunIdRef = useRef<string | null>(selectedHistoryRunId)
  selectedRunIdRef.current = selectedHistoryRunId

  const handleCancelHistoryRun = useCallback(
    async (runId: string) => {
      setCancellingRunIds((prev) => {
        const next = new Set(prev)
        next.add(runId)
        return next
      })
      if (selectedRunIdRef.current === runId) {
        setCancelError(null)
      }
      try {
        await cancelRun(token, runId)
        onRefreshRuns()
        if (selectedRunIdRef.current === runId) {
          setDetailReloadTick((n) => n + 1)
        }
      } catch (err) {
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
        } else if (selectedRunIdRef.current === runId) {
          setCancelError(
            err instanceof Error ? err.message : 'No se pudo cancelar la Ejecución.',
          )
        }
      } finally {
        setCancellingRunIds((prev) => {
          if (!prev.has(runId)) {
            return prev
          }
          const next = new Set(prev)
          next.delete(runId)
          return next
        })
      }
    },
    [token, onRefreshRuns, onLogout],
  )

  const handleDeleteRun = useCallback(
    async (runId: string) => {
      try {
        await deleteHistoryItem(token, 'runs', runId)
      } catch (err) {
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        throw err
      }
      onRefreshRuns()
    },
    [token, onRefreshRuns, onLogout],
  )

  const filteredRuns = useMemo(
    () => filterHistoryRuns(runs, stateFilter, query),
    [runs, stateFilter, query],
  )

  // Si no hay selección activa o ya no existe en la lista filtrada, selecciona el primero filtrado.
  useEffect(() => {
    if (
      selectedHistoryRunId &&
      filteredRuns.some((run) => run.runId === selectedHistoryRunId)
    ) {
      return
    }
    setSelectedHistoryRunId(filteredRuns[0]?.runId ?? null)
  }, [filteredRuns, selectedHistoryRunId])

  // Carga el detalle completo con AbortController y guarda contra condiciones de carrera.
  useEffect(() => {
    if (!selectedHistoryRunId) {
      setDetailState({ kind: 'idle' })
      return
    }

    const runId = selectedHistoryRunId
    const controller = new AbortController()
    setCancelError(null)
    setDetailState({ kind: 'loading', runId })

    void fetchRunDetail(token, runId, controller.signal)
      .then((detail) => {
        if (controller.signal.aborted || selectedRunIdRef.current !== runId) {
          return
        }
        setDetailState({ kind: 'loaded', detail })
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted || selectedRunIdRef.current !== runId) {
          return
        }
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        setDetailState({
          kind: 'error',
          runId,
          message:
            err instanceof Error
              ? err.message
              : 'No se pudo cargar el detalle de la Ejecución.',
        })
      })

    return () => {
      controller.abort()
    }
  }, [token, selectedHistoryRunId, detailReloadTick, onLogout])

  return (
    <div
      id="panel-history"
      role="tabpanel"
      aria-labelledby="tab-history"
      className="panel-body history-body"
    >
      <aside className="sidebar history-sidebar">
        <div className="sidebar-header">
          <h2>
            Historial{' '}
            <span className="count">
              {filteredRuns.length === runs.length
                ? runs.length
                : `${filteredRuns.length} de ${runs.length}`}
            </span>
          </h2>
          <div className="sidebar-actions">
            <button
              type="button"
              className="btn btn-ghost btn-sm"
              aria-label="Actualizar el historial"
              onClick={() => {
                onRefreshRuns()
                setDetailReloadTick((n) => n + 1)
                setIgnoredReloadTick((n) => n + 1)
              }}
              disabled={loadingRuns}
            >
              <Icon name={loadingRuns ? 'spinner' : 'refresh'} />
              {loadingRuns ? 'Actualizando…' : 'Actualizar'}
            </button>
          </div>
        </div>

        <div className="history-controls">
          <TextInput
            id="history-search-input"
            label="Buscar Ejecuciones por shortId o repositorio"
            srOnlyLabel
            type="search"
            className="history-search"
            placeholder="Buscar por #id o repo/issue…"
            trimOnBlur={false}
            value={query}
            onValueChange={setQuery}
          />

          <div className="history-filters" role="group" aria-label="Filtrar por estado">
            {HISTORY_FILTER_OPTIONS.map((option) => (
              <button
                key={option.value}
                type="button"
                aria-pressed={stateFilter === option.value}
                className={`history-filter-btn${stateFilter === option.value ? ' active' : ''}`}
                onClick={() => setStateFilter(option.value)}
              >
                {option.label}
              </button>
            ))}
          </div>
        </div>

        {runs.length > 0 ? (
          <div className="history-cleanup-row">
            <CleanupButton token={token} noun={RUNS_NOUN} onCleaned={onRefreshRuns} onLogout={onLogout} />
          </div>
        ) : null}

        {runsError ? (
          <div className="error-banner" style={{ margin: 'var(--space-2) var(--space-3) 0' }} role="alert">
            {runsError}
          </div>
        ) : null}

        <div className="runs-list">
          {runs.length === 0 ? (
            loadingRuns ? (
              <Loading label="Cargando historial…" />
            ) : (
              <EmptyState
                title="Aún no hay ejecuciones"
                hint="Cuando lances un trabajo, quedará registrado aquí."
              />
            )
          ) : filteredRuns.length === 0 ? (
            <EmptyState
              title="Nada coincide"
              hint="Prueba con otro filtro o quita la búsqueda."
              action={
                <button
                  type="button"
                  className="btn btn-sm"
                  onClick={() => {
                    setQuery('')
                    setStateFilter('all')
                  }}
                >
                  Quitar filtros
                </button>
              }
            />
          ) : (
            filteredRuns.map((run) => {
              const origin = getRunOrigin(run.objectKey)
              return (
                <div key={run.runId} className="run-row">
                  <button
                    type="button"
                    aria-current={run.runId === selectedHistoryRunId ? 'true' : undefined}
                    className={`run-item${run.runId === selectedHistoryRunId ? ' selected' : ''}`}
                    onClick={() => setSelectedHistoryRunId(run.runId)}
                  >
                    <div className="run-item-top">
                      <div className="run-object-key" title={run.objectKey}>
                        {run.objectKey}
                      </div>
                    </div>
                    <div className="run-item-top">
                      <RunStatusBadge state={run.state} stage={STATE_LABELS[run.state]} />
                      <span className="run-meta">{formatShortDateTime(run.createdAt)}</span>
                    </div>
                    {run.failureReason ? (
                      <div className="run-failure-tag">{run.failureReason}</div>
                    ) : null}
                    <div className="run-meta history-item-footer">
                      <span>
                        <span className="run-short-id">#{run.shortId}</span>
                        {origin ? (
                          <>
                            {' '}
                            <span className={origin === 'ci' ? 'pill pill-origin-ci' : 'pill'}>
                              {RUN_ORIGIN_LABELS[origin]}
                            </span>
                          </>
                        ) : null}
                      </span>
                      <span>{formatDuration(run.createdAt, run.updatedAt)}</span>
                      {run.cost && (run.cost.isEstimable || run.cost.hasUnpricedModels) ? (
                        <span>{formatCostDisplay(run.cost)}</span>
                      ) : null}
                    </div>
                  </button>
                  <DeleteItemButton
                    what={`la Ejecución #${run.shortId}`}
                    disabledReason={
                      isRunFinished(run.state)
                        ? undefined
                        : 'Sigue en marcha. Cancélala y, cuando termine, podrás borrarla.'
                    }
                    onDelete={() => handleDeleteRun(run.runId)}
                  />
                </div>
              )
            })
          )}
        </div>

        <IgnoredEventsList
          events={ignoredEvents}
          loading={ignoredLoading}
          error={ignoredError}
          token={token}
          onChanged={() => setIgnoredReloadTick((n) => n + 1)}
          onLogout={onLogout}
        />
      </aside>

      <main className="workspace history-detail-pane">
        {selectedHistoryRunId === null ? (
          <div className="empty-workspace">
            <h2>Elige una ejecución</h2>
            <p>Verás qué pasó, cuánto costó y la PR que salió.</p>
          </div>
        ) : detailState.kind === 'loaded' && detailState.detail.runId === selectedHistoryRunId ? (
          <RunHistoryDetail
            key={detailState.detail.runId}
            detail={detailState.detail}
            token={token}
            onLogout={onLogout}
            onOpenLive={onOpenLive}
            onCancelRun={(runId) => void handleCancelHistoryRun(runId)}
            cancelling={cancellingRunIds.has(detailState.detail.runId)}
            cancelError={cancelError}
          />
        ) : detailState.kind === 'error' && detailState.runId === selectedHistoryRunId ? (
          <div className="empty-workspace">
            <div className="error-banner" role="alert">
              {detailState.message}
            </div>
            <button
              type="button"
              className="btn"
              style={{ marginTop: 'var(--space-3)' }}
              onClick={() => setDetailReloadTick((n) => n + 1)}
            >
              Reintentar
            </button>
          </div>
        ) : (
          <Loading label="Cargando detalle…" />
        )}
      </main>
    </div>
  )
}
