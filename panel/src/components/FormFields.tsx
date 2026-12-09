import {
  useEffect,
  useRef,
  useState,
  type InputHTMLAttributes,
  type ReactNode,
  type Ref,
  type RefObject,
} from 'react'
import { Icon } from './StatusBadge'

/** Validación de URL de issue de GitHub (`https://github.com/owner/repo/issues/123`). */
export function validateIssueUrl(value: string): string | null {
  const trimmed = value.trim()
  if (!trimmed) {
    return 'Escribe la URL de una issue de GitHub.'
  }
  if (!/^https?:\/\/[^/\s]+\/[^/\s]+\/[^/\s]+\/issues\/\d+(?:[/?#].*)?$/i.test(trimmed)) {
    return 'Usa el formato https://github.com/owner/repo/issues/123.'
  }
  return null
}

/** Validación de nombre de organización o usuario en GitHub (opcional). */
export function validateGitHubOrganization(value: string): string | null {
  const trimmed = value.trim()
  if (!trimmed) {
    return null
  }
  if (!/^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,37}[a-zA-Z0-9])?$/.test(trimmed)) {
    return 'Usa solo letras, números y guiones (hasta 39 caracteres, sin espacios).'
  }
  return null
}

/** Validación básica del token de acceso al Panel. */
export function validateAdminToken(value: string): string | null {
  const trimmed = value.trim()
  if (!trimmed) {
    return 'Introduce el admin-token para acceder al Panel.'
  }
  if (/\s/.test(trimmed)) {
    return 'El token no puede contener espacios.'
  }
  return null
}

/** Validación de formato para claves de API o tokens pegados (opcionales individualmente). */
export function validateSecretDraft(value: string): string | null {
  const trimmed = value.trim()
  if (!trimmed) {
    return null
  }
  if (/\s/.test(trimmed)) {
    return 'La clave no puede contener espacios ni saltos de línea.'
  }
  return null
}

/**
 * Lleva el foco al primer campo al abrir un diálogo y lo devuelve al elemento de origen al cerrarlo.
 */
export function useModalFocus(open: boolean, initialFocusRef?: RefObject<HTMLElement | null>) {
  const previousFocusRef = useRef<HTMLElement | null>(null)

  useEffect(() => {
    if (!open || typeof document === 'undefined') {
      return
    }
    previousFocusRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null
    const raf = window.requestAnimationFrame(() => {
      initialFocusRef?.current?.focus()
    })
    return () => {
      window.cancelAnimationFrame(raf)
      const prev = previousFocusRef.current
      if (prev && prev.isConnected) {
        prev.focus()
      }
      previousFocusRef.current = null
    }
  }, [open, initialFocusRef])
}

export interface FieldProps {
  id: string
  label: string
  required?: boolean
  srOnlyLabel?: boolean
  hint?: ReactNode
  error?: string | null
  headerExtra?: ReactNode
  children: (describedBy: string | undefined) => ReactNode
}

export function Field({
  id,
  label,
  required = false,
  srOnlyLabel = false,
  hint,
  error,
  headerExtra,
  children,
}: FieldProps) {
  const hintId = hint ? `${id}-hint` : undefined
  const errorId = error ? `${id}-error` : undefined
  const describedBy = [errorId, hintId].filter(Boolean).join(' ') || undefined

  return (
    <div className={`form-field${error ? ' has-error' : ''}`}>
      <div className={srOnlyLabel ? 'sr-only' : 'form-field-head'}>
        <label htmlFor={id} className="form-label">
          {label}
          {required ? (
            <>
              {' '}
              <span className="field-required" aria-hidden="true">
                *
              </span>
              <span className="sr-only"> (obligatorio)</span>
            </>
          ) : null}
        </label>
        {headerExtra}
      </div>
      {children(describedBy)}
      {hint ? (
        <div id={hintId} className="form-hint">
          {hint}
        </div>
      ) : null}
      {error ? (
        <div id={errorId} className="field-error" role="alert">
          <Icon name="alert" size={13} />
          <span>{error}</span>
        </div>
      ) : null}
    </div>
  )
}

