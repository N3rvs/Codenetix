import type {
  AccessPolicyResponse,
  AuthSessionResponse,
  CancelRunResponse,
  CleanupResponse,
  CiWatchOverviewResponse,
  CreateGitHubAppManifestRequest,
  EventResponse,
  GitHubAppDisconnectResponse,
  GitHubAppManifestResponse,
  GitHubConnectionResponse,
  GitHubIssueResponse,
  GitHubRepositoryResponse,
  IgnoredEventSummary,
  InstanceHealthReason,
  ProblemDetails,
  RunChecksResponse,
  RunEvent,
  RunResponse,
  RunState,
  RunSummary,
  PanelSecretId,
  SecretsSettingsResponse,
  SetCiWatchedRepositoryRequest,
  SetCiWatchedRepositoryResponse,
  SetupProviderCheckRequest,
  SetupProviderCheckResponse,
  SetupStatusResponse,
  SubmitManualEventRequest,
  SubmitManualEventResponse,
  UpdateAccessPolicyRequest,
  UpdateSecretsRequest,
} from './generated'

export const ADMIN_TOKEN_STORAGE_KEY = 'codenetix.adminToken'
export const COOKIE_SESSION_TOKEN = '__session__'

let cachedCsrfToken: string | null = null

export function setCsrfToken(token: string | null): void {
  cachedCsrfToken = token
}

/** Dirección de vuelta de OAuth que debe estar registrada como «Redirect URI» en la GitHub App. */
export function gitHubCallbackUrl(origin: string): string {
  return `${origin.replace(/\/+$/, '')}/api/auth/github/callback`
}

export function readCsrfCookie(): string | null {
  if (typeof document !== 'undefined') {
    const match = document.cookie.match(/(?:^|;\s*)codenetix_csrf=([^;]+)/)
    if (match) {
      return decodeURIComponent(match[1])
    }
  }
  return cachedCsrfToken
}

export function authHeaders(token: string, includeCsrf = false): Record<string, string> {
  if (token && token !== COOKIE_SESSION_TOKEN) {
    return { Authorization: `Bearer ${token}` }
  }
  if (includeCsrf) {
    const csrf = readCsrfCookie()
    return csrf ? { 'X-CSRF-Token': csrf } : {}
  }
  return {}
}

/**
 * Comprueba que una URL externa usa exclusivamente esquema http: o https: antes de renderizar un enlace.
 */
export function isSafeHttpUrl(rawUrl: string): boolean {
  try {
    const parsed = new URL(rawUrl)
    return parsed.protocol === 'https:' || parsed.protocol === 'http:'
  } catch {
    return false
  }
}

export type HealthStatus = 'Starting' | 'Ready' | 'Diagnostic'

export interface HealthInfo {
  status: HealthStatus
  reasons: string[]
  details?: InstanceHealthReason[]
}

export class UnauthorizedError extends Error {
  constructor(message = 'El admin-token no es válido o ha caducado.') {
    super(message)
    this.name = 'UnauthorizedError'
  }
}

export class ApiHttpError extends Error {
  readonly status: number

  constructor(status: number, message: string) {
    super(message)
    this.name = 'ApiHttpError'
    this.status = status
  }
}

export function loadStoredToken(): string | null {
  try {
    const value = window.localStorage.getItem(ADMIN_TOKEN_STORAGE_KEY)?.trim()
    return value ? value : null
  } catch {
    return null
  }
}

export function saveStoredToken(token: string): void {
  try {
    window.localStorage.setItem(ADMIN_TOKEN_STORAGE_KEY, token.trim())
  } catch {
    // Almacenamiento bloqueado o cuota excedida (p. ej. modo privado estricto).
  }
}

export function clearStoredToken(): void {
  try {
    window.localStorage.removeItem(ADMIN_TOKEN_STORAGE_KEY)
  } catch {
    // Sin acceso a localStorage.
  }
}

