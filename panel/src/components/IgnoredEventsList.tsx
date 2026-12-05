import { useCallback } from 'react'
import { deleteHistoryItem, UnauthorizedError } from '../api/client'
import type { IgnoredEventSummary } from '../api/generated'
import { formatDateTime } from '../history/runMetrics'
import { CleanupButton, DeleteItemButton, IGNORED_EVENTS_NOUN } from './HistoryCleanup'

export const SOURCE_LABELS: Record<string, string> = {
  Manual: 'Manual',
  GitHub: 'GitHub',
  GitHubAction: 'GitHub Action',
  GitHubActions: 'CI',
  Sentry: 'Sentry',
}

export interface IgnoredEventsListProps {
  events: readonly IgnoredEventSummary[]
  loading: boolean
  error: string | null
  /** Con `token`, cada Evento se puede borrar y aparece «Limpiar historial…». */
  token?: string
  /** Se llama tras borrar (uno o varios) para recargar la lista. */
  onChanged?: () => void
  onLogout?: (reason?: string) => void
}

/**
 * Eventos que no generaron Ejecución, con su motivo (FR-8): proyecto de Sentry sin Repositorio objetivo,
 * disparo no autorizado, objeto ocupado… El texto se muestra siempre como texto plano.
 */
export function IgnoredEventsList({ events, loading, error, token, onChanged, onLogout }: IgnoredEventsListProps) {
  const handleDelete = useCallback(
    async (eventId: string) => {
      if (!token) return
      try {
        await deleteHistoryItem(token, 'ignoredEvents', eventId)
      } catch (err) {
        if (err instanceof UnauthorizedError) {
          onLogout?.(err.message)
          return
        }
        throw err
      }
      onChanged?.()
    },
    [token, onChanged, onLogout],
  )

  return (
    <details className="ignored-events">
      <summary className="ignored-events-summary">Eventos ignorados ({events.length})</summary>
      {token ? (
        <div className="history-cleanup-row">
          <CleanupButton
            token={token}
            noun={IGNORED_EVENTS_NOUN}
            onCleaned={() => onChanged?.()}
            onLogout={(reason) => onLogout?.(reason)}
          />
        </div>
      ) : null}
      {error ? (
        <div className="error-banner ignored-events-error" role="alert">
          {error}
        </div>
      ) : null}
      {events.length === 0 ? (
        <p className="run-meta history-list-empty">
          {loading ? 'Cargando Eventos ignorados…' : 'No hay Eventos ignorados recientes.'}
        </p>
      ) : (
        <ul className="ignored-events-list">
          {events.map((event) => (
            <li key={event.eventId} className="ignored-event-item">
              <div className="run-item-top">
                <span className="pill">{SOURCE_LABELS[event.source] ?? event.source}</span>
                <span className="run-meta">{formatDateTime(event.receivedAt)}</span>
              </div>
              <div className="run-object-key" title={event.objectKey}>
                {event.objectKey}
              </div>
              <div className="ignored-event-reason">{event.reason ?? 'Sin motivo registrado.'}</div>
              {token ? (
                <DeleteItemButton what="este Evento ignorado" onDelete={() => handleDelete(event.eventId)} />
              ) : null}
            </li>
          ))}
        </ul>
      )}
    </details>
  )
}
