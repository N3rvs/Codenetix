import { useEffect, useState } from 'react'
import { fetchRuns, isSafeHttpUrl, saveStoredToken, UnauthorizedError } from '../api/client'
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
  setupAvailable?: boolean
  redirectUriMismatch?: boolean
  expectedRedirectUri?: string | null
  appSettingsUrl?: string | null
  diagnosticReasons?: readonly string[]
  onConfirmRedirectUri?: () => Promise<void> | void
  onAuthenticated: (token: string, initialRuns: RunSummary[]) => void
}

export function LoginScreen({
  notice,
  githubConnected,
  setupAvailable = false,
  redirectUriMismatch = false,
  expectedRedirectUri = null,
  appSettingsUrl = null,
  diagnosticReasons,
  onConfirmRedirectUri,
  onAuthenticated,
}: LoginScreenProps) {
  const [input, setInput] = useState('')
  const [fieldError, setFieldError] = useState<string | null>(null)
  const [submitting, setSubmitting] = useState(false)
  const [confirmingUri, setConfirmingUri] = useState(false)
  const [copiedUri, setCopiedUri] = useState(false)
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

  const handleCopyUri = async () => {
    if (!expectedRedirectUri) return
    try {
      await navigator.clipboard.writeText(expectedRedirectUri)
      setCopiedUri(true)
    } catch {
      setCopiedUri(false)
    }
  }

  const handleConfirmUri = async () => {
    if (!onConfirmRedirectUri || confirmingUri) return
    setConfirmingUri(true)
    try {
      await onConfirmRedirectUri()
    } finally {
      setConfirmingUri(false)
    }
  }

  const tokenForm = (
    <form className="token-form" onSubmit={handleSubmit} noValidate>
      <SecretInput
        id="admin-token-input"
        label="Token de emergencia"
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
        <summary>¿Dónde está?</summary>
        <p>
          Lo ves en la consola al arrancar o ejecutando <code>docker exec codenetix cat /data/admin.token</code>.
        </p>
      </details>
      <button type="submit" className="btn btn-primary" disabled={submitting} aria-busy={submitting || undefined}>
        {submitting ? <Icon name="spinner" /> : null}
        {submitting ? 'Comprobando…' : 'Entrar'}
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

        {diagnosticReasons && diagnosticReasons.length > 0 ? (
          <div className="login-diagnostic">
            <p className="login-note">Falta completar la configuración inicial para empezar.</p>
          </div>
        ) : null}

        {error ? (
          <div className="error-banner" role="alert">
            {error}
          </div>
        ) : null}

        {githubConnected && redirectUriMismatch ? (
          <div className="warning-banner redirect-mismatch-box" role="alert">
            <div>
              <strong>Falta un paso en GitHub</strong>
              <p className="login-note" style={{ marginTop: '0.35rem' }}>
                Añade esta <strong>Redirect URI</strong> en los ajustes de tu App de GitHub para poder entrar:
              </p>
              {expectedRedirectUri ? (
                <div className="callback-url-row">
                  <code className="callback-url-code">{expectedRedirectUri}</code>
                  <button type="button" className="btn btn-sm" onClick={() => void handleCopyUri()}>
                    {copiedUri ? 'Copiada' : 'Copiar'}
                  </button>
                </div>
              ) : null}
              <div className="modal-actions" style={{ justifyContent: 'flex-start', marginTop: '0.5rem' }}>
                {appSettingsUrl && isSafeHttpUrl(appSettingsUrl) ? (
                  <a href={appSettingsUrl} target="_blank" rel="noopener noreferrer" className="btn btn-sm">
                    Abrir ajustes en GitHub
                    <Icon name="arrowUpRight" />
                  </a>
                ) : null}
                {onConfirmRedirectUri ? (
                  <button
                    type="button"
                    className="btn btn-primary btn-sm"
                    disabled={confirmingUri}
                    onClick={() => void handleConfirmUri()}
                  >
                    {confirmingUri ? 'Comprobando…' : 'Ya lo he hecho'}
                  </button>
                ) : null}
              </div>
            </div>
          </div>
        ) : githubConnected ? (
          <a href="/api/auth/github/login" className="btn btn-github">
            <GitHubMark size={18} />
            Entrar con GitHub
          </a>
        ) : setupAvailable ? (
          <div className="info-banner" role="status">
            <span>
              <strong>Primera vez:</strong> abre el enlace <code>/setup?code=…</code> que aparece en la consola para
              configurarlo sin tokens.
            </span>
          </div>
        ) : (
          <p className="login-note">GitHub aún no está conectado: entra con el acceso de emergencia la primera vez.</p>
        )}

        <details className="fold login-token-fold">
          <summary>Acceso de emergencia</summary>
          {tokenForm}
        </details>
      </section>
    </main>
  )
}
