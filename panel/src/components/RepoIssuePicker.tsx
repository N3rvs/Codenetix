import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  ApiHttpError,
  fetchCiWatchOverview,
  fetchGitHubConnection,
  fetchGitHubIssues,
  fetchGitHubRepositories,
  filterRepositories,
  isSafeHttpUrl,
  setCiWatchedRepository,
  UnauthorizedError,
} from '../api/client'
import type { GitHubIssueResponse, GitHubRepositoryResponse } from '../api/generated'
import { chooseReposUrl } from './GitHubConnection'
import { TextInput } from './FormFields'
import { Loading } from './StatusBadge'

export const NO_REPOS_MESSAGE = 'La app no tiene repos todavía: elige cuáles puede usar.'
export const NO_ISSUES_MESSAGE = 'Este repo no tiene issues abiertas.'

type Loadable<T> = { kind: 'loading' } | { kind: 'ready'; value: T } | { kind: 'error'; message: string }

function normalizeRepoKey(fullName: string): string {
  return fullName.trim().toLowerCase()
}

export interface ExecuteToggleCiWatchParams {
  token: string
  owner: string
  repo: string
  watched: boolean
  signal?: AbortSignal
  onSavingChange: (saving: boolean) => void
  onError: (message: string | null) => void
  onSuccess: (fullName: string, watched: boolean) => void
  onLogout: (reason?: string) => void
}

/**
 * Cambia el estado de «Vigilar CI» de un repositorio mediante `PUT /api/ci/repositories/{owner}/{repo}`.
 * Expone el flujo asíncrono de carga/éxito/error para poder probarlo también sin DOM.
 */
export async function executeToggleCiWatch({
  token,
  owner,
  repo,
  watched,
  signal,
  onSavingChange,
  onError,
  onSuccess,
  onLogout,
}: ExecuteToggleCiWatchParams): Promise<void> {
  if (signal?.aborted) {
    return
  }

  onSavingChange(true)
  onError(null)

  try {
    const result = await setCiWatchedRepository(token, owner, repo, watched, signal)
    if (signal?.aborted) {
      return
    }
    onSuccess(result.fullName, result.watched)
  } catch (err: unknown) {
    if (signal?.aborted || (err instanceof Error && err.name === 'AbortError')) {
      return
    }
    if (err instanceof UnauthorizedError) {
      onLogout(err.message)
      return
    }
    onError(
      err instanceof Error
        ? err.message
        : `No se pudo actualizar «Vigilar CI» para ${owner}/${repo}.`,
    )
  } finally {
    if (!signal?.aborted) {
      onSavingChange(false)
    }
  }
}

export interface RepoIssuePickerProps {
  token: string
  /** Mientras se lanza un trabajo, los botones «Arreglar» se desactivan. */
  disabled?: boolean
  /** «Arreglar»: lanza el trabajo con la URL de la issue (el mismo flujo que «Pegar enlace»). */
  onFix: (issueUrl: string) => void
  onLogout: (reason?: string) => void
  /** Sin credenciales de GitHub (409): el modal pasa a «Pegar enlace». */
  onNoCredentials?: () => void
  /** Se invoca tras activar o desactivar «Vigilar CI» sobre un repositorio. */
  onWatchChanged?: (fullName: string, watched: boolean) => void
  /** Pruebas (SSR): datos ya cargados. */
  initialRepositories?: GitHubRepositoryResponse[]
  initialSelected?: string | null
  initialIssues?: GitHubIssueResponse[]
  initialChooseReposUrl?: string | null
  initialWatchedRepositories?: readonly string[]
  initialSavingRepositories?: readonly string[]
  initialWatchError?: string | null
}