export async function fetchHealth(signal?: AbortSignal): Promise<HealthInfo> {
  const response = await fetch('/api/health', {
    signal,
    headers: { Accept: 'application/json' },
  })
  // 503 (Starting) también trae el cuerpo con el estado.
  const body = (await response.json()) as Partial<HealthInfo>
  if (body.status !== 'Starting' && body.status !== 'Ready' && body.status !== 'Diagnostic') {
    throw new Error('Respuesta de salud no reconocida.')
  }
  return {
    status: body.status,
    reasons: Array.isArray(body.reasons) ? body.reasons : [],
    details: Array.isArray(body.details) ? body.details : [],
  }
}

async function readProblemDetail(response: Response): Promise<string> {
  try {
    const problem = (await response.json()) as ProblemDetails
    const detail = problem.detail?.trim()
    if (detail) return detail
    const title = problem.title?.trim()
    if (title) return title
  } catch {
    // Cuerpo no JSON.
  }
  return `Error HTTP ${response.status}`
}

export async function fetchRuns(
  token: string,
  limit = 50,
  signal?: AbortSignal,
): Promise<RunSummary[]> {
  const response = await fetch(`/api/runs?limit=${encodeURIComponent(String(limit))}`, {
    signal,
    headers: {
      Accept: 'application/json',
      ...authHeaders(token),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError('Token rechazado por CodeNetix. Comprueba el admin-token e inténtalo de nuevo.')
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as RunSummary[]
}

export async function fetchRunDetail(
  token: string,
  runId: string,
  signal?: AbortSignal,
): Promise<RunResponse> {
  const response = await fetch(`/api/runs/${encodeURIComponent(runId)}`, {
    signal,
    headers: {
      Accept: 'application/json',
      ...authHeaders(token),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as RunResponse
}

export async function fetchRunEvents(
  token: string,
  runId: string,
  afterSeq = 0,
  signal?: AbortSignal,
): Promise<RunEvent[]> {
  const response = await fetch(
    `/api/runs/${encodeURIComponent(runId)}/events?afterSeq=${encodeURIComponent(String(afterSeq))}`,
    {
      signal,
      headers: {
        Accept: 'application/json',
        ...authHeaders(token),
      },
    },
  )

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as RunEvent[]
}

export function isRunCancellable(state: RunState): boolean {
  return (
    state === 'Received' ||
    state === 'Analyzing' ||
    state === 'Coding' ||
    state === 'Reviewing'
  )
}

export async function cancelRun(
  token: string,
  runId: string,
  signal?: AbortSignal,
): Promise<CancelRunResponse> {
  const response = await fetch(`/api/runs/${encodeURIComponent(runId)}/cancel`, {
    method: 'POST',
    signal,
    headers: {
      Accept: 'application/json',
      ...authHeaders(token, true),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as CancelRunResponse
}

/**
 * Genera un UUID v4 válido para el `requestId` de cada lanzamiento manual (AD-4).
 * Usa `crypto.randomUUID()` cuando está disponible y respalda con RFC 4122 v4 sobre `crypto.getRandomValues`.
 */
export function generateRequestId(): string {
  const cryptoApi = globalThis.crypto
  if (cryptoApi && typeof cryptoApi.randomUUID === 'function') {
    return cryptoApi.randomUUID()
  }

  const bytes = new Uint8Array(16)
  if (cryptoApi && typeof cryptoApi.getRandomValues === 'function') {
    cryptoApi.getRandomValues(bytes)
  } else {
    for (let i = 0; i < bytes.length; i += 1) {
      bytes[i] = Math.floor(Math.random() * 256)
    }
  }

  // RFC 4122 versión 4 y variante 10xx.
  bytes[6] = (bytes[6] & 0x0f) | 0x40
  bytes[8] = (bytes[8] & 0x3f) | 0x80

  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

export async function submitManualEvent(
  token: string,
  url: string,
  requestId: string,
  signal?: AbortSignal,
): Promise<SubmitManualEventResponse> {
  const payload: SubmitManualEventRequest = { url, requestId }
  const response = await fetch('/api/events/manual', {
    method: 'POST',
    signal,
    headers: {
      Accept: 'application/json',
      'Content-Type': 'application/json',
      ...authHeaders(token, true),
    },
    body: JSON.stringify(payload),
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as SubmitManualEventResponse
}

export async function fetchEvent(
  token: string,
  eventId: string,
  signal?: AbortSignal,
): Promise<EventResponse> {
  const response = await fetch(`/api/events/${encodeURIComponent(eventId)}`, {
    signal,
    headers: {
      Accept: 'application/json',
      ...authHeaders(token),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as EventResponse
}

/**
 * Eventos ignorados recientes (FR-8): p. ej. un proyecto de Sentry sin Repositorio objetivo o un disparo no autorizado.
 */
export async function fetchIgnoredEvents(
  token: string,
  limit = 20,
  signal?: AbortSignal,
): Promise<IgnoredEventSummary[]> {
  const response = await fetch(`/api/events/ignored?limit=${encodeURIComponent(String(limit))}`, {
    signal,
    headers: {
      Accept: 'application/json',
      ...authHeaders(token),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as IgnoredEventSummary[]
}

export const SECRETS_SETTINGS_URL = '/api/settings/secrets'

/** Campo del cuerpo de `PUT /api/settings/secrets` de cada clave (camelCase, como `UpdateSecretsRequest`). */
export const SECRET_FIELDS: Record<PanelSecretId, keyof UpdateSecretsRequest> = {
  GitHubToken: 'gitHubToken',
  AnthropicApiKey: 'anthropicApiKey',
  OpenAIApiKey: 'openAIApiKey',
}

/**
 * Error de `PUT /api/settings/secrets` (400, 409, 422, 503): además del mensaje general trae, si el servidor los da,
 * los motivos por clave para mostrarlos junto a cada campo. Nunca contiene el valor de la clave.
 */
export class SecretsUpdateError extends ApiHttpError {
  readonly fieldErrors: Partial<Record<PanelSecretId, string>>

  constructor(status: number, message: string, fieldErrors: Partial<Record<PanelSecretId, string>>) {
    super(status, message)
    this.name = 'SecretsUpdateError'
    this.fieldErrors = fieldErrors
  }
}

/** Estado de las claves (configurada, origen y pista enmascarada; nunca el valor) y salud de la instancia (historia 8.1). */
export async function fetchSecretsSettings(token: string, signal?: AbortSignal): Promise<SecretsSettingsResponse> {
  const response = await fetch(SECRETS_SETTINGS_URL, {
    signal,
    headers: {
      Accept: 'application/json',
      ...authHeaders(token),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as SecretsSettingsResponse
}

/**
 * Comprueba y guarda las claves indicadas (todo o nada). Solo se envían las que llevan valor: el resto no cambia.
 * Devuelve el estado nuevo (con `checks`); un rechazo lanza `SecretsUpdateError` con los motivos por clave.
 */
export async function updateSecrets(
  token: string,
  request: Partial<UpdateSecretsRequest>,
  signal?: AbortSignal,
): Promise<SecretsSettingsResponse> {
  const body: Partial<UpdateSecretsRequest> = {}
  for (const field of Object.values(SECRET_FIELDS)) {
    const value = request[field]?.trim()
    if (value) {
      body[field] = value
    }
  }

  const response = await fetch(SECRETS_SETTINGS_URL, {
    method: 'PUT',
    signal,
    headers: {
      Accept: 'application/json',
      'Content-Type': 'application/json',
      ...authHeaders(token, true),
    },
    body: JSON.stringify(body),
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    let message = `Error HTTP ${response.status}`
    const fieldErrors: Partial<Record<PanelSecretId, string>> = {}
    try {
      const problem = (await response.json()) as ProblemDetails & { errors?: Record<string, unknown> }
      message = problem.detail?.trim() || problem.title?.trim() || message
      for (const [id, field] of Object.entries(SECRET_FIELDS) as [PanelSecretId, string][]) {
        const fieldMessage = problem.errors?.[field]
        if (typeof fieldMessage === 'string' && fieldMessage.trim()) {
          fieldErrors[id] = fieldMessage.trim()
        }
      }
    } catch {
      // Cuerpo no JSON.
    }
    throw new SecretsUpdateError(response.status, message, fieldErrors)
  }

  return (await response.json()) as SecretsSettingsResponse
}

// --- Conectar con GitHub y «Mis repos» (historia 9.1) -------------------------------------------

export const GITHUB_CONNECTION_URL = '/api/github/connection'
export const GITHUB_MANIFEST_URL = '/api/github/app/manifest'
export const GITHUB_APP_URL = '/api/github/app'
export const GITHUB_REPOSITORIES_URL = '/api/github/repositories'

async function authorizedJson<T>(token: string, url: string, init: RequestInit = {}): Promise<T> {
  const method = (init.method ?? 'GET').toUpperCase()
  const isMutating = method === 'POST' || method === 'PUT' || method === 'DELETE' || method === 'PATCH'
  const response = await fetch(url, {
    ...init,
    headers: {
      Accept: 'application/json',
      ...(init.body ? { 'Content-Type': 'application/json' } : {}),
      ...authHeaders(token, isMutating),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return (await response.json()) as T
}

/** Modo de credencial, origen del token, app conectada e instalaciones (nunca secretos). */
export function fetchGitHubConnection(token: string, signal?: AbortSignal): Promise<GitHubConnectionResponse> {
  return authorizedJson<GitHubConnectionResponse>(token, GITHUB_CONNECTION_URL, { signal })
}

/** Manifest de la app de esta instancia; `origin` es `window.location.origin` (el Host lo valida). */
export function createGitHubAppManifest(
  token: string,
  request: CreateGitHubAppManifestRequest,
  signal?: AbortSignal,
): Promise<GitHubAppManifestResponse> {
  const organization = request.organization?.trim() || null
  return authorizedJson<GitHubAppManifestResponse>(token, GITHUB_MANIFEST_URL, {
    method: 'POST',
    signal,
    body: JSON.stringify({ organization, origin: request.origin }),
  })
}

/** Olvida la app en esta instancia; devuelve la página de GitHub donde borrarla. */
export function disconnectGitHubApp(token: string, signal?: AbortSignal): Promise<GitHubAppDisconnectResponse> {
  return authorizedJson<GitHubAppDisconnectResponse>(token, GITHUB_APP_URL, { method: 'DELETE', signal })
}

export function fetchGitHubRepositories(token: string, signal?: AbortSignal): Promise<GitHubRepositoryResponse[]> {
  return authorizedJson<GitHubRepositoryResponse[]>(token, GITHUB_REPOSITORIES_URL, { signal })
}

export function fetchGitHubIssues(
  token: string,
  owner: string,
  repo: string,
  signal?: AbortSignal,
): Promise<GitHubIssueResponse[]> {
  return authorizedJson<GitHubIssueResponse[]>(
    token,
    `${GITHUB_REPOSITORIES_URL}/${encodeURIComponent(owner)}/${encodeURIComponent(repo)}/issues`,
    { signal },
  )
}

// --- Vigilar el CI y comprobaciones de PR (historia 9.4) -----------------------------------------

export const CI_WATCH_URL = '/api/ci'
export const PR_CHECKS_POLL_INTERVAL_MS = 60_000
export const PR_CHECKS_MAX_POLL_DURATION_MS = 2 * 60 * 60 * 1000

/** Resumen de vigilancia del CI: repos vigilados, fallos detectados y aviso de permisos si falta alguno. */
export function fetchCiWatchOverview(
  token: string,
  limit = 50,
  signal?: AbortSignal,
): Promise<CiWatchOverviewResponse> {
  return authorizedJson<CiWatchOverviewResponse>(
    token,
    `${CI_WATCH_URL}?limit=${encodeURIComponent(String(limit))}`,
    { signal },
  )
}

/** Activa o desactiva «Vigilar CI» sobre un repositorio (`PUT /api/ci/repositories/{owner}/{repo}`). */
export function setCiWatchedRepository(
  token: string,
  owner: string,
  repo: string,
  watched: boolean,
  signal?: AbortSignal,
): Promise<SetCiWatchedRepositoryResponse> {
  const body: SetCiWatchedRepositoryRequest = { watched }
  return authorizedJson<SetCiWatchedRepositoryResponse>(
    token,
    `${CI_WATCH_URL}/repositories/${encodeURIComponent(owner)}/${encodeURIComponent(repo)}`,
    {
      method: 'PUT',
      signal,
      body: JSON.stringify(body),
    },
  )
}

/** Estado combinado de las comprobaciones del commit de la PR publicada por una Ejecución (`GET /api/runs/{id}/checks`). */
export function fetchRunChecks(
  token: string,
  runId: string,
  signal?: AbortSignal,
): Promise<RunChecksResponse> {
  return authorizedJson<RunChecksResponse>(
    token,
    `/api/runs/${encodeURIComponent(runId)}/checks`,
    { signal },
  )
}

/** Lo mínimo de `document` que hace falta para enviar el formulario (inyectable en pruebas). */
export interface FormDocument {
  createElement(tagName: 'form' | 'input'): HTMLElement
  body: { appendChild(node: HTMLElement): unknown }
}

/**
 * Envía a GitHub el formulario `POST` del manifest flow (creado al vuelo): GitHub muestra «Create GitHub App» y vuelve
 * a `/api/github/app/callback` con el `code` y el `state`.
 */
export function submitManifestForm(postUrl: string, manifest: string, doc: FormDocument = document): void {
  if (!isSafeHttpUrl(postUrl)) {
    throw new Error('La dirección de GitHub no es válida.')
  }
  const form = doc.createElement('form') as HTMLFormElement
  form.method = 'post'
  form.action = postUrl
  form.style.display = 'none'
  const field = doc.createElement('input') as HTMLInputElement
  field.type = 'hidden'
  field.name = 'manifest'
  field.value = manifest
  form.appendChild(field)
  doc.body.appendChild(form)
  form.submit()
}

/** Mensajes de la vuelta desde GitHub (`/?github=…`). Códigos fijos del Host; nunca texto de GitHub. */
export const GITHUB_RETURN_MESSAGES: Record<string, string> = {
  connected: 'GitHub conectado. Ya puedes elegir un repo y lanzar trabajo desde «Lanzar trabajo».',
  state:
    'La conexión con GitHub ha caducado o ya se usó. Vuelve a pulsar «Conectar con GitHub» (tienes una hora para completarla).',
  exchange: 'GitHub no ha aceptado el registro de la app (el código caducó o ya se usó). Vuelve a intentarlo.',
  unavailable: 'GitHub no responde ahora mismo. Vuelve a intentarlo en unos minutos.',
  conflict: 'Ya hay una app de GitHub conectada en esta instancia. Desconéctala antes de crear otra.',
  storage: 'No se han podido guardar las credenciales en el directorio de datos: comprueba que admite escritura.',
  installation: 'Esa instalación no es de la app de esta instancia. Pulsa «Elegir repos» desde Configuración.',
  busy: 'GitHub se está comprobando ahora mismo. Espera unos segundos y recarga la página.',
  requested:
    'Has solicitado la instalación; un administrador de la organización tiene que aprobarla en GitHub. Cuando la apruebe, pulsa «Elegir repos» o recarga Configuración.',
}

/** Slug de app que el Host puede añadir (`&app=`) cuando la app quedó creada en GitHub pero no guardada aquí. */
const APP_SLUG_PATTERN = /^[a-z0-9-]{1,64}$/

/** Aviso para borrar en GitHub la app que ha quedado huérfana (tras `storage` o `conflict` en la vuelta). */
export function orphanAppAdvice(slug: string | null): string {
  const which = slug ? `la app «${slug}»` : 'la app que acabas de crear'
  return ` GitHub ya ha creado ${which}, pero esta instancia no la usa: bórrala en GitHub (Settings → Developer settings → GitHub Apps) para no dejarla huérfana.`
}

export interface GitHubReturnNotice {
  kind: 'success' | 'error'
  message: string
}

/** Interpreta `?github=connected` o `?github=error&reason=…`; `null` si la URL no viene de GitHub. */
export function describeGitHubReturn(search: string): GitHubReturnNotice | null {
  const params = new URLSearchParams(search)
  const github = params.get('github')
  if (github === 'connected') {
    return { kind: 'success', message: GITHUB_RETURN_MESSAGES.connected }
  }
  if (github === 'error') {
    const reason = params.get('reason') ?? ''
    const known = Object.prototype.hasOwnProperty.call(GITHUB_RETURN_MESSAGES, reason) && reason !== 'connected'
    let message = known ? GITHUB_RETURN_MESSAGES[reason] : 'No se ha podido conectar con GitHub. Vuelve a intentarlo.'
    if (reason === 'storage' || reason === 'conflict') {
      const slug = params.get('app')
      message += orphanAppAdvice(slug && APP_SLUG_PATTERN.test(slug) ? slug : null)
    }
    return { kind: reason === 'requested' ? 'success' : 'error', message }
  }
  return null
}

/** La URL sin `github` ni `reason` (para limpiarla con `history.replaceState`). */
export function stripGitHubReturnParams(href: string): string {
  const url = new URL(href)
  url.searchParams.delete('github')
  url.searchParams.delete('reason')
  url.searchParams.delete('app')
  return `${url.pathname}${url.search}${url.hash}`
}

/** Filtro del selector de repos: por nombre completo, sin distinguir mayúsculas. */
export function filterRepositories(
  repositories: readonly GitHubRepositoryResponse[],
  query: string,
): GitHubRepositoryResponse[] {
  const needle = query.trim().toLowerCase()
  return needle ? repositories.filter((r) => r.fullName.toLowerCase().includes(needle)) : [...repositories]
}

export type WaitForEventRunResult =
  | { kind: 'run'; runId: string }
  | { kind: 'ignored'; reason: string | null }
  | { kind: 'timeout' }

export interface WaitForEventRunOptions {
  pollIntervalMs?: number
  timeoutMs?: number
  signal?: AbortSignal
}

function createAbortError(): Error {
  const err = new Error('Operación cancelada.')
  err.name = 'AbortError'
  return err
}

function sleepWithAbort(ms: number, signal?: AbortSignal): Promise<void> {
  if (signal?.aborted) {
    return Promise.reject(createAbortError())
  }

  return new Promise<void>((resolve, reject) => {
    const onAbort = () => {
      clearTimeout(timer)
      signal?.removeEventListener('abort', onAbort)
      reject(createAbortError())
    }

    const timer = setTimeout(() => {
      signal?.removeEventListener('abort', onAbort)
      resolve()
    }, ms)

    signal?.addEventListener('abort', onAbort, { once: true })
  })
}

export async function waitForEventRun(
  token: string,
  eventId: string,
  options?: WaitForEventRunOptions,
): Promise<WaitForEventRunResult> {
  const pollIntervalMs = options?.pollIntervalMs ?? 300
  const timeoutMs = options?.timeoutMs ?? 15_000
  const signal = options?.signal

  if (signal?.aborted) {
    throw createAbortError()
  }

  const deadline = Date.now() + timeoutMs

  for (;;) {
    if (signal?.aborted) {
      throw createAbortError()
    }

    try {
      const event = await fetchEvent(token, eventId, signal)
      if (event.status === 'Ignored') {
        return { kind: 'ignored', reason: event.reason ?? null }
      }
      if (event.runId) {
        return { kind: 'run', runId: event.runId }
      }
    } catch (err) {
      if (err instanceof UnauthorizedError) {
        throw err
      }
      if (signal?.aborted || (err instanceof Error && err.name === 'AbortError')) {
        throw err
      }
      if (err instanceof ApiHttpError && err.status >= 400 && err.status < 500) {
        throw err
      }
      // Errores transitorios de red o 5xx: reintentar hasta agotar deadline.
    }

    const remaining = deadline - Date.now()
    if (remaining <= 0) {
      return { kind: 'timeout' }
    }

    await sleepWithAbort(Math.min(pollIntervalMs, remaining), signal)
  }
}

/**
 * Fusiona eventos por `seq` ascendente sin duplicados ni pérdida (AD-3).
 */
export function mergeRunEvents(existing: readonly RunEvent[], incoming: readonly RunEvent[]): RunEvent[] {
  if (incoming.length === 0) {
    return existing as RunEvent[]
  }

  const bySeq = new Map<number, RunEvent>()
  for (const ev of existing) {
    bySeq.set(ev.seq, ev)
  }
  for (const ev of incoming) {
    bySeq.set(ev.seq, ev)
  }

  return Array.from(bySeq.values()).sort((a, b) => a.seq - b.seq)
}

// --- Borrar y limpiar el historial (historia 10.2) -----------------------------------------------------------------
// Solo borra datos de CodeNetix: nunca cierra PRs ni borra ramas en GitHub.

/** Qué limpiar: lo terminado con más de 7 o 30 días, o todo lo terminado. */
export type CleanupScope = 7 | 30 | 'all'

/** Qué historial se limpia; fija la ruta de la API. */
export type HistoryKind = 'runs' | 'ignoredEvents' | 'ciFailures'

const HISTORY_ROUTES: Record<HistoryKind, string> = {
  runs: '/api/runs',
  ignoredEvents: '/api/events/ignored',
  ciFailures: '/api/ci/failures',
}

async function sendDelete(token: string, url: string, signal?: AbortSignal): Promise<Response> {
  const response = await fetch(url, {
    method: 'DELETE',
    signal,
    headers: {
      Accept: 'application/json',
      ...authHeaders(token, true),
    },
  })

  if (response.status === 401) {
    throw new UnauthorizedError()
  }

  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }

  return response
}

/** Borra un elemento del historial (`DELETE /api/runs/{id}`, `/api/events/ignored/{id}` o `/api/ci/failures/{id}`). */
export async function deleteHistoryItem(
  token: string,
  kind: HistoryKind,
  id: string,
  signal?: AbortSignal,
): Promise<void> {
  await sendDelete(token, `${HISTORY_ROUTES[kind]}/${encodeURIComponent(id)}`, signal)
}

/**
 * Limpieza masiva. Con `dryRun` no borra nada y devuelve cuántos se borrarían (para pedir confirmación);
 * sin él, devuelve cuántos ha borrado.
 */
export async function cleanHistory(
  token: string,
  kind: HistoryKind,
  scope: CleanupScope,
  dryRun: boolean,
  signal?: AbortSignal,
): Promise<number> {
  const params: string[] = []
  if (scope !== 'all') params.push(`olderThanDays=${scope}`)
  if (dryRun) params.push('dryRun=true')
  const query = params.length > 0 ? `?${params.join('&')}` : ''
  const response = await sendDelete(token, `${HISTORY_ROUTES[kind]}${query}`, signal)
  return ((await response.json()) as CleanupResponse).count
}

// --- Inicio de sesión con GitHub y control de acceso (historia 10.6) -------------------------------

export async function fetchAuthSession(signal?: AbortSignal): Promise<AuthSessionResponse> {
  const response = await fetch('/api/auth/session', {
    signal,
    headers: { Accept: 'application/json' },
  })
  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }
  const session = (await response.json()) as AuthSessionResponse
  setCsrfToken(session.csrfToken ?? null)
  return session
}

export async function logoutSession(token: string): Promise<void> {
  try {
    await fetch('/api/auth/logout', {
      method: 'POST',
      headers: {
        ...authHeaders(token, true),
      },
    })
  } finally {
    setCsrfToken(null)
  }
}

export function fetchAccessPolicy(token: string, signal?: AbortSignal): Promise<AccessPolicyResponse> {
  return authorizedJson<AccessPolicyResponse>(token, '/api/auth/access', { signal })
}

export function updateAccessPolicy(
  token: string,
  request: UpdateAccessPolicyRequest,
  signal?: AbortSignal,
): Promise<AccessPolicyResponse> {
  return authorizedJson<AccessPolicyResponse>(token, '/api/auth/access', {
    method: 'PUT',
    signal,
    body: JSON.stringify(request),
  })
}

export function describeAuthReturn(
  search: string,
  origin: string = typeof window !== 'undefined' ? window.location.origin : '',
): string | null {
  const params = new URLSearchParams(search)
  const auth = params.get('auth')
  if (!auth) return null
  if (auth === 'denied') {
    const owner = params.get('owner')?.trim()
    return owner
      ? `No tienes acceso a este CodeNetix. Pide acceso a ${owner}.`
      : 'No tienes acceso a este CodeNetix. Pide acceso a quien lo administra.'
  }
  const reason = params.get('reason')
  switch (reason) {
    case 'state':
      return 'El intento de inicio de sesión caducó o no es válido. Inténtalo de nuevo.'
    case 'exchange':
      return 'GitHub rechazó el código de acceso. Inténtalo de nuevo.'
    case 'unavailable':
      return 'GitHub no responde en este momento. Inténtalo de nuevo.'
    case 'callback':
      return `Tu GitHub App no tiene registrada la dirección de vuelta. En GitHub → Settings → Developer settings → GitHub Apps → tu App, añade como Callback URL: ${gitHubCallbackUrl(origin)}`
    case 'not_configured':
      return 'GitHub aún no está conectado: entra con el token la primera vez para conectarlo.'
    default:
      return 'No se pudo completar el inicio de sesión con GitHub.'
  }
}

export function stripAuthReturnParams(href: string): string {
  try {
    const url = new URL(href)
    url.searchParams.delete('auth')
    url.searchParams.delete('reason')
    url.searchParams.delete('owner')
    return url.pathname + url.search + url.hash
  } catch {
    return href
  }
}

// --- Asistente de primera vez y guarda de Redirect URI (historia 10.7) -----------------------------

export function fetchSetupStatus(token: string, signal?: AbortSignal): Promise<SetupStatusResponse> {
  return authorizedJson<SetupStatusResponse>(token, '/api/setup/status', { signal })
}

export function checkSetupProvider(
  token: string,
  request: SetupProviderCheckRequest,
  signal?: AbortSignal,
): Promise<SetupProviderCheckResponse> {
  return authorizedJson<SetupProviderCheckResponse>(token, '/api/setup/check-provider', {
    method: 'POST',
    signal,
    body: JSON.stringify(request),
  })
}

export function recreateGitHubAppManifest(
  token: string,
  request: CreateGitHubAppManifestRequest,
  signal?: AbortSignal,
): Promise<GitHubAppManifestResponse> {
  const organization = request.organization?.trim() || null
  const ownerLogin = request.ownerLogin?.trim().replace(/^@/, '') || null
  return authorizedJson<GitHubAppManifestResponse>(token, '/api/github/app/recreate', {
    method: 'POST',
    signal,
    body: JSON.stringify({ organization, origin: request.origin, ownerLogin }),
  })
}

export async function confirmGitHubRedirectUri(token: string, signal?: AbortSignal): Promise<void> {
  const response = await fetch('/api/auth/github/confirm-redirect-uri', {
    method: 'POST',
    signal,
    headers: {
      ...authHeaders(token, true),
    },
  })
  if (response.status === 401) {
    throw new UnauthorizedError()
  }
  if (!response.ok) {
    throw new ApiHttpError(response.status, await readProblemDetail(response))
  }
}

export function isSetupReturn(search: string): boolean {
  try {
    return new URLSearchParams(search).get('setup') === '1'
  } catch {
    return false
  }
}
