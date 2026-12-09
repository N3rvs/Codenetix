import { useCallback, useEffect, useRef, useState } from 'react'
import {
  deleteHistoryItem,
  fetchCiWatchOverview,
  isSafeHttpUrl,
  UnauthorizedError,
} from '../api/client'
import type {
  CiFailureInfo,
  CiFailureOutcome,
  CiPermissionWarningResponse,
  CiRepositoryStatus,
  CiWatchedRepository,
  CiWatchOverviewResponse,
} from '../api/generated'
import { formatDateTime } from '../history/runMetrics'
import { CI_FAILURES_NOUN, CleanupButton, DeleteItemButton } from './HistoryCleanup'
import { executeToggleCiWatch } from './RepoIssuePicker'
import { EmptyState, Icon, Loading, StatusBadge, type Tone } from './StatusBadge'

export const CI_APP_PERMISSION_ADVICE =
  'Añade Actions: read y Checks: read, y acepta el cambio en la instalación.'

export const NO_WATCHED_REPOS_MESSAGE = 'Aún no vigilas ningún repositorio.'

export const NO_WATCHED_REPOS_HINT =
  'Elige los repos cuya rama principal quieres vigilar y CodeNetix propondrá el arreglo cuando falle.'

export const CI_OUTCOME_LABELS: Record<CiFailureOutcome, string> = {
  RunLaunched: 'Ejecución lanzada',
  Duplicate: 'Duplicado',
  AlreadyFixed: 'Ya arreglado',
  DailyLimit: 'Límite diario',
  SelfCaused: 'Commit propio',
}

export const CI_REPO_STATUS_LABELS: Record<CiRepositoryStatus, string> = {
  Pending: 'Pendiente de sondeo',
  Ok: 'Vigilando',
  MissingPermission: 'Falta de permiso',
  Unavailable: 'Sin respuesta',
}

function outcomeTone(outcome: CiFailureOutcome): Tone {
  switch (outcome) {
    case 'RunLaunched':
    case 'AlreadyFixed':
      return 'success'
    case 'DailyLimit':
      return 'warning'
    case 'Duplicate':
    case 'SelfCaused':
      return 'neutral'
  }
}

function repoStatusTone(status: CiRepositoryStatus): Tone {
  switch (status) {
    case 'Ok':
      return 'success'
    case 'MissingPermission':
      return 'danger'
    case 'Unavailable':
      return 'warning'
    case 'Pending':
      return 'neutral'
  }
}

function conclusionLabel(conclusion: string): string {
  if (conclusion === 'timed_out') return 'Tiempo agotado'
  if (conclusion === 'failure') return 'Fallo'
  return conclusion
}

export interface CiWatchViewProps {
  token: string
  /** Se incrementa cuando cambia «Vigilar CI» desde el modal de «Mis repos». */
  reloadTick?: number
  /** Abre en el Panel la Ejecución lanzada por un fallo de CI. */
  onOpenRun: (runId: string) => void
  /** Abre «Lanzar trabajo» en la pestaña «Mis repos». */
  onOpenRepoPicker: () => void
  onLogout: (reason?: string) => void
  /** Pruebas (SSR): estado inicial precargado. */
  initialOverview?: CiWatchOverviewResponse | null
  initialError?: string | null
}

/**
 * Vista «CI» (historia 9.4): repos vigilados, avisos de permisos de GitHub Actions/Checks y fallos detectados
 * en la rama principal con lo que hizo CodeNetix en cada caso.
 */