/** «Mis repos» (historias 9.1 y 9.4): repo con búsqueda + interruptor «Vigilar CI» → issues abiertas → «Arreglar». */
export function RepoIssuePicker({
  token,
  disabled = false,
  onFix,
  onLogout,
  onNoCredentials,
  onWatchChanged,
  initialRepositories,
  initialSelected = null,
  initialIssues,
  initialChooseReposUrl = null,
  initialWatchedRepositories,
  initialSavingRepositories,
  initialWatchError = null,
}: RepoIssuePickerProps) {
  const [repositories, setRepositories] = useState<Loadable<GitHubRepositoryResponse[]>>(
    initialRepositories ? { kind: 'ready', value: initialRepositories } : { kind: 'loading' },
  )
  const [query, setQuery] = useState('')
  const [selected, setSelected] = useState<string | null>(initialSelected)
  const [issues, setIssues] = useState<Loadable<GitHubIssueResponse[]> | null>(
    initialIssues ? { kind: 'ready', value: initialIssues } : null,
  )
  const [reposUrl, setReposUrl] = useState<string | null>(initialChooseReposUrl)
  const [watchedRepos, setWatchedRepos] = useState<ReadonlySet<string>>(
    () => new Set((initialWatchedRepositories ?? []).map(normalizeRepoKey)),
  )
  const [savingRepos, setSavingRepos] = useState<ReadonlySet<string>>(
    () => new Set((initialSavingRepositories ?? []).map(normalizeRepoKey)),
  )
  const [watchError, setWatchError] = useState<string | null>(initialWatchError)
  const toggleAbortsRef = useRef<Map<string, AbortController>>(new Map())

  useEffect(() => {
    return () => {
      for (const controller of toggleAbortsRef.current.values()) {
        controller.abort()
      }
      toggleAbortsRef.current.clear()
    }
  }, [])

  useEffect(() => {
    if (initialRepositories) {
      return
    }
    const controller = new AbortController()
    const overviewPromise =
      initialWatchedRepositories !== undefined
        ? Promise.resolve(null)
        : fetchCiWatchOverview(token, 1, controller.signal).catch((err: unknown) => {
            if (controller.signal.aborted) return null
            if (err instanceof UnauthorizedError) {
              throw err
            }
            setWatchError(
              err instanceof Error
                ? err.message
                : 'No se pudo comprobar qué repos tienen activado «Vigilar CI».',
            )
            return null
          })

    Promise.all([fetchGitHubRepositories(token, controller.signal), overviewPromise])
      .then(([loaded, overview]) => {
        if (controller.signal.aborted) return
        if (overview) {
          setWatchedRepos(
            new Set(overview.watchedRepositories.map((r) => normalizeRepoKey(r.fullName))),
          )
        }
        setRepositories({ kind: 'ready', value: loaded })
        if (loaded.length === 0) {
          // Sin repos: el enlace «Elegir repos» de la app.
          fetchGitHubConnection(token, controller.signal)
            .then((connection) => {
              if (!controller.signal.aborted) setReposUrl(chooseReposUrl(connection))
            })
            .catch(() => undefined)
        }
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        if (err instanceof ApiHttpError && err.status === 409) {
          onNoCredentials?.()
        }
        setRepositories({
          kind: 'error',
          message: err instanceof Error ? err.message : 'No se han podido cargar tus repos.',
        })
      })
    return () => controller.abort()
  }, [token, initialRepositories, initialWatchedRepositories, onLogout, onNoCredentials])

  useEffect(() => {
    if (!selected || (initialIssues && selected === initialSelected)) {
      return
    }
    const [owner, repo] = selected.split('/')
    const controller = new AbortController()
    setIssues({ kind: 'loading' })
    fetchGitHubIssues(token, owner, repo, controller.signal)
      .then((loaded) => {
        if (!controller.signal.aborted) setIssues({ kind: 'ready', value: loaded })
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        setIssues({
          kind: 'error',
          message: err instanceof Error ? err.message : 'No se han podido cargar las issues.',
        })
      })
    return () => controller.abort()
  }, [token, selected, initialIssues, initialSelected, onLogout])

  const handleToggleWatch = useCallback(
    (repository: GitHubRepositoryResponse, nextWatched: boolean) => {
      const key = normalizeRepoKey(repository.fullName)
      if (savingRepos.has(key)) {
        return
      }

      toggleAbortsRef.current.get(key)?.abort()
      const controller = new AbortController()
      toggleAbortsRef.current.set(key, controller)

      void executeToggleCiWatch({
        token,
        owner: repository.owner,
        repo: repository.name,
        watched: nextWatched,
        signal: controller.signal,
        onSavingChange: (saving) => {
          setSavingRepos((prev) => {
            const next = new Set(prev)
            if (saving) {
              next.add(key)
            } else {
              next.delete(key)
            }
            return next
          })
        },
        onError: setWatchError,
        onSuccess: (fullName, savedWatched) => {
          const savedKey = normalizeRepoKey(fullName)
          setWatchedRepos((prev) => {
            const next = new Set(prev)
            if (savedWatched) {
              next.add(savedKey)
            } else {
              next.delete(savedKey)
            }
            return next
          })
          onWatchChanged?.(fullName, savedWatched)
        },
        onLogout,
      }).finally(() => {
        if (toggleAbortsRef.current.get(key) === controller) {
          toggleAbortsRef.current.delete(key)
        }
      })
    },
    [token, savingRepos, onWatchChanged, onLogout],
  )

  const visible = useMemo(
    () => (repositories.kind === 'ready' ? filterRepositories(repositories.value, query) : []),
    [repositories, query],
  )

  if (repositories.kind === 'loading') {
    return <Loading label="Cargando tus repos…" inline />
  }

  if (repositories.kind === 'error') {
    return (
      <div className="error-banner" role="alert">
        {repositories.message}
      </div>
    )
  }

  if (repositories.value.length === 0) {
    return (
      <div className="info-banner" role="status">
        {NO_REPOS_MESSAGE}{' '}
        {reposUrl ? (
          <a href={reposUrl} className="btn btn-sm">
            Elegir repos
          </a>
        ) : null}
      </div>
    )
  }

  return (
    <div className="repo-picker">
      <TextInput
        id="repo-picker-search"
        label="Repo"
        type="search"
        autoComplete="off"
        spellCheck={false}
        trimOnBlur={false}
        placeholder="Busca por nombre…"
        value={query}
        onValueChange={setQuery}
      />
      {watchError ? (
        <div className="error-banner" role="alert">
          {watchError}
        </div>
      ) : null}
      <ul className="repo-picker-list" role="listbox" aria-label="Tus repos">
        {visible.map((repository) => {
          const key = normalizeRepoKey(repository.fullName)
          const isWatched = watchedRepos.has(key)
          const isSaving = savingRepos.has(key)
          return (
            <li key={repository.fullName} className="repo-picker-item">
              <button
                type="button"
                role="option"
                aria-selected={selected === repository.fullName}
                className={selected === repository.fullName ? 'repo-option selected' : 'repo-option'}
                onClick={() => setSelected(repository.fullName)}
              >
                <span className="repo-option-name">{repository.fullName}</span>
                {repository.private ? <span className="pill">privado</span> : null}
              </button>
              <RepoWatchSwitch
                repository={repository}
                watched={isWatched}
                saving={isSaving}
                onToggle={handleToggleWatch}
              />
            </li>
          )
        })}
        {visible.length === 0 ? (
          <li className="history-list-empty">Ningún repo coincide con «{query.trim()}».</li>
        ) : null}
      </ul>

      {selected && issues ? (
        <div className="issue-picker" aria-live="polite">
          <h3>Issues abiertas de {selected}</h3>
          {issues.kind === 'loading' ? <Loading label="Cargando issues…" inline /> : null}
          {issues.kind === 'error' ? (
            <div className="error-banner" role="alert">
              {issues.message}
            </div>
          ) : null}
          {issues.kind === 'ready' && issues.value.length === 0 ? (
            <p className="modal-description">{NO_ISSUES_MESSAGE}</p>
          ) : null}
          {issues.kind === 'ready' && issues.value.length > 0 ? (
            <IssueList issues={issues.value} disabled={disabled} onFix={onFix} />
          ) : null}
        </div>
      ) : null}
    </div>
  )
}

