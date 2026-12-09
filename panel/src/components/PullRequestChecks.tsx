import { useEffect, useState } from 'react'
import {
  ApiHttpError,
  fetchRunChecks,
  isSafeHttpUrl,
  PR_CHECKS_MAX_POLL_DURATION_MS,
  PR_CHECKS_POLL_INTERVAL_MS,
  UnauthorizedError,
} from '../api/client'
import type { CommitChecksState, RunChecksResponse } from '../api/generated'
import { CI_APP_PERMISSION_ADVICE } from './CiWatchView'
import { Icon, Loading, StatusBadge, type Tone } from './StatusBadge'

export const COMMIT_CHECKS_STATE_LABELS: Record<CommitChecksState, string> = {
  Pending: 'Pendiente',
  Success: 'Éxito',
  Failure: 'Fallo',
  None: 'Sin comprobaciones',
  Unavailable: 'Comprobaciones sin respuesta',
}

function checksTone(state: CommitChecksState): Tone {
  switch (state) {
    case 'Success':
      return 'success'
    case 'Failure':
      return 'danger'
    case 'Pending':
      return 'info'
    case 'Unavailable':
      return 'warning'
    case 'None':
      return 'neutral'
  }
}

function createAbortError(): Error {
  const err = new Error('Sondeo de comprobaciones cancelado.')
  err.name = 'AbortError'
  return err
}

function sleepWithAbort(ms: number, signal: AbortSignal): Promise<void> {
  if (signal.aborted) {
    return Promise.reject(createAbortError())
  }

  return new Promise<void>((resolve, reject) => {
    const onAbort = () => {
      clearTimeout(timer)
      signal.removeEventListener('abort', onAbort)
      reject(createAbortError())
    }

    const timer = setTimeout(() => {
      signal.removeEventListener('abort', onAbort)
      resolve()
    }, ms)

    signal.addEventListener('abort', onAbort, { once: true })
  })
}

export interface PollPullRequestChecksParams {
  token: string
  runId: string
  signal: AbortSignal
  /** Intervalo entre refrescos (nunca menor de 60 s). */
  pollIntervalMs?: number
  /** Duración máxima de sondeo mientras siga pendiente (nunca mayor de 2 h). */
  maxDurationMs?: number
  onLoadingChange?: (loading: boolean) => void
  onChecks: (checks: RunChecksResponse) => void
  onError: (message: string | null) => void
  onLogout?: (reason?: string) => void
}

/**
 * Consulta el estado de las comprobaciones de la PR al abrir el detalle y, mientras siga `Pending`,
 * vuelve a consultar como máximo cada 60 s y durante 2 horas como máximo, cancelándose al cerrar (`signal`).
 */
export async function pollPullRequestChecks({
  token,
  runId,
  signal,
  pollIntervalMs = PR_CHECKS_POLL_INTERVAL_MS,
  maxDurationMs = PR_CHECKS_MAX_POLL_DURATION_MS,
  onLoadingChange,
  onChecks,
  onError,
  onLogout,
}: PollPullRequestChecksParams): Promise<void> {
  if (signal.aborted) {
    return
  }

  const intervalMs = Math.max(PR_CHECKS_POLL_INTERVAL_MS, pollIntervalMs)
  const boundedMaxMs = Math.min(PR_CHECKS_MAX_POLL_DURATION_MS, Math.max(0, maxDurationMs))
  const deadline = Date.now() + boundedMaxMs

  onLoadingChange?.(true)
  onError(null)

  let latest: RunChecksResponse
  try {
    latest = await fetchRunChecks(token, runId, signal)
  } catch (err: unknown) {
    if (signal.aborted || (err instanceof Error && err.name === 'AbortError')) {
      return
    }
    onLoadingChange?.(false)
    if (err instanceof UnauthorizedError) {
      onLogout?.(err.message)
      return
    }
    onError(
      err instanceof Error ? err.message : 'No se pudo consultar el estado de los checks de la PR.',
    )
    return
  }

  if (signal.aborted) {
    return
  }

  onLoadingChange?.(false)
  onChecks(latest)

  while (latest.state === 'Pending' && !latest.missingPermission && !signal.aborted) {
    if (Date.now() + intervalMs > deadline) {
      return
    }

    try {
      await sleepWithAbort(intervalMs, signal)
    } catch {
      return
    }

    if (signal.aborted) {
      return
    }

    try {
      latest = await fetchRunChecks(token, runId, signal)
    } catch (err: unknown) {
      if (signal.aborted || (err instanceof Error && err.name === 'AbortError')) {
        return
      }
      if (err instanceof UnauthorizedError) {
        onLogout?.(err.message)
        return
      }
      if (err instanceof ApiHttpError && err.status >= 400 && err.status < 500) {
        onError(err.message)
        return
      }
      onError(
        err instanceof Error
          ? err.message
          : 'No se pudo refrescar el estado de los checks de la PR.',
      )
      return
    }

    if (signal.aborted) {
      return
    }

    onChecks(latest)
  }
}

