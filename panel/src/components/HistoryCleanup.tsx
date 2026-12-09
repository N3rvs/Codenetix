import { useCallback, useEffect, useRef, useState } from 'react'
import { cleanHistory, UnauthorizedError, type CleanupScope, type HistoryKind } from '../api/client'
import { Icon, Loading } from './StatusBadge'

/** Se repite en toda confirmación: borrar historial nunca toca GitHub. */
export const GITHUB_UNTOUCHED_NOTE =
  'Solo se borra el historial de CodeNetix. GitHub no se toca: las PRs y ramas siguen ahí.'

export const NOTHING_TO_CLEAN_MESSAGE = 'No hay nada que borrar con ese criterio.'

/** Qué se limpia, con los textos que cambian de una lista a otra. */
export interface CleanupNoun {
  kind: HistoryKind
  /** «Ejecución», «Evento ignorado»… */
  singular: string
  /** «Ejecuciones», «Eventos ignorados»… */
  plural: string
  /** Texto de la opción «todo»: «Todo lo terminado», «Todos»… */
  allLabel: string
}

export const RUNS_NOUN: CleanupNoun = {
  kind: 'runs',
  singular: 'Ejecución',
  plural: 'Ejecuciones',
  allLabel: 'Todo lo terminado',
}

export const IGNORED_EVENTS_NOUN: CleanupNoun = {
  kind: 'ignoredEvents',
  singular: 'Evento ignorado',
  plural: 'Eventos ignorados',
  allLabel: 'Todos los ignorados',
}

export const CI_FAILURES_NOUN: CleanupNoun = {
  kind: 'ciFailures',
  singular: 'fallo de CI',
  plural: 'fallos de CI',
  allLabel: 'Todos los fallos',
}

export const CLEANUP_OPTIONS: ReadonlyArray<{ scope: CleanupScope; label: (noun: CleanupNoun) => string }> = [
  { scope: 7, label: () => 'Más de 7 días' },
  { scope: 30, label: () => 'Más de 30 días' },
  { scope: 'all', label: (noun) => noun.allLabel },
]

/** «Se borrarán 3 Ejecuciones terminadas con más de 7 días.» */
export function buildCleanupQuestion(count: number, scope: CleanupScope, noun: CleanupNoun): string {
  if (count === 0) return NOTHING_TO_CLEAN_MESSAGE
  const what = count === 1 ? `1 ${noun.singular}` : `${count} ${noun.plural}`
  const finished = noun.kind === 'runs' ? (count === 1 ? ' terminada' : ' terminadas') : ''
  const age = scope === 'all' ? '' : ` con más de ${scope} días`
  const verb = count === 1 ? 'Se borrará' : 'Se borrarán'
  return `${verb} ${what}${finished}${age}.`
}

/** «Borradas 3 Ejecuciones.» */
export function buildCleanupDone(count: number, noun: CleanupNoun): string {
  if (count === 0) return NOTHING_TO_CLEAN_MESSAGE
  if (count === 1) return `Borrado: 1 ${noun.singular}.`
  return `Borrados: ${count} ${noun.plural}.`
}

export type CleanupStep =
  | { kind: 'closed' }
  | { kind: 'choose' }
  | { kind: 'counting'; scope: CleanupScope }
  | { kind: 'confirm'; scope: CleanupScope; count: number }
  | { kind: 'working'; scope: CleanupScope; count: number }
  | { kind: 'done'; message: string }
  | { kind: 'error'; message: string }

/** Parte visual de la limpieza (sin estado propio, para poder probarla): lista de criterios y confirmación. */
export function CleanupPanel({
  noun,
  step,
  onChoose,
  onConfirm,
  onClose,
}: {
  noun: CleanupNoun
  step: CleanupStep
  onChoose: (scope: CleanupScope) => void
  onConfirm: () => void
  onClose: () => void
}) {
  if (step.kind === 'closed') return null

  return (
    <div className="cleanup-panel" role="group" aria-label={`Limpiar ${noun.plural}`}>
      {step.kind === 'choose' || step.kind === 'counting' ? (
        <>
          <p className="cleanup-title">¿Qué quieres borrar?</p>
          <div className="cleanup-options">
            {CLEANUP_OPTIONS.map((option) => (
              <button
                key={String(option.scope)}
                type="button"
                className="btn btn-sm"
                disabled={step.kind === 'counting'}
                onClick={() => onChoose(option.scope)}
              >
                {option.label(noun)}
              </button>
            ))}
          </div>
          {step.kind === 'counting' ? <Loading label="Contando…" inline /> : null}
          <p className="cleanup-note">{GITHUB_UNTOUCHED_NOTE}</p>
          <div className="cleanup-actions">
            <button type="button" className="btn btn-sm" onClick={onClose}>
              Cerrar
            </button>
          </div>
        </>
      ) : null}

      {step.kind === 'confirm' || step.kind === 'working' ? (
        <>
          <p className="cleanup-title" role="status">
            {buildCleanupQuestion(step.count, step.scope, noun)}
          </p>
          {step.count > 0 ? <p className="cleanup-note">{GITHUB_UNTOUCHED_NOTE}</p> : null}
          <div className="cleanup-actions">
            {step.count > 0 ? (
              <button
                type="button"
                className="btn btn-danger btn-sm"
                disabled={step.kind === 'working'}
                onClick={onConfirm}
              >
                {step.kind === 'working' ? 'Borrando…' : `Borrar ${step.count}`}
              </button>
            ) : null}
            <button type="button" className="btn btn-sm" disabled={step.kind === 'working'} onClick={onClose}>
              {step.count > 0 ? 'Cancelar' : 'Cerrar'}
            </button>
          </div>
        </>
      ) : null}

      {step.kind === 'done' ? (
        <>
          <p className="cleanup-title" role="status">
            {step.message}
          </p>
          <div className="cleanup-actions">
            <button type="button" className="btn btn-sm" onClick={onClose}>
              Cerrar
            </button>
          </div>
        </>
      ) : null}

      {step.kind === 'error' ? (
        <>
          <div className="error-banner" role="alert">
            {step.message}
          </div>
          <div className="cleanup-actions">
            <button type="button" className="btn btn-sm" onClick={onClose}>
              Cerrar
            </button>
          </div>
        </>
      ) : null}
    </div>
  )
}

