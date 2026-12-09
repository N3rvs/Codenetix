import type { ReactNode } from 'react'
import type { RunState } from '../api/generated'

/** Iconos propios (SVG en línea, 16×16, heredan el color del texto). Son decorativos: el significado va en la palabra. */
export type IconName =
  | 'check'
  | 'x'
  | 'spinner'
  | 'ban'
  | 'clock'
  | 'alert'
  | 'info'
  | 'trash'
  | 'more'
  | 'arrow'
  | 'arrowUpRight'
  | 'refresh'
  | 'plus'
  | 'sun'
  | 'moon'
  | 'eye'
  | 'eyeOff'

const PATHS: Record<Exclude<IconName, 'spinner'>, ReactNode> = {
  check: <path d="M3.5 8.5l3 3 6-7" />,
  x: <path d="M4 4l8 8M12 4l-8 8" />,
  ban: (
    <>
      <circle cx="8" cy="8" r="5.5" />
      <path d="M4.1 11.9l7.8-7.8" />
    </>
  ),
  clock: (
    <>
      <circle cx="8" cy="8" r="5.5" />
      <path d="M8 5v3.2l2 1.3" />
    </>
  ),
  alert: (
    <>
      <path d="M8 2.5l6 10.5H2L8 2.5z" />
      <path d="M8 6.8v2.8M8 11.4v.1" />
    </>
  ),
  info: (
    <>
      <circle cx="8" cy="8" r="5.5" />
      <path d="M8 7.4v3.4M8 5.2v.1" />
    </>
  ),
  trash: <path d="M3 4.5h10M6.5 4.5V3h3v1.5M4.5 4.5l.6 8h5.8l.6-8M6.8 7v3.5M9.2 7v3.5" />,
  more: (
    <>
      <circle cx="3.5" cy="8" r="0.9" fill="currentColor" />
      <circle cx="8" cy="8" r="0.9" fill="currentColor" />
      <circle cx="12.5" cy="8" r="0.9" fill="currentColor" />
    </>
  ),
  arrow: <path d="M3 8h9M8.5 4.5L12 8l-3.5 3.5" />,
  arrowUpRight: <path d="M4.5 11.5L11.5 4.5M6 4.5h5.5V10" />,
  refresh: <path d="M13 8a5 5 0 10-1.6 3.7M13 3.5V8H8.5" />,
  plus: <path d="M8 3.5v9M3.5 8h9" />,
  sun: (
    <>
      <circle cx="8" cy="8" r="3" />
      <path d="M8 1.8v1.4M8 12.8v1.4M1.8 8h1.4M12.8 8h1.4M3.6 3.6l1 1M11.4 11.4l1 1M12.4 3.6l-1 1M4.6 11.4l-1 1" />
    </>
  ),
  moon: <path d="M12.8 9.9A5.2 5.2 0 016.1 3.2a5.5 5.5 0 106.7 6.7z" />,
  eye: (
    <>
      <path d="M1.8 8s2.3-4.2 6.2-4.2S14.2 8 14.2 8s-2.3 4.2-6.2 4.2S1.8 8 1.8 8z" />
      <circle cx="8" cy="8" r="1.8" />
    </>
  ),
  eyeOff: (
    <>
      <path d="M2.2 2.2l11.6 11.6" />
      <path d="M6.6 4a6.4 6.4 0 011.4-.2c3.9 0 6.2 4.2 6.2 4.2a10.4 10.4 0 01-2.1 2.6M4.2 5.4A10.4 10.4 0 001.8 8s2.3 4.2 6.2 4.2c1 0 1.9-.2 2.7-.6" />
    </>
  ),
}

export function Icon({ name, size = 14 }: { name: IconName; size?: number }) {
  if (name === 'spinner') {
    return (
      <svg
        className="icon icon-spin"
        width={size}
        height={size}
        viewBox="0 0 16 16"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.8"
        strokeLinecap="round"
        aria-hidden="true"
        focusable="false"
      >
        <path d="M8 2.5a5.5 5.5 0 105.5 5.5" />
      </svg>
    )
  }
  return (
    <svg
      className="icon"
      width={size}
      height={size}
      viewBox="0 0 16 16"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.6"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      {PATHS[name]}
    </svg>
  )
}

export type Tone = 'success' | 'danger' | 'warning' | 'info' | 'neutral'

const TONE_ICON: Record<Tone, IconName> = {
  success: 'check',
  danger: 'x',
  warning: 'alert',
  info: 'spinner',
  neutral: 'clock',
}

/** Estado en una sola pieza: color + icono + una palabra. */
export function StatusBadge({
  tone,
  label,
  icon,
  title,
}: {
  tone: Tone
  label: string
  icon?: IconName
  title?: string
}) {
  return (
    <span className={`status status--${tone}`} title={title}>
      <Icon name={icon ?? TONE_ICON[tone]} size={12} />
      {label}
    </span>
  )
}

export interface RunStatusView {
  tone: Tone
  icon: IconName
  /** La palabra que se ve en el Panel. */
  label: string
}

/** Una Ejecución se resume en cuatro palabras: En curso, PR abierta, Falló y Cancelada. */
export function runStatusView(state: RunState): RunStatusView {
  switch (state) {
    case 'PullRequestCreated':
      return { tone: 'success', icon: 'check', label: 'PR abierta' }
    case 'Failed':
      return { tone: 'danger', icon: 'x', label: 'Falló' }
    case 'Cancelled':
      return { tone: 'warning', icon: 'ban', label: 'Cancelada' }
    default:
      return { tone: 'info', icon: 'spinner', label: 'En curso' }
  }
}

/** Solo se pueden borrar las Ejecuciones terminadas. */
export function isRunFinished(state: RunState): boolean {
  return state === 'PullRequestCreated' || state === 'Failed' || state === 'Cancelled'
}

export function RunStatusBadge({ state, stage }: { state: RunState; stage?: string }) {
  const view = runStatusView(state)
  return <StatusBadge tone={view.tone} icon={view.icon} label={view.label} title={stage} />
}

/** Indicador de carga con texto para lectores de pantalla. */
export function Loading({ label = 'Cargando…', inline = false }: { label?: string; inline?: boolean }) {
  return (
    <div className={`loading${inline ? ' loading--inline' : ''}`} role="status">
      <Icon name="spinner" size={16} />
      <span>{label}</span>
    </div>
  )
}

/** Estado vacío con una acción clara. */
export function EmptyState({
  title,
  hint,
  action,
  children,
}: {
  title: string
  hint?: string
  action?: ReactNode
  children?: ReactNode
}) {
  return (
    <div className="empty-state" role="status">
      <p className="empty-state-title">{title}</p>
      {hint ? <p className="empty-state-hint">{hint}</p> : null}
      {action ? <div className="empty-state-action">{action}</div> : null}
      {children}
    </div>
  )
}
