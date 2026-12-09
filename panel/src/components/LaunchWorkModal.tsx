import { useCallback, useEffect, useRef, useState } from 'react'
import {
  generateRequestId,
  submitManualEvent,
  UnauthorizedError,
  waitForEventRun,
} from '../api/client'
import { RepoIssuePicker } from './RepoIssuePicker'
import { TextInput, useModalFocus, validateIssueUrl } from './FormFields'
import { Icon } from './StatusBadge'

export interface LaunchWorkModalProps {
  open: boolean
  token: string
  /** Pestaña inicial: el Panel abre «Mis repos» cuando hay credenciales de GitHub; por defecto «Pegar enlace». */
  initialTab?: LaunchTab
  onClose: () => void
  onRunLaunched: (runId: string) => void
  onRefreshRuns: () => void
  onLogout: (reason?: string) => void
  onCiWatchChanged?: () => void
}

export type LaunchPhase = 'idle' | 'submitting' | 'waiting'

/** Pestañas de «Lanzar trabajo» (historia 9.1): «Mis repos» por defecto; «Pegar enlace» sigue disponible. */
export type LaunchTab = 'repos' | 'link'

export interface ExecuteLaunchWorkParams {
  token: string
  url: string
  signal: AbortSignal
  generateId?: () => string
  pollIntervalMs?: number
  timeoutMs?: number
  onPhaseChange?: (phase: LaunchPhase) => void
  onInfo: (message: string | null) => void
  onError: (message: string | null) => void
  onRunLaunched: (runId: string) => void
  onRefreshRuns: () => void
  onLogout: (reason?: string) => void
}

function isAbortError(err: unknown): boolean {
  return err instanceof Error && err.name === 'AbortError'
}

const ACCEPTED_PENDING_MESSAGE =
  'El Evento ya fue registrado y aparecerá en la lista en cuanto el Dispatcher lo tome.'

export async function executeLaunchWork({
  token,
  url,
  signal,
  generateId = generateRequestId,
  pollIntervalMs,
  timeoutMs,
  onPhaseChange,
  onInfo,
  onError,
  onRunLaunched,
  onRefreshRuns,
  onLogout,
}: ExecuteLaunchWorkParams): Promise<void> {
  const trimmedUrl = url.trim()
  if (!trimmedUrl || signal.aborted) {
    return
  }

  const requestId = generateId()
  onPhaseChange?.('submitting')
  onError(null)
  onInfo(null)

  let response
  try {
    response = await submitManualEvent(token, trimmedUrl, requestId, signal)
  } catch (err) {
    if (signal.aborted || isAbortError(err)) {
      return
    }
    onPhaseChange?.('idle')
    onInfo(null)
    if (err instanceof UnauthorizedError) {
      onLogout(err.message)
      return
    }
    onError(err instanceof Error ? err.message : 'No se pudo lanzar el trabajo.')
    return
  }

  if (signal.aborted) {
    return
  }

  if (response.status === 'Ignored') {
    onPhaseChange?.('idle')
    onError(`Evento ignorado: ${response.reason ?? 'sin motivo especificado'}`)
    return
  }

  if (response.status !== 'Accepted') {
    onPhaseChange?.('idle')
    onError(`Respuesta inesperada del servidor (estado: ${response.status}).`)
    return
  }

  onPhaseChange?.('waiting')
  onInfo('Evento aceptado. Esperando a que arranque la Ejecución…')

  try {
    const waitResult = await waitForEventRun(token, response.eventId, {
      pollIntervalMs,
      timeoutMs,
      signal,
    })
    if (signal.aborted) {
      return
    }

    if (waitResult.kind === 'run') {
      onPhaseChange?.('idle')
      onRunLaunched(waitResult.runId)
      return
    }

    if (waitResult.kind === 'ignored') {
      onPhaseChange?.('idle')
      onInfo(null)
      onError(`Evento ignorado: ${waitResult.reason ?? 'sin motivo especificado'}`)
      return
    }

    onPhaseChange?.('idle')
    onInfo(ACCEPTED_PENDING_MESSAGE)
    onRefreshRuns()
  } catch (err) {
    if (signal.aborted || isAbortError(err)) {
      return
    }
    onPhaseChange?.('idle')
    if (err instanceof UnauthorizedError) {
      onInfo(null)
      onLogout(err.message)
      return
    }
    // El Evento ya fue registrado por el servidor: conservar el aviso y evitar fomentar reenvíos duplicados.
    onInfo(ACCEPTED_PENDING_MESSAGE)
    onError(err instanceof Error ? err.message : 'No se pudo comprobar el estado del Evento.')
    onRefreshRuns()
  }
}