export function CiWatchView({
  token,
  reloadTick = 0,
  onOpenRun,
  onOpenRepoPicker,
  onLogout,
  initialOverview,
  initialError = null,
}: CiWatchViewProps) {
  const [overview, setOverview] = useState<CiWatchOverviewResponse | null>(initialOverview ?? null)
  const [loading, setLoading] = useState(initialOverview === undefined && initialError === null)
  const [error, setError] = useState<string | null>(initialError)
  const [manualTick, setManualTick] = useState(0)
  const [stoppingRepo, setStoppingRepo] = useState<string | null>(null)
  const stopAbortRef = useRef<AbortController | null>(null)

  useEffect(() => {
    return () => {
      stopAbortRef.current?.abort()
    }
  }, [])

  useEffect(() => {
    if (initialOverview !== undefined && manualTick === 0 && reloadTick === 0) {
      return
    }

    const controller = new AbortController()
    setLoading(true)
    fetchCiWatchOverview(token, 50, controller.signal)
      .then((loaded) => {
        if (controller.signal.aborted) return
        setOverview(loaded)
        setError(null)
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        setError(
          err instanceof Error ? err.message : 'No se pudo cargar el estado de vigilancia del CI.',
        )
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          setLoading(false)
        }
      })

    return () => controller.abort()
  }, [token, initialOverview, reloadTick, manualTick, onLogout])

  const handleStopWatching = useCallback(
    (fullName: string) => {
      const [owner, repo] = fullName.split('/')
      if (!owner || !repo || stoppingRepo !== null) {
        return
      }

      stopAbortRef.current?.abort()
      const controller = new AbortController()
      stopAbortRef.current = controller

      void executeToggleCiWatch({
        token,
        owner,
        repo,
        watched: false,
        signal: controller.signal,
        onSavingChange: (saving) => setStoppingRepo(saving ? fullName : null),
        onError: setError,
        onSuccess: () => {
          setOverview((prev) =>
            prev
              ? {
                  ...prev,
                  watchedRepositories: prev.watchedRepositories.filter(
                    (item) => item.fullName.toLowerCase() !== fullName.toLowerCase(),
                  ),
                }
              : prev,
          )
          setManualTick((n) => n + 1)
        },
        onLogout,
      })
    },
    [token, stoppingRepo, onLogout],
  )

  const handleDeleteFailure = useCallback(
    async (failureId: string) => {
      try {
        await deleteHistoryItem(token, 'ciFailures', failureId)
      } catch (err) {
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        throw err
      }
      setManualTick((n) => n + 1)
    },
    [token, onLogout],
  )

  const watchedRepositories = overview?.watchedRepositories ?? []
  const failures = overview?.failures ?? []
  const hasMissingRepoPermission = watchedRepositories.some(
    (repo) => repo.status === 'MissingPermission',
  )
  const permissionWarning: CiPermissionWarningResponse | null =
    overview?.permissionWarning ??
    (hasMissingRepoPermission
      ? {
          mode: 'App',
          message: CI_APP_PERMISSION_ADVICE,
          settingsUrl: null,
          manageUrl: null,
        }
      : null)

  return (
    <div id="panel-ci" role="tabpanel" aria-labelledby="tab-ci" className="panel-body ci-view-body">
      <main className="workspace ci-workspace">
        <div className="ci-content">
          <header className="history-detail-header">
            <div className="history-detail-title-block">
              <h1>Vigilancia del CI</h1>
              <p className="ci-subtitle">Si falla la rama principal de un repo vigilado, CodeNetix propone el arreglo.</p>
            </div>
            <div className="history-detail-actions">
              <button
                type="button"
                className="btn btn-ghost"
                onClick={() => setManualTick((n) => n + 1)}
                disabled={loading}
              >
                <Icon name={loading ? 'spinner' : 'refresh'} />
                {loading ? 'Actualizando…' : 'Actualizar'}
              </button>
              <button type="button" className="btn btn-primary" onClick={onOpenRepoPicker}>
                Mis repos
              </button>
            </div>
          </header>

          {error ? (
            <div className="error-banner" role="alert">
              {error}
            </div>
          ) : null}

          {permissionWarning ? (
            <CiPermissionBanner warning={permissionWarning} />
          ) : null}

          {overview === null && loading ? (
            <section className="history-section">
              <Loading label="Cargando vigilancia del CI…" />
            </section>
          ) : (
            <>
              <section className="history-section" aria-labelledby="ci-watched-heading">
                <div className="history-section-head">
                  <h2 id="ci-watched-heading">
                    Repositorios vigilados ({watchedRepositories.length})
                  </h2>
                </div>
                {watchedRepositories.length === 0 ? (
                  <EmptyState
                    title={NO_WATCHED_REPOS_MESSAGE}
                    hint={NO_WATCHED_REPOS_HINT}
                    action={
                      <button type="button" className="btn btn-primary" onClick={onOpenRepoPicker}>
                        Elegir repos
                        <Icon name="arrow" />
                      </button>
                    }
                  />
                ) : (
                  <ul className="ci-watched-list">
                    {watchedRepositories.map((repo) => (
                      <WatchedRepoRow
                        key={repo.fullName}
                        repo={repo}
                        stopping={stoppingRepo === repo.fullName}
                        onStopWatching={handleStopWatching}
                      />
                    ))}
                  </ul>
                )}
              </section>

              <section className="history-section" aria-labelledby="ci-failures-heading">
                <div className="history-section-head">
                  <h2 id="ci-failures-heading">Fallos detectados ({failures.length})</h2>
                  {failures.length > 0 ? (
                    <CleanupButton
                      token={token}
                      noun={CI_FAILURES_NOUN}
                      onCleaned={() => setManualTick((n) => n + 1)}
                      onLogout={onLogout}
                    />
                  ) : null}
                </div>
                {failures.length === 0 ? (
                  <EmptyState
                    title={
                      watchedRepositories.length === 0
                        ? 'Sin repos vigilados, sin fallos que ver'
                        : 'Todo en verde'
                    }
                    hint={
                      watchedRepositories.length === 0
                        ? 'Activa «Vigilar CI» en algún repositorio.'
                        : 'No se ha detectado ningún fallo en la rama principal.'
                    }
                  />
                ) : (
                  <ul className="ci-failures-list">
                    {failures.map((failure) => (
                      <CiFailureCard
                        key={failure.id}
                        failure={failure}
                        onOpenRun={onOpenRun}
                        onDelete={handleDeleteFailure}
                      />
                    ))}
                  </ul>
                )}
              </section>
            </>
          )}
        </div>
      </main>
    </div>
  )
}

