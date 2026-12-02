import { useEffect, useMemo, useState } from 'react'
import {
  ApiHttpError,
  fetchGitHubConnection,
  fetchGitHubIssues,
  fetchGitHubRepositories,
  filterRepositories,
  isSafeHttpUrl,
  UnauthorizedError,
} from '../api/client'
import type { GitHubIssueResponse, GitHubRepositoryResponse } from '../api/generated'
import { chooseReposUrl } from './GitHubConnection'

export const NO_REPOS_MESSAGE = 'La app no tiene repos todavía: elige cuáles puede usar.'
export const NO_ISSUES_MESSAGE = 'Este repo no tiene issues abiertas.'

type Loadable<T> = { kind: 'loading' } | { kind: 'ready'; value: T } | { kind: 'error'; message: string }

export interface RepoIssuePickerProps {
  token: string
  /** Mientras se lanza un trabajo, los botones «Arreglar» se desactivan. */
  disabled?: boolean
  /** «Arreglar»: lanza el trabajo con la URL de la issue (el mismo flujo que «Pegar enlace»). */
  onFix: (issueUrl: string) => void
  onLogout: (reason?: string) => void
  /** Sin credenciales de GitHub (409): el modal pasa a «Pegar enlace». */
  onNoCredentials?: () => void
  /** Pruebas (SSR): datos ya cargados. */
  initialRepositories?: GitHubRepositoryResponse[]
  initialSelected?: string | null
  initialIssues?: GitHubIssueResponse[]
  initialChooseReposUrl?: string | null
}

/** «Mis repos» (historia 9.1): repo con búsqueda → issues abiertas → «Arreglar». */
export function RepoIssuePicker({
  token,
  disabled = false,
  onFix,
  onLogout,
  onNoCredentials,
  initialRepositories,
  initialSelected = null,
  initialIssues,
  initialChooseReposUrl = null,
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

  useEffect(() => {
    if (initialRepositories) {
      return
    }
    const controller = new AbortController()
    fetchGitHubRepositories(token, controller.signal)
      .then((loaded) => {
        if (controller.signal.aborted) return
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
        setRepositories({ kind: 'error', message: err instanceof Error ? err.message : 'No se han podido cargar tus repos.' })
      })
    return () => controller.abort()
  }, [token, initialRepositories, onLogout, onNoCredentials])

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
        setIssues({ kind: 'error', message: err instanceof Error ? err.message : 'No se han podido cargar las issues.' })
      })
    return () => controller.abort()
  }, [token, selected, initialIssues, initialSelected, onLogout])

  const visible = useMemo(
    () => (repositories.kind === 'ready' ? filterRepositories(repositories.value, query) : []),
    [repositories, query],
  )

  if (repositories.kind === 'loading') {
    return <p className="modal-description">Cargando tus repos…</p>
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
      <label htmlFor="repo-picker-search">Repo</label>
      <input
        id="repo-picker-search"
        type="search"
        autoComplete="off"
        spellCheck={false}
        placeholder="Busca por nombre…"
        value={query}
        onChange={(e) => setQuery(e.target.value)}
      />
      <ul className="repo-picker-list" role="listbox" aria-label="Tus repos">
        {visible.map((repository) => (
          <li key={repository.fullName}>
            <button
              type="button"
              role="option"
              aria-selected={selected === repository.fullName}
              className={selected === repository.fullName ? 'repo-option selected' : 'repo-option'}
              onClick={() => setSelected(repository.fullName)}
            >
              {repository.fullName}
              {repository.private ? <span className="pill">privado</span> : null}
            </button>
          </li>
        ))}
        {visible.length === 0 ? <li className="history-list-empty">Ningún repo coincide con «{query.trim()}».</li> : null}
      </ul>

      {selected && issues ? (
        <div className="issue-picker" aria-live="polite">
          <h3>Issues abiertas de {selected}</h3>
          {issues.kind === 'loading' ? <p className="modal-description">Cargando issues…</p> : null}
          {issues.kind === 'error' ? (
            <div className="error-banner" role="alert">
              {issues.message}
            </div>
          ) : null}
          {issues.kind === 'ready' && issues.value.length === 0 ? <p className="modal-description">{NO_ISSUES_MESSAGE}</p> : null}
          {issues.kind === 'ready' && issues.value.length > 0 ? (
            <IssueList issues={issues.value} disabled={disabled} onFix={onFix} />
          ) : null}
        </div>
      ) : null}
    </div>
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
