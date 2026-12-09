import { useCallback, useEffect, useRef, useState } from 'react'
import {
  createGitHubAppManifest,
  disconnectGitHubApp,
  fetchGitHubConnection,
  gitHubCallbackUrl,
  isSafeHttpUrl,
  recreateGitHubAppManifest,
  submitManifestForm,
  UnauthorizedError,
  type FormDocument,
} from '../api/client'
import type { GitHubConnectionResponse, GitHubInstallationResponse } from '../api/generated'
import { TextInput, validateGitHubOrganization } from './FormFields'
import { Icon, Loading, StatusBadge } from './StatusBadge'

export interface StartGitHubConnectParams {
  token: string
  organization: string
  origin: string
  signal?: AbortSignal
  doc?: FormDocument
}

/**
 * «Conectar con GitHub»: pide al Host el manifest de la app de esta instancia y envía el formulario a GitHub. A partir de
 * ahí el navegador sale del Panel; vuelve con `?github=connected` o `?github=error&reason=…`.
 */
export async function startGitHubConnect({ token, organization, origin, signal, doc }: StartGitHubConnectParams): Promise<void> {
  const manifest = await createGitHubAppManifest(token, { organization: organization.trim() || null, origin }, signal)
  if (signal?.aborted) {
    return
  }
  submitManifestForm(manifest.postUrl, manifest.manifest, doc)
}

/** «Elegir repos»: la selección de la primera instalación o, sin instalaciones, la pantalla de instalación. */
export function chooseReposUrl(connection: GitHubConnectionResponse): string | null {
  const url = connection.installations[0]?.manageUrl ?? connection.app?.installUrl ?? null
  return url && isSafeHttpUrl(url) ? url : null
}

/** Frase de la credencial actual (sin valores). */
export function describeGitHubMode(connection: GitHubConnectionResponse): string {
  if (connection.mode === 'App' && connection.app) {
    return `CodeNetix trabaja con su propia app de GitHub (${connection.app.slug}): las PRs las firma ${connection.app.slug}[bot].`
  }
  if (connection.mode === 'Token') {
    switch (connection.tokenSource) {
      case 'Environment':
        return `CodeNetix usa el token de la variable ${connection.tokenVariable ?? 'CODENETIX__GitHub__Token'}, que tiene prioridad sobre todo lo demás.`
      case 'ConfigFile':
        return 'CodeNetix usa el token del archivo de instancia (codenetix.instance.yml), que tiene prioridad sobre todo lo demás.'
      case 'StandardVariable':
        return `CodeNetix usa el token detectado en tu equipo (${connection.tokenVariable ?? 'GITHUB_TOKEN'}). Conectar con GitHub lo sustituye.`
      default:
        return 'CodeNetix usa el token personal guardado en el Panel. Conectar con GitHub lo sustituye.'
    }
  }
  return 'GitHub aún no está conectado.'
}

function describeInstallation(installation: GitHubInstallationResponse): string {
  const kind = installation.accountType === 'Organization' ? 'organización' : 'cuenta'
  const scope = installation.allRepositories ? 'todos los repos' : 'los repos elegidos'
  return `${installation.account} (${kind}): ${scope}${installation.suspended ? ' — suspendida' : ''}`
}

/** Paso para habilitar «Entrar con GitHub»: la Redirect URI que debe tener registrada la GitHub App, con botón copiar. */
export function CallbackUrlHelp({ origin }: { origin: string }) {
  const url = gitHubCallbackUrl(origin)
  const [copied, setCopied] = useState(false)
  const handleCopy = async () => {
    try {
      await navigator.clipboard.writeText(url)
      setCopied(true)
    } catch {
      setCopied(false)
    }
  }
  return (
    <div className="secret-help" id="github-callback-help">
      <p>
        Para habilitar «Entrar con GitHub», en GitHub → Settings → Developer settings → GitHub Apps → tu App, añade como{' '}
        <strong>Redirect URI</strong>:
      </p>
      <div className="callback-url-row">
        <code className="callback-url-code">{url}</code>
        <button type="button" className="btn btn-sm" onClick={() => void handleCopy()}>
          {copied ? 'Copiada' : 'Copiar'}
        </button>
      </div>
      <p>Para «miembros de la organización», la app también necesita el permiso Members (lectura).</p>
    </div>
  )
}

export interface GitHubConnectionProps {
  token: string
  /** Estado ya cargado (evita la primera petición; útil en pruebas). */
  initialConnection?: GitHubConnectionResponse | null
  onLogout: (reason?: string) => void
  /** Tras desconectar (la salud puede cambiar). */
  onChanged?: () => void
  /** Pruebas: documento donde crear el formulario. */
  doc?: FormDocument
}