export function CiPermissionBanner({ warning }: { warning: CiPermissionWarningResponse }) {
  const message =
    warning.mode === 'Token'
      ? warning.message
      : warning.message.includes('Actions: read')
        ? warning.message
        : CI_APP_PERMISSION_ADVICE

  return (
    <div className="warning-banner ci-permission-banner" role="alert">
      <div className="ci-permission-text">
        <strong>Faltan permisos en GitHub.</strong> {message}
      </div>
      {warning.settingsUrl && isSafeHttpUrl(warning.settingsUrl) ? (
        <div className="ci-permission-actions">
          <a
            href={warning.settingsUrl}
            target="_blank"
            rel="noopener noreferrer"
            className="btn btn-sm"
          >
            Abrir ajustes de la app
          </a>
          {warning.manageUrl && isSafeHttpUrl(warning.manageUrl) ? (
            <a
              href={warning.manageUrl}
              target="_blank"
              rel="noopener noreferrer"
              className="btn btn-sm"
            >
              Revisar instalación
            </a>
          ) : null}
        </div>
      ) : null}
    </div>
  )
}

function WatchedRepoRow({
  repo,
  stopping,
  onStopWatching,
}: {
  repo: CiWatchedRepository
  stopping: boolean
  onStopWatching: (fullName: string) => void
}) {
  return (
    <li className="ci-watched-row">
      <div className="ci-watched-main">
        <div className="ci-watched-title">
          <strong>{repo.fullName}</strong>
          {repo.branch ? <code>{repo.branch}</code> : null}
          <StatusBadge tone={repoStatusTone(repo.status)} label={CI_REPO_STATUS_LABELS[repo.status]} />
        </div>
        <div className="run-meta">
          {repo.lastCheckedAt
            ? `Última comprobación: ${formatDateTime(repo.lastCheckedAt)}`
            : `Activado el ${formatDateTime(repo.watchedSince)}`}
          {repo.message ? ` · ${repo.message}` : ''}
        </div>
      </div>
      <button
        type="button"
        className="btn btn-sm"
        disabled={stopping}
        aria-label={`Dejar de vigilar CI en ${repo.fullName}`}
        onClick={() => onStopWatching(repo.fullName)}
      >
        {stopping ? 'Desactivando…' : 'Dejar de vigilar'}
      </button>
    </li>
  )
}

export function CiFailureCard({
  failure,
  onOpenRun,
  onDelete,
}: {
  failure: CiFailureInfo
  onOpenRun: (runId: string) => void
  /** Si se pasa, aparece el botón de borrar este fallo del registro. */
  onDelete?: (failureId: string) => Promise<void>
}) {
  return (
    <li className="ci-failure-card">
      <div className="ci-failure-head">
        <div className="ci-failure-title">
          <strong>{failure.repository}</strong>
          <span className="ci-failure-sep">·</span>
          <span>
            {failure.workflow} <code>#{failure.runNumber}</code>
          </span>
        </div>
        <StatusBadge tone={outcomeTone(failure.outcome)} label={CI_OUTCOME_LABELS[failure.outcome]} />
      </div>

      <div className="ci-failure-meta">
        <span className="ci-failure-result">{conclusionLabel(failure.conclusion)}</span>
        <span>{formatDateTime(failure.failedAt)}</span>
      </div>

      {failure.detail ? <p className="ci-failure-detail">{failure.detail}</p> : null}

      <details className="fold">
        <summary>Detalles técnicos</summary>
        <div className="ci-failure-meta">
          <span>
            Rama: <code>{failure.branch}</code>
          </span>
          <span>
            Commit: <code>{failure.headSha.slice(0, 7)}</code>
          </span>
        </div>
      </details>

      <div className="ci-failure-actions">
        {isSafeHttpUrl(failure.runUrl) ? (
          <a
            href={failure.runUrl}
            target="_blank"
            rel="noopener noreferrer"
            className="btn btn-sm"
          >
            Ver en GitHub
            <Icon name="arrowUpRight" />
          </a>
        ) : null}
        {failure.runId ? (
          <button
            type="button"
            className="btn btn-primary btn-sm"
            onClick={() => onOpenRun(failure.runId!)}
          >
            Ver ejecución
            <Icon name="arrow" />
          </button>
        ) : null}
        {onDelete ? (
          <DeleteItemButton what="este fallo del registro" onDelete={() => onDelete(failure.id)} />
        ) : null}
      </div>
    </li>
  )
}