/** Interruptor accesible «Vigilar CI» por repositorio (estado explícito en texto además del indicador visual). */
export function RepoWatchSwitch({
  repository,
  watched,
  saving,
  onToggle,
}: {
  repository: GitHubRepositoryResponse
  watched: boolean
  saving: boolean
  onToggle: (repository: GitHubRepositoryResponse, nextWatched: boolean) => void
}) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={watched}
      aria-busy={saving || undefined}
      aria-label={`Vigilar CI en ${repository.fullName}`}
      className={`ci-watch-switch${watched ? ' is-on' : ''}`}
      disabled={saving}
      onClick={() => onToggle(repository, !watched)}
    >
      <span className="ci-watch-switch-track" aria-hidden="true">
        <span className="ci-watch-switch-thumb" />
      </span>
      <span className="ci-watch-switch-text">
        Vigilar CI:{' '}
        <strong>{saving ? 'Guardando…' : watched ? 'Activado' : 'Apagado'}</strong>
      </span>
    </button>
  )
}

/** Issues abiertas con su botón «Arreglar» (sin estado: se puede probar sin DOM). */
export function IssueList({
  issues,
  disabled,
  onFix,
}: {
  issues: readonly GitHubIssueResponse[]
  disabled: boolean
  onFix: (issueUrl: string) => void
}) {
  return (
    <ul className="issue-list">
      {issues.map((issue) => (
        <li key={issue.number} className="issue-row">
          <div className="issue-row-text">
            <span className="run-short-id">#{issue.number}</span>{' '}
            {isSafeHttpUrl(issue.htmlUrl) ? (
              <a href={issue.htmlUrl} target="_blank" rel="noopener noreferrer">
                {issue.title}
              </a>
            ) : (
              issue.title
            )}
            {issue.labels.map((label) => (
              <span key={label} className="pill">
                {label}
              </span>
            ))}
          </div>
          <button
            type="button"
            className="btn btn-primary btn-sm"
            disabled={disabled || !isSafeHttpUrl(issue.htmlUrl)}
            onClick={() => onFix(issue.htmlUrl)}
          >
            Arreglar
          </button>
        </li>
      ))}
    </ul>
  )
}
