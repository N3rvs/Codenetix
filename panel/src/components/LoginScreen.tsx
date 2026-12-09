import { useEffect, useState } from 'react'
import { fetchRuns, saveStoredToken, UnauthorizedError } from '../api/client'
import type { RunSummary } from '../api/generated'
import { BrandMark } from './BrandMark'
import { SecretInput, validateAdminToken } from './FormFields'
import { Icon } from './StatusBadge'

/** Icono oficial Invertocat de GitHub (un solo color, hereda currentColor). */
export function GitHubMark({ size = 18 }: { size?: number }) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 16 16"
      fill="currentColor"
      aria-hidden="true"
      focusable="false"
    >
      <path d="M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82.72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27s1.36.09 2 .27c1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95.29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.01 8.01 0 0 0 16 8c0-4.42-3.58-8-8-8Z" />
    </svg>
  )
}

export interface LoginScreenProps {
  notice: string | null
  githubConnected: boolean
  diagnosticReasons?: readonly string[]
  onAuthenticated: (token: string, initialRuns: RunSummary[]) => void
}

export function LoginScreen({
  notice,
  githubConnected,
  diagnosticReasons,
  onAuthenticated,
}: LoginScreenProps) {
  const [input, setInput] = useState('')
  const [fieldError, setFieldError] = useState<string | null>(null)
  const [submitting, setSubmitting] = useState(false)
  const [error, setError] = useState<string | null>(notice)

  useEffect(() => {
    setError(notice)
  }, [notice])

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault()
    if (submitting) {
      return
    }
    const validationError = validateAdminToken(input)
    if (validationError) {
      setFieldError(validationError)
      return
    }
    const trimmed = input.trim()

    setSubmitting(true)
    setFieldError(null)
    setError(null)
    try {
      const runs = await fetchRuns(trimmed)
      saveStoredToken(trimmed)
      onAuthenticated(trimmed, runs)
    } catch (err) {
      if (err instanceof UnauthorizedError) {
        setError(err.message)
      } else {
        setError(err instanceof Error ? err.message : 'No se pudo validar el token.')
      }
    } finally {
      setSubmitting(false)
    }
  }

  const tokenForm = (
    <form className="token-form" onSubmit={handleSubmit} noValidate>
      <SecretInput
        id="admin-token-input"
        label="admin-token"
        required
        autoComplete="current-password"
        placeholder="cnx_..."
        value={input}
        error={fieldError}
        onValueChange={(value) => {
          setInput(value)
          if (fieldError) {
            setFieldError(validateAdminToken(value))
          }
        }}
        onBlur={() => setFieldError(validateAdminToken(input))}
        disabled={submitting}
      />
      <details className="fold">
        <summary>¿Dónde está el token?</summary>
        <p>
          En <code>/data/admin.token</code> o en <code>CODENETIX__Host__AccessToken</code>.
        </p>
      </details>
      <button type="submit" className="btn btn-primary" disabled={submitting} aria-busy={submitting || undefined}>
        {submitting ? <Icon name="spinner" /> : null}
        {submitting ? 'Comprobando…' : 'Entrar con token'}
      </button>
    </form>
  )

  return (
    <main className="status-screen">
      <section className="status-card login-card">
        <div className="login-hero">
          <div className="status-brand">
            <BrandMark size={40} />
            <span>CodeNetix</span>
          </div>
          <p className="login-tagline">Del aviso a la pull request, con control</p>
        </div>

        {diagnosticReasons ? (
          <div className="login-diagnostic">
            <p className="login-note">Está en marcha, pero falta completar la configuración:</p>
            <ul>
              {diagnosticReasons.map((reason) => (
                <li key={reason}>{reason}</li>
              ))}
            </ul>
          </div>
        ) : null}

        {error ? (
          <div className="error-banner" role="alert">
            {error}
          </div>
        ) : null}

        {githubConnected ? (
          <>
            <a href="/api/auth/github/login" className="btn btn-github">
              <GitHubMark size={18} />
              Entrar con GitHub
            </a>
            <details className="fold login-token-fold">
              <summary>Entrar con token</summary>
              {tokenForm}
            </details>
          </>
        ) : (
          <>
            <p className="login-note">
              GitHub aún no está conectado: entra con el token la primera vez.
            </p>
            {tokenForm}
          </>
        )}
      </section>
    </main>
  )
}