export interface PullRequestChecksProps {
  token?: string
  runId: string
  onLogout?: (reason?: string) => void
  /** Pruebas (SSR): estado inicial precargado. */
  initialChecks?: RunChecksResponse | null
  initialError?: string | null
}

/**
 * Bloque de comprobaciones (*checks*) del commit de la PR abierta por CodeNetix en el detalle de una Ejecución.
 */
export function PullRequestChecks({
  token,
  runId,
  onLogout,
  initialChecks,
  initialError = null,
}: PullRequestChecksProps) {
  const [checks, setChecks] = useState<RunChecksResponse | null>(initialChecks ?? null)
  const [loading, setLoading] = useState(
    initialChecks === undefined && initialError === null && Boolean(token),
  )
  const [error, setError] = useState<string | null>(initialError)

  useEffect(() => {
    if (!token || initialChecks !== undefined) {
      return
    }

    const controller = new AbortController()
    void pollPullRequestChecks({
      token,
      runId,
      signal: controller.signal,
      onLoadingChange: setLoading,
      onChecks: setChecks,
      onError: setError,
      onLogout,
    })

    return () => {
      controller.abort()
    }
  }, [token, runId, initialChecks, onLogout])

  return (
    <div className="pr-checks-box" aria-live="polite">
      <div className="pr-checks-head">
        <div className="pr-checks-title-group">
          <span className="pr-checks-label">Comprobaciones</span>
          {checks ? (
            <StatusBadge tone={checksTone(checks.state)} label={COMMIT_CHECKS_STATE_LABELS[checks.state]} />
          ) : loading ? (
            <Loading label="Comprobando…" inline />
          ) : null}
          {checks && checks.total > 0 ? (
            <span className="pr-checks-counts">
              {checks.succeeded} en verde · {checks.failed} con fallo · {checks.pending} en curso
            </span>
          ) : null}
        </div>

        {checks && isSafeHttpUrl(checks.checksUrl) ? (
          <a
            href={checks.checksUrl}
            target="_blank"
            rel="noopener noreferrer"
            className="btn btn-ghost btn-sm"
          >
            Ver checks en GitHub
            <Icon name="arrowUpRight" />
          </a>
        ) : null}
      </div>

      {error ? (
        <div className="error-banner" role="alert">
          {error}
        </div>
      ) : null}

      {checks?.missingPermission ? (
        <div className="warning-banner pr-checks-warning" role="alert">
          <span>
            {checks.permissionAdvice ?? CI_APP_PERMISSION_ADVICE}
          </span>
          {checks.appSettingsUrl && isSafeHttpUrl(checks.appSettingsUrl) ? (
            <>
              {' '}
              <a href={checks.appSettingsUrl} target="_blank" rel="noopener noreferrer">
                Abrir ajustes de la app
              </a>
            </>
          ) : null}
        </div>
      ) : checks?.reason ? (
        <p className="run-meta">{checks.reason}</p>
      ) : null}

      {checks && checks.checks.length > 0 ? (
        <ul className="pr-checks-list">
          {checks.checks.map((item, idx) => (
            <li key={`${item.name}-${idx}`} className="pr-checks-item">
              <StatusBadge tone={checksTone(item.state)} label={COMMIT_CHECKS_STATE_LABELS[item.state]} />
              {item.url && isSafeHttpUrl(item.url) ? (
                <a href={item.url} target="_blank" rel="noopener noreferrer">
                  {item.name}
                </a>
              ) : (
                <span>{item.name}</span>
              )}
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  )
}
