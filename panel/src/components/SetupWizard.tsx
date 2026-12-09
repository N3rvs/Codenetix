import { useCallback, useEffect, useRef, useState } from 'react'
import {
  checkSetupProvider,
  createGitHubAppManifest,
  fetchGitHubConnection,
  fetchSetupStatus,
  isSafeHttpUrl,
  submitManifestForm,
  UnauthorizedError,
  updateAccessPolicy,
  updateSecrets,
  type FormDocument,
} from '../api/client'
import type { SetupStatusResponse } from '../api/generated'
import { BrandMark } from './BrandMark'
import { SecretInput, TextInput, validateGitHubOrganization } from './FormFields'
import { chooseReposUrl } from './GitHubConnection'
import { Icon, Loading } from './StatusBadge'

const SETUP_STEP_STORAGE_KEY = 'codenetix.setupStep'

export type WizardStep = 1 | 2 | 3 | 'done'
export type AiProviderChoice = 'Anthropic' | 'OpenAI' | 'Ollama'

const DOCKER_README_COMMAND =
  'docker run -d --name codenetix -p 127.0.0.1:5000:5000 -v codenetix-data:/data -v /var/run/docker.sock:/var/run/docker.sock --group-add 0 -e CODENETIX__Sandbox__Image=ghcr.io/n3rvs/codenetix-sandbox:v0.1.0 ghcr.io/n3rvs/codenetix:v0.1.0 serve'

const PROVIDER_LINKS: Record<AiProviderChoice, { label: string; url: string; placeholder: string }> = {
  Anthropic: {
    label: 'Anthropic (Claude)',
    url: 'https://console.anthropic.com/settings/keys',
    placeholder: 'sk-ant-…',
  },
  OpenAI: {
    label: 'OpenAI (GPT)',
    url: 'https://platform.openai.com/api-keys',
    placeholder: 'sk-…',
  },
  Ollama: {
    label: 'Ollama local',
    url: 'https://ollama.com/download',
    placeholder: 'http://127.0.0.1:11434/v1/',
  },
}

export function loadSavedWizardStep(): WizardStep {
  try {
    const raw = window.localStorage.getItem(SETUP_STEP_STORAGE_KEY)
    if (raw === '1') return 1
    if (raw === '2') return 2
    if (raw === '3') return 3
    if (raw === 'done') return 'done'
  } catch {
    // Almacenamiento no disponible.
  }
  return 1
}

export function saveWizardStep(step: WizardStep): void {
  try {
    window.localStorage.setItem(SETUP_STEP_STORAGE_KEY, String(step))
  } catch {
    // Ignorar errores de almacenamiento.
  }
}

export function clearWizardStep(): void {
  try {
    window.localStorage.removeItem(SETUP_STEP_STORAGE_KEY)
  } catch {
    // Ignorar errores de almacenamiento.
  }
}

export interface SetupWizardProps {
  token: string
  initialStatus?: SetupStatusResponse | null
  initialStep?: WizardStep
  onFinish: (action: 'launch' | 'explore') => void
  onExit: () => void
  onLogout: (reason?: string) => void
  doc?: FormDocument
}