export function LaunchWorkModal({
  open,
  token,
  initialTab = 'link',
  onClose,
  onRunLaunched,
  onRefreshRuns,
  onLogout,
  onCiWatchChanged,
}: LaunchWorkModalProps) {
  const [tab, setTab] = useState<LaunchTab>(initialTab)
  const [url, setUrl] = useState('')
  const [fieldError, setFieldError] = useState<string | null>(null)
  const [phase, setPhase] = useState<LaunchPhase>('idle')
  const [error, setError] = useState<string | null>(null)
  const [info, setInfo] = useState<string | null>(null)
  const abortRef = useRef<AbortController | null>(null)
  const urlInputRef = useRef<HTMLInputElement | null>(null)

  useModalFocus(open, tab === 'link' ? urlInputRef : undefined)

  const cancelPending = useCallback(() => {
    abortRef.current?.abort()
    abortRef.current = null
  }, [])

  const handleClose = useCallback(() => {
    if (phase === 'submitting') {
      return
    }
    const wasWaiting = phase === 'waiting'
    cancelPending()
    setPhase('idle')
    if (wasWaiting) {
      onRefreshRuns()
    }
    onClose()
  }, [phase, cancelPending, onRefreshRuns, onClose])

  useEffect(() => {
    if (!open) {
      cancelPending()
      setTab(initialTab)
      setUrl('')
      setFieldError(null)
      setPhase('idle')
      setError(null)
      setInfo(null)
      return
    }

    return () => {
      cancelPending()
    }
  }, [open, cancelPending, initialTab])

  const handleNoCredentials = useCallback(() => setTab('link'), [])

  useEffect(() => {
    if (!open) {
      return
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        handleClose()
      }
    }

    window.addEventListener('keydown', onKeyDown)
    return () => {
      window.removeEventListener('keydown', onKeyDown)
    }
  }, [open, handleClose])

  if (!open) {
    return null
  }

  const busy = phase !== 'idle'
  const submitting = phase === 'submitting'
  const trimmedUrl = url.trim()

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault()
    const validationError = validateIssueUrl(url)
    if (validationError) {
      setFieldError(validationError)
      return
    }
    setFieldError(null)
    await launch(trimmedUrl)
  }

  const launch = async (issueUrl: string) => {
    if (!issueUrl || busy || abortRef.current !== null) {
      return
    }

    const controller = new AbortController()
    abortRef.current = controller

    try {
      await executeLaunchWork({
        token,
        url: issueUrl,
        signal: controller.signal,
        onPhaseChange: setPhase,
        onInfo: setInfo,
        onError: setError,
        onRunLaunched: (runId) => {
          abortRef.current = null
          onRunLaunched(runId)
        },
        onRefreshRuns,
        onLogout,
      })
    } finally {
      if (abortRef.current === controller) {
        abortRef.current = null
      }
    }
  }

  return (
    <div
      className="modal-backdrop"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) {
          handleClose()
        }
      }}
    >
      <div
        className="modal-card"
        role="dialog"
        aria-modal="true"
        aria-labelledby="launch-work-title"
      >
        <div className="modal-header">
          <h2 id="launch-work-title">Lanzar trabajo</h2>
          <button
            type="button"
            className="btn btn-sm"
            onClick={handleClose}
            disabled={submitting}
            aria-label="Cerrar"
          >
            Cerrar
          </button>
        </div>

        <div className="view-tabs" role="tablist" aria-label="Cómo elegir la issue">
          <button
            type="button"
            role="tab"
            aria-selected={tab === 'repos'}
            className={tab === 'repos' ? 'view-tab active' : 'view-tab'}
            onClick={() => setTab('repos')}
            disabled={busy}
          >
            Mis repos
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={tab === 'link'}
            className={tab === 'link' ? 'view-tab active' : 'view-tab'}
            onClick={() => setTab('link')}
            disabled={busy}
          >
            Pegar enlace
          </button>
        </div>

        {tab === 'repos' ? (
          <div className="modal-form">
            <p className="modal-description">
              Elige un repo y una issue, o activa «Vigilar CI» para vigilar su rama principal.
            </p>
            <RepoIssuePicker
              token={token}
              disabled={busy}
              onFix={(issueUrl) => void launch(issueUrl)}
              onLogout={onLogout}
              onNoCredentials={handleNoCredentials}
              onWatchChanged={() => onCiWatchChanged?.()}
            />
            {error ? (
              <div className="error-banner" role="alert">
                {error}
              </div>
            ) : null}
            {info ? (
              <div className="info-banner" role="status">
                {info}
              </div>
            ) : null}
            <div className="modal-actions">
              <button type="button" className="btn" onClick={handleClose} disabled={submitting}>
                Cancelar
              </button>
            </div>
          </div>
        ) : null}

        {tab === 'link' ? (
        <>
        <p className="modal-description">
          Pega la URL de una issue de GitHub.
        </p>

        <form className="modal-form" onSubmit={(e) => void handleSubmit(e)} noValidate>
          <TextInput
            inputRef={urlInputRef}
            id="launch-work-url"
            label="URL de la issue"
            required
            monospace
            type="text"
            autoComplete="off"
            spellCheck={false}
            placeholder="https://github.com/owner/repo/issues/123"
            value={url}
            error={fieldError}
            onValueChange={(value) => {
              setUrl(value)
              if (fieldError) {
                setFieldError(validateIssueUrl(value))
              }
            }}
            onBlur={() => {
              if (url.trim()) {
                setFieldError(validateIssueUrl(url))
              }
            }}
            disabled={busy}
          />

          {error ? (
            <div className="error-banner" role="alert">
              {error}
            </div>
          ) : null}

          {info ? (
            <div className="info-banner" role="status">
              {info}
            </div>
          ) : null}

          <div className="modal-actions">
            <button
              type="button"
              className="btn"
              onClick={handleClose}
              disabled={submitting}
            >
              Cancelar
            </button>
            <button
              type="submit"
              className="btn btn-primary"
              disabled={busy || trimmedUrl.length === 0}
              aria-busy={busy || undefined}
            >
              {busy ? <Icon name="spinner" /> : null}
              {phase === 'submitting'
                ? 'Enviando…'
                : phase === 'waiting'
                  ? 'Esperando Ejecución…'
                  : 'Lanzar'}
            </button>
          </div>
        </form>
        </>
        ) : null}
      </div>
    </div>
  )
}