export function GitHubConnection({ token, initialConnection = null, onLogout, onChanged, doc }: GitHubConnectionProps) {
  const [connection, setConnection] = useState<GitHubConnectionResponse | null>(initialConnection)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [organization, setOrganization] = useState('')
  const [orgError, setOrgError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [confirmRecreate, setConfirmRecreate] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [deletedSettingsUrl, setDeletedSettingsUrl] = useState<string | null>(null)
  const abortRef = useRef<AbortController | null>(null)

  const load = useCallback(
    (signal: AbortSignal) =>
      fetchGitHubConnection(token, signal)
        .then((loaded) => {
          if (signal.aborted) return
          setConnection(loaded)
          setLoadError(null)
        })
        .catch((err: unknown) => {
          if (signal.aborted) return
          if (err instanceof UnauthorizedError) {
            onLogout(err.message)
            return
          }
          setLoadError(err instanceof Error ? err.message : 'No se ha podido comprobar la conexión con GitHub.')
        }),
    [token, onLogout],
  )

  useEffect(() => {
    if (initialConnection) {
      return
    }
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [initialConnection, load])

  useEffect(() => () => abortRef.current?.abort(), [])

  const handleConnect = async (event?: React.FormEvent) => {
    event?.preventDefault()
    if (busy || abortRef.current !== null) {
      return
    }
    const validationError = validateGitHubOrganization(organization)
    if (validationError) {
      setOrgError(validationError)
      return
    }
    setOrgError(null)
    const controller = new AbortController()
    abortRef.current = controller
    setBusy(true)
    setError(null)
    try {
      await startGitHubConnect({ token, organization, origin: window.location.origin, signal: controller.signal, doc })
    } catch (err) {
      if (controller.signal.aborted) return
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      setError(err instanceof Error ? err.message : 'No se ha podido iniciar la conexión con GitHub.')
      setBusy(false)
    } finally {
      if (abortRef.current === controller) {
        abortRef.current = null
      }
    }
  }

  const handleDisconnect = async () => {
    const controller = new AbortController()
    abortRef.current = controller
    setBusy(true)
    setError(null)
    try {
      const result = await disconnectGitHubApp(token, controller.signal)
      if (controller.signal.aborted) return
      setDeletedSettingsUrl(result.settingsUrl)
      await load(controller.signal)
      onChanged?.()
    } catch (err) {
      if (controller.signal.aborted) return
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      setError(err instanceof Error ? err.message : 'No se ha podido desconectar la app.')
    } finally {
      if (!controller.signal.aborted) setBusy(false)
    }
  }

  const handleRecreate = async () => {
    if (busy || abortRef.current !== null) return
    const controller = new AbortController()
    abortRef.current = controller
    setBusy(true)
    setError(null)
    try {
      const manifest = await recreateGitHubAppManifest(
        token,
        { organization: null, origin: window.location.origin },
        controller.signal,
      )
      if (controller.signal.aborted) return
      submitManifestForm(manifest.postUrl, manifest.manifest, doc)
    } catch (err) {
      if (controller.signal.aborted) return
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      setError(err instanceof Error ? err.message : 'No se pudo rehacer la App de GitHub.')
      setBusy(false)
    } finally {
      if (abortRef.current === controller) abortRef.current = null
    }
  }

  const app = connection?.app ?? null
  const reposUrl = connection ? chooseReposUrl(connection) : null

  return (
    <section className="github-connection" aria-labelledby="github-connection-title">
      <div className="secret-field-head">
        <h3 id="github-connection-title">GitHub</h3>
        {connection ? (
          <StatusBadge
            tone={connection.mode === 'App' ? 'success' : connection.mode === 'Token' ? 'warning' : 'neutral'}
            icon={connection.mode === 'App' ? 'check' : connection.mode === 'Token' ? 'alert' : 'clock'}
            label={connection.mode === 'App' ? 'App conectada' : connection.mode === 'Token' ? 'Con token' : 'Sin conectar'}
          />
        ) : null}
      </div>

      {connection === null && !loadError ? <Loading label="Comprobando la conexión con GitHub…" inline /> : null}
      {loadError ? (
        <div className="error-banner" role="alert">
          {loadError}
        </div>
      ) : null}

      {connection ? <p className="secret-status">{describeGitHubMode(connection)}</p> : null}

      {connection && !app ? (
        <form className="github-connect" onSubmit={(e) => void handleConnect(e)} noValidate>
          <p className="secret-help">
            Con un clic, esta instancia crea <strong>su propia app de GitHub</strong> (sin servidores de terceros). Después
            GitHub te deja <strong>elegir los repos con casillas</strong>. Sin tokens que copiar ni permisos que adivinar.
          </p>
          <TextInput
            id="github-organization"
            label="En una organización (opcional)"
            autoComplete="off"
            spellCheck={false}
            placeholder="nombre-de-la-organizacion"
            value={organization}
            error={orgError}
            onValueChange={(value) => {
              setOrganization(value)
              if (orgError) {
                setOrgError(validateGitHubOrganization(value))
              }
            }}
            onBlur={() => setOrgError(validateGitHubOrganization(organization))}
            disabled={busy}
          />
          <div className="modal-actions">
            <button type="submit" className="btn btn-primary" disabled={busy} aria-busy={busy || undefined}>
              {busy ? <Icon name="spinner" /> : null}
              {busy ? 'Abriendo GitHub…' : 'Conectar con GitHub'}
            </button>
          </div>
        </form>
      ) : null}

      {app ? (
        <div className="github-connected">
          <p className="github-app-summary">
            App <strong>{app.slug}</strong> de {app.account}{' '}
            <StatusBadge
              tone={app.installed ? 'success' : 'warning'}
              icon={app.installed ? 'check' : 'alert'}
              label={app.installed ? 'Instalada' : 'Falta elegir repos'}
            />
          </p>
          {connection?.mode === 'Token' ? (
            <div className="warning-banner" role="status">
              {connection.tokenSource === 'ConfigFile' ? 'El archivo de instancia' : `La variable ${connection.tokenVariable ?? 'CODENETIX__GitHub__Token'}`}{' '}
              define un token y tiene prioridad: la app no se usa mientras exista.
            </div>
          ) : null}
          {connection?.panelTokenIgnored ? (
            <p className="secret-status">El token personal guardado se ignora mientras la app esté conectada.</p>
          ) : null}
          {connection && connection.installations.length > 0 ? (
            <ul className="github-installations">
              {connection.installations.map((installation) => (
                <li key={installation.id}>
                  {describeInstallation(installation)}{' '}
                  {isSafeHttpUrl(installation.manageUrl) ? (
                    <a href={installation.manageUrl} target="_blank" rel="noopener noreferrer">
                      Cambiar repos
                    </a>
                  ) : null}
                </li>
              ))}
            </ul>
          ) : (
            <p className="secret-help">Aún no has elegido repos: pulsa «Elegir repos» para instalar la app.</p>
          )}
          {connection?.installationsError ? (
            <div className="warning-banner" role="status">
              No se han podido consultar las instalaciones: {connection.installationsError}
            </div>
          ) : null}
          {connection?.mode === 'App' &&
          connection.installations.some((i) => !i.suspended && (i.actionsRead === false || i.checksRead === false)) ? (
            <div className="warning-banner" role="status">
              A esta app le faltan permisos para vigilar el CI o ver las comprobaciones de las PRs. Añade{' '}
              <strong>Actions: read</strong> y <strong>Checks: read</strong>, y acepta el cambio en la instalación.{' '}
              {isSafeHttpUrl(app.settingsUrl) ? (
                <a href={app.settingsUrl} target="_blank" rel="noopener noreferrer">
                  Abrir ajustes de la app
                </a>
              ) : null}
            </div>
          ) : null}
          <CallbackUrlHelp origin={typeof window !== 'undefined' ? window.location.origin : ''} />
          <div className="modal-actions">
            {reposUrl ? (
              <a className="btn btn-primary" href={reposUrl}>
                Elegir repos
              </a>
            ) : null}
            {isSafeHttpUrl(app.installUrl) && connection && connection.installations.length > 0 ? (
              <a className="btn" href={app.installUrl}>
                Añadir otra cuenta
              </a>
            ) : null}
            <button
              type="button"
              className="btn"
              onClick={() => setConfirmRecreate((v) => !v)}
              disabled={busy}
            >
              Rehacer la App de GitHub
            </button>
            <button type="button" className="btn btn-danger" onClick={() => void handleDisconnect()} disabled={busy}>
              Desconectar
            </button>
          </div>
          {confirmRecreate ? (
            <div className="warning-banner" role="status">
              <div style={{ flex: 1 }}>
                <strong>¿Rehacer la App de GitHub?</strong>
                <p style={{ margin: '0.25rem 0 0' }}>
                  Se creará una App nueva ya configurada con la Redirect URI actual y sustituirá a la anterior.
                </p>
                <div className="modal-actions" style={{ marginTop: '0.5rem' }}>
                  <button type="button" className="btn btn-sm" onClick={() => setConfirmRecreate(false)} disabled={busy}>
                    Cancelar
                  </button>
                  <button type="button" className="btn btn-primary btn-sm" onClick={() => void handleRecreate()} disabled={busy}>
                    {busy ? 'Abriendo GitHub…' : 'Sí, rehacer App'}
                  </button>
                </div>
              </div>
            </div>
          ) : null}
        </div>
      ) : null}

      {deletedSettingsUrl ? (
        <div className="success-banner" role="status">
          App desconectada de esta instancia.{' '}
          {isSafeHttpUrl(deletedSettingsUrl) ? (
            <a href={deletedSettingsUrl} target="_blank" rel="noopener noreferrer">
              Bórrala también en GitHub
            </a>
          ) : null}
        </div>
      ) : null}

      {error ? (
        <div className="error-banner" role="alert">
          {error}
        </div>
      ) : null}
    </section>
  )
}