export function SetupWizard({
  token,
  initialStatus = null,
  initialStep,
  onFinish,
  onExit,
  onLogout,
  doc,
}: SetupWizardProps) {
  const [status, setStatus] = useState<SetupStatusResponse | null>(initialStatus)
  const [step, setStep] = useState<WizardStep>(() => initialStep ?? loadSavedWizardStep())
  const [loadError, setLoadError] = useState<string | null>(null)
  const [copiedKey, setCopiedKey] = useState<string | null>(null)

  // Paso 2 · Clave de IA
  const [provider, setProvider] = useState<AiProviderChoice>('Anthropic')
  const [apiKey, setApiKey] = useState('')
  const [ollamaUrl, setOllamaUrl] = useState('http://127.0.0.1:11434/v1/')
  const [aiChecking, setAiChecking] = useState(false)
  const [aiResult, setAiResult] = useState<{ ok: boolean; message: string } | null>(null)

  // Paso 3 · GitHub
  const [organization, setOrganization] = useState('')
  const [orgError, setOrgError] = useState<string | null>(null)
  const [ownerInput, setOwnerInput] = useState('')
  const [ghBusy, setGhBusy] = useState(false)
  const [ghError, setGhError] = useState<string | null>(null)
  const [reposUrl, setReposUrl] = useState<string | null>(null)

  const autoAdvanceTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  const goToStep = useCallback((next: WizardStep) => {
    setStep(next)
    saveWizardStep(next)
  }, [])

  const refreshStatus = useCallback(
    async (signal?: AbortSignal) => {
      try {
        const next = await fetchSetupStatus(token, signal)
        if (signal?.aborted) return
        setStatus(next)
        setLoadError(null)
        if (next.gitHub.appConnected && !next.gitHub.installed) {
          fetchGitHubConnection(token, signal)
            .then((conn) => {
              if (!signal?.aborted) setReposUrl(chooseReposUrl(conn))
            })
            .catch(() => undefined)
        }
      } catch (err) {
        if (signal?.aborted) return
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        setLoadError(err instanceof Error ? err.message : 'No se pudo comprobar el estado.')
      }
    },
    [token, onLogout],
  )

  // Carga inicial y sondeo cada 5 s en el Paso 1 (Docker).
  useEffect(() => {
    if (initialStatus) {
      return
    }
    const controller = new AbortController()
    void refreshStatus(controller.signal)
    if (step !== 1) {
      return () => controller.abort()
    }
    const interval = setInterval(() => {
      void refreshStatus(controller.signal)
    }, 5000)
    return () => {
      controller.abort()
      clearInterval(interval)
    }
  }, [initialStatus, step, refreshStatus])

  // Avance automático en el Paso 1 cuando Docker funciona.
  useEffect(() => {
    if (step !== 1 || !status?.docker.ok) {
      return
    }
    autoAdvanceTimerRef.current = setTimeout(() => {
      goToStep(status.ai.ok ? (status.gitHub.ok ? 'done' : 3) : 2)
    }, 900)
    return () => {
      if (autoAdvanceTimerRef.current) {
        clearTimeout(autoAdvanceTimerRef.current)
        autoAdvanceTimerRef.current = null
      }
    }
  }, [step, status, goToStep])

  // Si en el Paso 3 GitHub ya quedó conectado con propietaria, pasar a la pantalla final.
  useEffect(() => {
    if (step === 3 && status?.gitHub.ok) {
      goToStep('done')
    }
  }, [step, status, goToStep])

  const handleCopy = async (id: string, text: string) => {
    try {
      await navigator.clipboard.writeText(text)
      setCopiedKey(id)
    } catch {
      setCopiedKey(null)
    }
  }

  const handleValidateAndSaveAi = async (event: React.FormEvent) => {
    event.preventDefault()
    if (aiChecking) return

    setAiChecking(true)
    setAiResult(null)
    try {
      if (provider === 'Ollama') {
        const check = await checkSetupProvider(token, { provider: 'Ollama', apiKey: null, baseUrl: ollamaUrl.trim() })
        setAiResult({ ok: check.valid, message: check.message })
        return
      }

      const trimmed = apiKey.trim()
      if (!trimmed) {
        setAiResult({ ok: false, message: '✗ La clave no funciona: revisa que esté completa' })
        return
      }

      const check = await checkSetupProvider(token, { provider, apiKey: trimmed })
      if (!check.valid) {
        setAiResult({ ok: false, message: check.message })
        return
      }

      const payload = provider === 'Anthropic' ? { anthropicApiKey: trimmed } : { openAIApiKey: trimmed }
      await updateSecrets(token, payload)
      setAiResult({ ok: true, message: '✓ Clave válida' })
      await refreshStatus()
    } catch (err) {
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      setAiResult({
        ok: false,
        message: err instanceof Error ? err.message : '✗ La clave no funciona: revisa que esté completa',
      })
    } finally {
      setAiChecking(false)
    }
  }

  const handleConnectGitHub = async (event: React.FormEvent) => {
    event.preventDefault()
    if (ghBusy) return

    const orgValidation = validateGitHubOrganization(organization)
    if (orgValidation) {
      setOrgError(orgValidation)
      return
    }
    if (organization.trim() && !ownerInput.trim()) {
      setGhError('Indica tu usuario de GitHub para quedar como propietaria.')
      return
    }

    setGhBusy(true)
    setGhError(null)
    try {
      const manifest = await createGitHubAppManifest(token, {
        organization: organization.trim() || null,
        origin: window.location.origin,
        ownerLogin: ownerInput.trim() || null,
      })
      submitManifestForm(manifest.postUrl, manifest.manifest, doc)
    } catch (err) {
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      setGhError(err instanceof Error ? err.message : 'No se pudo iniciar la conexión con GitHub.')
      setGhBusy(false)
    }
  }

  const handleSaveOrgOwner = async (event: React.FormEvent) => {
    event.preventDefault()
    if (ghBusy || !ownerInput.trim()) return
    setGhBusy(true)
    setGhError(null)
    try {
      await updateAccessPolicy(token, {
        allowedUsers: [],
        allowedOrganization: null,
        ownerLogin: ownerInput.trim().replace(/^@/, ''),
      })
      await refreshStatus()
    } catch (err) {
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
        return
      }
      setGhError(err instanceof Error ? err.message : 'No se pudo guardar tu usuario de GitHub.')
    } finally {
      setGhBusy(false)
    }
  }

  const numericStep = step === 'done' ? 3 : step
  const progressPct = step === 'done' ? 100 : Math.round((numericStep / 3) * 100)

  return (
    <main className="status-screen">
      <section className="status-card status-card-wide wizard-card" aria-labelledby="wizard-title">
        <div className="wizard-top">
          <div className="status-brand">
            <BrandMark size={32} />
            <span>CodeNetix</span>
          </div>
          <button
            type="button"
            className="btn btn-ghost btn-sm"
            onClick={() => {
              saveWizardStep(step)
              onExit()
            }}
          >
            Salir del asistente
          </button>
        </div>

        <div className="wizard-progress" aria-label={`Paso ${numericStep} de 3`}>
          <div className="wizard-progress-steps">
            <span className={`wizard-step-pill${step === 1 ? ' active' : status?.docker.ok ? ' done' : ''}`}>
              1. Docker
            </span>
            <span className={`wizard-step-pill${step === 2 ? ' active' : status?.ai.ok ? ' done' : ''}`}>
              2. Clave de IA
            </span>
            <span className={`wizard-step-pill${step === 3 ? ' active' : status?.gitHub.ok ? ' done' : ''}`}>
              3. GitHub
            </span>
          </div>
          <div className="wizard-progress-track" role="progressbar" aria-valuenow={progressPct} aria-valuemin={0} aria-valuemax={100}>
            <div className="wizard-progress-fill" style={{ width: `${progressPct}%` }} />
          </div>
        </div>

        {loadError ? (
          <div className="error-banner" role="alert">
            {loadError}
          </div>
        ) : null}

        {status === null ? (
          <Loading label="Comprobando CodeNetix…" inline />
        ) : step === 1 ? (
          <div className="wizard-body">
            <h1 id="wizard-title">Paso 1 · Docker</h1>
            <p className="wizard-lead">CodeNetix usa Docker para trabajar en un entorno aislado y seguro.</p>

            {status.docker.ok ? (
              <div className="success-banner" role="status">
                <strong>✓ Docker funciona</strong> — Pasamos al siguiente paso…
              </div>
            ) : status.docker.state === 'starting' ? (
              <div className="info-banner" role="status">
                <strong>⏳ Docker se está iniciando…</strong> Espera unos segundos, seguimos solos.
              </div>
            ) : status.docker.state === 'not_installed' ? (
              <div className="warning-banner" role="alert">
                <div>
                  <strong>✗ Instala Docker Desktop (gratis)</strong>
                  <p style={{ margin: '0.35rem 0 0' }}>
                    <a href="https://docs.docker.com/get-docker/" target="_blank" rel="noopener noreferrer">
                      Descargar Docker Desktop
                    </a>
                  </p>
                </div>
              </div>
            ) : status.docker.state === 'container_no_socket' ? (
              <div className="warning-banner" role="alert">
                <div>
                  <strong>✗ Vuelve a arrancar con el comando del README</strong>
                  <div className="callback-url-row" style={{ marginTop: '0.5rem' }}>
                    <code className="callback-url-code">{DOCKER_README_COMMAND}</code>
                    <button
                      type="button"
                      className="btn btn-sm"
                      onClick={() => void handleCopy('docker-cmd', DOCKER_README_COMMAND)}
                    >
                      {copiedKey === 'docker-cmd' ? 'Copiado' : 'Copiar'}
                    </button>
                  </div>
                </div>
              </div>
            ) : (
              <div className="warning-banner" role="alert">
                <strong>✗ Abre Docker Desktop y espera a que diga «Engine running». Seguimos solos.</strong>
              </div>
            )}

            {status.docker.technicalDetail ? (
              <details className="fold">
                <summary>Detalles técnicos</summary>
                <div className="callback-url-row">
                  <code className="callback-url-code">{status.docker.technicalDetail}</code>
                  <button
                    type="button"
                    className="btn btn-sm"
                    onClick={() => void handleCopy('docker-tech', status.docker.technicalDetail!)}
                  >
                    {copiedKey === 'docker-tech' ? 'Copiado' : 'Copiar'}
                  </button>
                </div>
              </details>
            ) : null}

            <div className="wizard-actions">
              <button type="button" className="btn btn-sm" onClick={() => void refreshStatus()}>
                <Icon name="refresh" />
                Comprobar ahora
              </button>
              {status.docker.ok ? (
                <button type="button" className="btn btn-primary" onClick={() => goToStep(2)}>
                  Siguiente
                  <Icon name="arrow" />
                </button>
              ) : null}
            </div>
          </div>
        ) : step === 2 ? (
          <div className="wizard-body">
            <h1 id="wizard-title">Paso 2 · Clave de IA</h1>
            <p className="wizard-lead">Elige qué modelo de IA quieres usar y comprueba tu clave antes de guardar.</p>

            <div className="view-tabs" role="radiogroup" aria-label="Proveedor de IA">
              {(['Anthropic', 'OpenAI', 'Ollama'] as const).map((choice) => (
                <button
                  key={choice}
                  type="button"
                  role="radio"
                  aria-checked={provider === choice}
                  className={`view-tab${provider === choice ? ' active' : ''}`}
                  onClick={() => {
                    setProvider(choice)
                    setAiResult(null)
                  }}
                >
                  {PROVIDER_LINKS[choice].label}
                </button>
              ))}
            </div>

            <form className="modal-form" onSubmit={(e) => void handleValidateAndSaveAi(e)} noValidate>
              <p className="secret-help">
                <a href={PROVIDER_LINKS[provider].url} target="_blank" rel="noopener noreferrer">
                  ¿Dónde la consigo?
                </a>
              </p>

              {provider === 'Ollama' ? (
                <TextInput
                  id="wizard-ollama-url"
                  label="Dirección de Ollama local"
                  monospace
                  value={ollamaUrl}
                  onValueChange={setOllamaUrl}
                  placeholder={PROVIDER_LINKS.Ollama.placeholder}
                  disabled={aiChecking}
                />
              ) : (
                <SecretInput
                  id="wizard-ai-key"
                  label={`Clave de ${provider}`}
                  required
                  value={apiKey}
                  onValueChange={setApiKey}
                  placeholder={PROVIDER_LINKS[provider].placeholder}
                  disabled={aiChecking}
                />
              )}

              {aiResult ? (
                <div className={aiResult.ok ? 'success-banner' : 'error-banner'} role="status">
                  {aiResult.message}
                </div>
              ) : status.ai.ok ? (
                <div className="success-banner" role="status">
                  ✓ Clave válida ({status.ai.provider})
                </div>
              ) : null}

              <div className="wizard-actions">
                <button type="button" className="btn" onClick={() => goToStep(1)} disabled={aiChecking}>
                  Atrás
                </button>
                <button type="submit" className="btn btn-primary" disabled={aiChecking} aria-busy={aiChecking || undefined}>
                  {aiChecking ? <Icon name="spinner" /> : null}
                  {aiChecking ? 'Comprobando…' : provider === 'Ollama' ? 'Comprobar Ollama' : 'Comprobar y guardar'}
                </button>
                {status.ai.ok || aiResult?.ok ? (
                  <button type="button" className="btn btn-primary" onClick={() => goToStep(3)}>
                    Siguiente
                    <Icon name="arrow" />
                  </button>
                ) : null}
              </div>
            </form>
          </div>
        ) : step === 3 ? (
          <div className="wizard-body">
            <h1 id="wizard-title">Paso 3 · GitHub</h1>
            <p className="wizard-lead">
              Conecta GitHub con un clic: CodeNetix crea su propia App ya configurada y tú quedas como propietaria.
            </p>

            {status.gitHub.appConnected && !status.gitHub.ownerLogin ? (
              <form className="modal-form" onSubmit={(e) => void handleSaveOrgOwner(e)} noValidate>
                <TextInput
                  id="wizard-org-owner"
                  label="¿Cuál es tu usuario de GitHub?"
                  required
                  value={ownerInput}
                  onValueChange={setOwnerInput}
                  placeholder="tu-usuario"
                  disabled={ghBusy}
                />
                {ghError ? (
                  <div className="error-banner" role="alert">
                    {ghError}
                  </div>
                ) : null}
                <div className="wizard-actions">
                  <button type="submit" className="btn btn-primary" disabled={ghBusy || !ownerInput.trim()}>
                    Guardar y terminar
                  </button>
                </div>
              </form>
            ) : (
              <form className="modal-form" onSubmit={(e) => void handleConnectGitHub(e)} noValidate>
                <TextInput
                  id="wizard-github-org"
                  label="Organización de GitHub (opcional)"
                  value={organization}
                  error={orgError}
                  onValueChange={(value) => {
                    setOrganization(value)
                    if (orgError) setOrgError(validateGitHubOrganization(value))
                  }}
                  onBlur={() => setOrgError(validateGitHubOrganization(organization))}
                  placeholder="mi-organizacion"
                  disabled={ghBusy}
                />

                {organization.trim() ? (
                  <TextInput
                    id="wizard-github-owner"
                    label="¿Cuál es tu usuario de GitHub?"
                    required
                    value={ownerInput}
                    onValueChange={setOwnerInput}
                    placeholder="tu-usuario"
                    disabled={ghBusy}
                  />
                ) : null}

                {ghError ? (
                  <div className="error-banner" role="alert">
                    {ghError}
                  </div>
                ) : null}

                <div className="wizard-actions">
                  <button type="button" className="btn" onClick={() => goToStep(2)} disabled={ghBusy}>
                    Atrás
                  </button>
                  {reposUrl ? (
                    <a href={reposUrl} className="btn">
                      Elegir repos
                      <Icon name="arrowUpRight" />
                    </a>
                  ) : null}
                  <button type="submit" className="btn btn-primary" disabled={ghBusy} aria-busy={ghBusy || undefined}>
                    {ghBusy ? <Icon name="spinner" /> : null}
                    {ghBusy ? 'Abriendo GitHub…' : 'Conectar GitHub'}
                  </button>
                </div>
              </form>
            )}
          </div>
        ) : (
          <div className="wizard-body wizard-done">
            <h1 id="wizard-title">Todo listo 🎉</h1>
            <p className="wizard-lead">A partir de ahora entra con GitHub.</p>

            {reposUrl && !status.gitHub.installed ? (
              <div className="info-banner" role="status">
                <span>
                  Falta elegir en qué repositorios puede trabajar CodeNetix.{' '}
                  {isSafeHttpUrl(reposUrl) ? (
                    <a href={reposUrl}>Elegir repos ahora</a>
                  ) : null}
                </span>
              </div>
            ) : null}

            <div className="wizard-actions">
              <button
                type="button"
                className="btn"
                onClick={() => {
                  clearWizardStep()
                  onFinish('explore')
                }}
              >
                Ver cómo funciona
              </button>
              <button
                type="button"
                className="btn btn-primary"
                onClick={() => {
                  clearWizardStep()
                  onFinish('launch')
                }}
              >
                Lanzar mi primer trabajo
                <Icon name="arrow" />
              </button>
            </div>
          </div>
        )}
      </section>
    </main>
  )
}