/**
 * Botón «Limpiar historial…»: elige el criterio, cuenta cuántos se borrarán (sin borrar nada), pide confirmación y borra.
 * Nunca borra sin que la confirmación haya dicho cuántos.
 */
export function CleanupButton({
  token,
  noun,
  label = 'Limpiar historial…',
  onCleaned,
  onLogout,
}: {
  token: string
  noun: CleanupNoun
  label?: string
  onCleaned: () => void
  onLogout: (reason?: string) => void
}) {
  const [step, setStep] = useState<CleanupStep>({ kind: 'closed' })
  const abortRef = useRef<AbortController | null>(null)

  useEffect(() => () => abortRef.current?.abort(), [])

  const close = useCallback(() => {
    abortRef.current?.abort()
    setStep({ kind: 'closed' })
  }, [])

  useEffect(() => {
    if (step.kind === 'closed') {
      return
    }
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        close()
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [step.kind, close])

  const handleFailure = useCallback(
    (err: unknown) => {
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      if (err instanceof Error && err.name === 'AbortError') return
      setStep({ kind: 'error', message: err instanceof Error ? err.message : 'No se pudo completar la limpieza.' })
    },
    [onLogout],
  )

  const choose = useCallback(
    (scope: CleanupScope) => {
      abortRef.current?.abort()
      const controller = new AbortController()
      abortRef.current = controller
      setStep({ kind: 'counting', scope })
      cleanHistory(token, noun.kind, scope, true, controller.signal)
        .then((count) => {
          if (!controller.signal.aborted) setStep({ kind: 'confirm', scope, count })
        })
        .catch(handleFailure)
    },
    [token, noun.kind, handleFailure],
  )

  const confirm = useCallback(() => {
    if (step.kind !== 'confirm') return
    const { scope, count } = step
    const controller = new AbortController()
    abortRef.current = controller
    setStep({ kind: 'working', scope, count })
    cleanHistory(token, noun.kind, scope, false, controller.signal)
      .then((deleted) => {
        if (controller.signal.aborted) return
        setStep({ kind: 'done', message: buildCleanupDone(deleted, noun) })
        onCleaned()
      })
      .catch(handleFailure)
  }, [step, token, noun, onCleaned, handleFailure])

  return (
    <div className="cleanup">
      <button
        type="button"
        className="btn btn-sm"
        aria-expanded={step.kind !== 'closed'}
        onClick={() => (step.kind === 'closed' ? setStep({ kind: 'choose' }) : close())}
      >
        {label}
      </button>
      <CleanupPanel noun={noun} step={step} onChoose={choose} onConfirm={confirm} onClose={close} />
    </div>
  )
}

/** Texto del botón de borrar de una fila cuando pide confirmar. */
export function buildDeleteQuestion(what: string): string {
  return `¿Borrar ${what}? ${GITHUB_UNTOUCHED_NOTE}`
}

/**
 * Botón de borrar de una fila: un primer clic pide confirmar («¿Borrar …?») y el segundo borra.
 * `disabledReason` lo desactiva explicando por qué (p. ej. la Ejecución sigue en marcha).
 */
export function DeleteItemButton({
  what,
  disabledReason,
  onDelete,
}: {
  /** «la Ejecución #ab12cd34», «este Evento»… */
  what: string
  disabledReason?: string
  onDelete: () => Promise<void>
}) {
  const [step, setStep] = useState<'idle' | 'confirm' | 'deleting'>('idle')
  const [error, setError] = useState<string | null>(null)
  const mounted = useRef(true)

  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])

  const run = useCallback(async () => {
    setStep('deleting')
    setError(null)
    try {
      await onDelete()
      if (mounted.current) setStep('idle')
    } catch (err) {
      if (!mounted.current) return
      setError(err instanceof Error ? err.message : 'No se pudo borrar.')
      setStep('idle')
    }
  }, [onDelete])

  if (step === 'idle') {
    return (
      <span className="delete-item">
        <button
          type="button"
          className="btn btn-ghost btn-icon btn-delete"
          aria-label={`Borrar ${what}`}
          title={disabledReason ?? `Borrar ${what}`}
          disabled={disabledReason !== undefined}
          onClick={() => setStep('confirm')}
        >
          <Icon name="trash" />
        </button>
        {error ? (
          <span className="delete-item-error" role="alert">
            {error}
          </span>
        ) : null}
      </span>
    )
  }

  return (
    <span className="delete-item delete-item-confirm" role="group" aria-label={`Confirmar borrado de ${what}`}>
      <span className="delete-item-question">{buildDeleteQuestion(what)}</span>
      <button type="button" className="btn btn-danger btn-sm" disabled={step === 'deleting'} onClick={() => void run()}>
        {step === 'deleting' ? 'Borrando…' : 'Sí, borrar'}
      </button>
      <button type="button" className="btn btn-sm" disabled={step === 'deleting'} onClick={() => setStep('idle')}>
        No
      </button>
    </span>
  )
}