export interface TextInputProps extends Omit<InputHTMLAttributes<HTMLInputElement>, 'id'> {
  id: string
  label: string
  required?: boolean
  srOnlyLabel?: boolean
  hint?: ReactNode
  error?: string | null
  headerExtra?: ReactNode
  monospace?: boolean
  trimOnBlur?: boolean
  onValueChange?: (value: string) => void
  inputRef?: Ref<HTMLInputElement>
}

export function TextInput({
  id,
  label,
  required = false,
  srOnlyLabel = false,
  hint,
  error,
  headerExtra,
  monospace = false,
  trimOnBlur = true,
  className,
  onChange,
  onBlur,
  onValueChange,
  inputRef,
  'aria-describedby': extraDescribedBy,
  ...rest
}: TextInputProps) {
  return (
    <Field
      id={id}
      label={label}
      required={required}
      srOnlyLabel={srOnlyLabel}
      hint={hint}
      error={error}
      headerExtra={headerExtra}
    >
      {(describedBy) => {
        const mergedDescribedBy = [describedBy, extraDescribedBy].filter(Boolean).join(' ') || undefined
        return (
          <input
            ref={inputRef}
            id={id}
            required={required}
            aria-required={required || undefined}
            aria-invalid={error ? true : undefined}
            aria-describedby={mergedDescribedBy}
            className={`form-input${monospace ? ' form-input-mono' : ''}${className ? ` ${className}` : ''}`}
            onChange={(e) => {
              onValueChange?.(e.target.value)
              onChange?.(e)
            }}
            onBlur={(e) => {
              if (trimOnBlur) {
                const trimmed = e.target.value.trim()
                if (trimmed !== e.target.value) {
                  onValueChange?.(trimmed)
                }
              }
              onBlur?.(e)
            }}
            {...rest}
          />
        )
      }}
    </Field>
  )
}

export interface SecretInputProps extends Omit<TextInputProps, 'type'> {
  /** Texto accesible del botón de mostrar/ocultar. */
  toggleLabel?: string
}

export function SecretInput({
  id,
  label,
  required = false,
  srOnlyLabel = false,
  hint,
  error,
  headerExtra,
  monospace = true,
  trimOnBlur = true,
  className,
  onChange,
  onBlur,
  onValueChange,
  inputRef,
  disabled,
  toggleLabel,
  'aria-describedby': extraDescribedBy,
  ...rest
}: SecretInputProps) {
  const [revealed, setRevealed] = useState(false)
  const buttonLabel = toggleLabel ?? (revealed ? `Ocultar ${label}` : `Mostrar ${label}`)

  return (
    <Field
      id={id}
      label={label}
      required={required}
      srOnlyLabel={srOnlyLabel}
      hint={hint}
      error={error}
      headerExtra={headerExtra}
    >
      {(describedBy) => {
        const mergedDescribedBy = [describedBy, extraDescribedBy].filter(Boolean).join(' ') || undefined
        return (
          <div className="secret-input-wrap">
            <input
              ref={inputRef}
              id={id}
              type={revealed ? 'text' : 'password'}
              required={required}
              aria-required={required || undefined}
              aria-invalid={error ? true : undefined}
              aria-describedby={mergedDescribedBy}
              disabled={disabled}
              className={`form-input${monospace ? ' form-input-mono' : ''}${className ? ` ${className}` : ''}`}
              onChange={(e) => {
                onValueChange?.(e.target.value)
                onChange?.(e)
              }}
              onBlur={(e) => {
                if (trimOnBlur) {
                  const trimmed = e.target.value.trim()
                  if (trimmed !== e.target.value) {
                    onValueChange?.(trimmed)
                  }
                }
                onBlur?.(e)
              }}
              {...rest}
            />
            <button
              type="button"
              className="btn btn-ghost btn-sm secret-toggle-btn"
              aria-pressed={revealed}
              aria-label={buttonLabel}
              disabled={disabled}
              onClick={() => setRevealed((v) => !v)}
            >
              <Icon name={revealed ? 'eyeOff' : 'eye'} size={15} />
            </button>
          </div>
        )
      }}
    </Field>
  )
}
