import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { HubConnectionBuilder, HubConnectionState, LogLevel } from '@microsoft/signalr'
import {
  Background,
  Controls,
  Handle,
  Position,
  ReactFlow,
  type NodeProps,
} from '@xyflow/react'
import {
  cancelRun,
  clearStoredToken,
  confirmGitHubRedirectUri,
  COOKIE_SESSION_TOKEN,
  deleteHistoryItem,
  readCsrfCookie,
  describeAuthReturn,
  describeGitHubReturn,
  fetchAuthSession,
  fetchHealth,
  fetchRunDetail,
  fetchRunEvents,
  fetchRuns,
  isRunCancellable,
  isSafeHttpUrl,
  loadStoredToken,
  logoutSession,
  mergeRunEvents,
  stripAuthReturnParams,
  stripGitHubReturnParams,
  UnauthorizedError,
  type GitHubReturnNotice,
  type HealthInfo,
} from './api/client'
import type { AuthUserResponse, RunEvent, RunSummary } from './api/generated'
import {
  buildPipelineGraph,
  deriveCurrentState,
  STATE_LABELS,
  type PipelineFlowNode,
} from './graph/buildPipelineGraph'
import { EmptyState, Icon, isRunFinished, Loading, RunStatusBadge, type IconName } from './components/StatusBadge'
import { BrandMark } from './components/BrandMark'
import { DiagnosticScreen } from './components/DiagnosticScreen'
import { LoginScreen } from './components/LoginScreen'
import { SetupWizard } from './components/SetupWizard'
import { LiveTerminal } from './components/LiveTerminal'
import { LaunchWorkModal } from './components/LaunchWorkModal'
import { CiWatchView } from './components/CiWatchView'
import { CleanupButton, DeleteItemButton, RUNS_NOUN } from './components/HistoryCleanup'
import { RunHistoryView } from './components/RunHistoryView'
import { healthFromSettings, SecretsSettings } from './components/SecretsSettings'
import {
  formatCostDisplay,
  formatFailureReasonLabel,
  formatRunTitle,
  formatShortDateTime,
  getRunOrigin,
  RUN_ORIGIN_LABELS,
} from './history/runMetrics'
import { selectDefaultNodeId, type TerminalScopeMode } from './terminal/stageOutput'
import {
  applyTheme,
  loadThemePreference,
  resolveTheme,
  saveThemePreference,
  type ThemeMode,
  type ThemePreference,
} from './theme'

const exampleCommand = 'docker exec codenetix codenetix fix <url-de-issue>'
const STAGE_ICONS: Record<string, IconName> = {
  pending: 'clock',
  active: 'spinner',
  completed: 'check',
  failed: 'x',
  cancelled: 'ban',
}
const retryDelayMs = 2000

type HealthViewState =
  | { kind: 'loading' }
  | { kind: 'error' }
  | { kind: 'health'; health: HealthInfo }

type HubStatus = 'disconnected' | 'connecting' | 'connected' | 'reconnecting'

type PanelTab = 'live' | 'history' | 'ci'

function isHubUnauthorizedError(err: unknown): boolean {
  if (!err) return false
  if (typeof err === 'object' && 'statusCode' in err && (err as { statusCode?: unknown }).statusCode === 401) {
    return true
  }
  const text = err instanceof Error ? err.message : String(err)
  return /\b401\b|unauthorized/i.test(text)
}

function computeLastContiguousSeq(sortedEvents: readonly RunEvent[]): number {
  let contiguous = 0
  for (const ev of sortedEvents) {
    if (ev.seq === contiguous + 1) {
      contiguous = ev.seq
    } else if (ev.seq > contiguous + 1) {
      break
    }
  }
  return contiguous
}

function StageNode({ data }: NodeProps<PipelineFlowNode>) {
  return (
    <div
      className={`stage-node stage-node--${data.status}${data.selected ? ' stage-node--selected' : ''}`}
      data-selected={data.selected ? 'true' : 'false'}
    >
      <Handle type="target" position={Position.Left} style={{ background: 'var(--border-strong)' }} />
      <div className="stage-node-head">
        <span className="stage-node-title">
          <Icon name={STAGE_ICONS[data.status] ?? 'clock'} size={13} />
          {data.label}
        </span>
        {data.badge ? <span className="stage-node-badge">{data.badge}</span> : null}
      </div>
      {data.subtitle ? <div className="stage-node-subtitle">{data.subtitle}</div> : null}
      <Handle type="source" position={Position.Right} style={{ background: 'var(--border-strong)' }} />
    </div>
  )
}

const nodeTypes = { stage: StageNode }

function summarizeEvent(ev: RunEvent): string {
  switch (ev.type) {
    case 'RunCreated':
      return ev.objectKey
    case 'StateChanged':
      return `${ev.from ?? 'Inicio'} → ${ev.to}${ev.failureReason ? ` (${ev.failureReason})` : ''}`
    case 'RepositoryPrepared':
      return `BaseSha ${ev.baseSha.slice(0, 8)}`
    case 'RepoConfigResolved':
      return `Origen: ${ev.source}`
    case 'SpecGenerated':
      return `${ev.model} (${ev.attempts} intento/s)`
    case 'AnalystOutputRejected':
      return `Intento ${ev.attempt}: ${ev.error}`
    case 'AnalysisRejected':
      return `${ev.category} (${ev.model})`
    case 'SentryContextAttached':
      return `Sentry ${ev.sentryIssueId}: ${ev.frames} marcos, ${ev.breadcrumbs} migas${ev.truncated ? ' (recortado)' : ''}`
    case 'SentryContextUnavailable':
      return `Sin contexto de Sentry: ${ev.reason}`
    case 'CiFailureContextAttached':
      return `CI ${ev.workflow} (#${ev.workflowRunId}): ${ev.jobs} trabajo/s${ev.truncated ? ' (recortado)' : ''}`
    case 'CiFailureContextUnavailable':
      return `Sin registro de CI: ${ev.reason}`
    case 'ProjectProfileResolved':
      return `Perfil ${ev.profile} (${ev.origin === 'config' ? 'codenetix.yml' : 'detectado'}): ${ev.test}${ev.testsCounted ? '' : ' · pruebas sin contar'}`
    case 'SandboxCreated':
      return ev.image
    case 'SandboxReleased':
      return 'Sandbox liberado'
    case 'CodingAttemptFailed':
      return `Intento ${ev.attempt}: ${ev.reason}`
    case 'ReviewerOutputRejected':
      return `R${ev.round} ${ev.reviewer}: ${ev.error}`
    case 'VerdictRecorded':
      return `R${ev.round} ${ev.reviewer} → ${ev.decision} (${ev.findingCount} hallazgos)`
    case 'RiskClassified':
      return `${ev.riskClass} · ${ev.diffLines} líneas`
    case 'PullRequestOpened':
      return `PR #${ev.number} (${ev.branch})`
    case 'IssueCommented':
      return `${ev.kind}: ${ev.commentUrl}`
    case 'NotificationFailed':
      return `${ev.kind}: ${ev.error}`
    case 'TokensConsumed':
      return `${ev.role} · ${ev.inputTokens} in / ${ev.outputTokens} out`
    case 'EgressBlocked':
      return `${ev.target}: ${ev.reason}`
    case 'OutputAppended':
      return ev.text.trim() || '(salida vacía)'
    case 'OutputTruncated':
      return `Salida truncada (${ev.maxBytes ?? 0} bytes)`
  }
}

function formatTime(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return ''
  return date.toLocaleTimeString('es-ES', { hour12: false })
}

/** Menú «Más»: lo poco habitual (configuración, tema, cerrar sesión) fuera de la vista principal. */
function MoreMenu({
  theme,
  hasGitHubSession,
  onToggleTheme,
  onSettings,
  onChangeToken,
}: {
  theme: ThemeMode
  hasGitHubSession: boolean
  onToggleTheme: () => void
  onSettings: () => void
  onChangeToken: () => void
}) {
  const [open, setOpen] = useState(false)
  const rootRef = useRef<HTMLDivElement | null>(null)

  useEffect(() => {
    if (!open) return
    const onPointerDown = (event: MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(event.target as Node)) setOpen(false)
    }
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setOpen(false)
    }
    document.addEventListener('mousedown', onPointerDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onPointerDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [open])

  return (
    <div className="menu" ref={rootRef}>
      <button
        type="button"
        className="btn btn-ghost btn-icon"
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label="Más opciones"
        onClick={() => setOpen((v) => !v)}
      >
        <Icon name="more" size={16} />
      </button>
      {open ? (
        <div className="menu-list" role="menu">
          <button
            type="button"
            role="menuitem"
            className="menu-item"
            onClick={() => {
              setOpen(false)
              onSettings()
            }}
          >
            Configuración
          </button>
          <button
            type="button"
            role="menuitem"
            className="menu-item"
            onClick={() => {
              setOpen(false)
              onToggleTheme()
            }}
          >
            <Icon name={theme === 'dark' ? 'sun' : 'moon'} size={14} />
            {theme === 'dark' ? 'Modo crema (claro)' : 'Modo espresso (oscuro)'}
          </button>
          <button
            type="button"
            role="menuitem"
            className="menu-item"
            onClick={() => {
              setOpen(false)
              onChangeToken()
            }}
          >
            {hasGitHubSession ? 'Cerrar sesión' : 'Cambiar token'}
          </button>
        </div>
      ) : null}
    </div>
  )
}

function LivePanel({
  token,
  authUser,
  initialRuns,
  initialLaunchOpen = false,
  onLogout,
  onHealthChange,
}: {
  token: string
  authUser: AuthUserResponse | null
  initialRuns: RunSummary[] | null
  initialLaunchOpen?: boolean
  onLogout: (reason?: string) => void
  /** Tras guardar claves desde «Configuración»: el estado de salud que devuelve el servidor. */
  onHealthChange: (health: HealthInfo) => void
}) {
  const [activeTab, setActiveTab] = useState<PanelTab>('live')
  const [runs, setRuns] = useState<RunSummary[]>(initialRuns ?? [])
  const [historyRuns, setHistoryRuns] = useState<RunSummary[]>(initialRuns ?? [])
  const [loadingHistoryRuns, setLoadingHistoryRuns] = useState(false)
  const [historyError, setHistoryError] = useState<string | null>(null)
  const [selectedRunId, setSelectedRunId] = useState<string | null>(initialRuns?.[0]?.runId ?? null)
  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null)
  const [hasManualNodeSelection, setHasManualNodeSelection] = useState(false)
  const [terminalScopeMode, setTerminalScopeMode] = useState<TerminalScopeMode>('node')
  const [events, setEvents] = useState<RunEvent[]>([])
  const [hubStatus, setHubStatus] = useState<HubStatus>('connecting')
  const [reconnectAttempt, setReconnectAttempt] = useState(0)
  const [errorMessage, setErrorMessage] = useState<string | null>(null)
  const [loadingRuns, setLoadingRuns] = useState(initialRuns === null)
  const [cancellingRunIds, setCancellingRunIds] = useState<ReadonlySet<string>>(() => new Set())
  const [launchModalOpen, setLaunchModalOpen] = useState(initialLaunchOpen)
  const [ciReloadTick, setCiReloadTick] = useState(0)
  const [settingsOpen, setSettingsOpen] = useState(false)
  const [inspectorOpen, setInspectorOpen] = useState(true)
  const [themePreference, setThemePreference] = useState<ThemePreference>(() => loadThemePreference())
  const [effectiveTheme, setEffectiveTheme] = useState<ThemeMode>(() => applyTheme(loadThemePreference()))

  useEffect(() => {
    setEffectiveTheme(applyTheme(themePreference))
    if (themePreference !== 'system' || typeof window.matchMedia !== 'function') {
      return
    }
    const media = window.matchMedia('(prefers-color-scheme: dark)')
    const onChange = () => setEffectiveTheme(resolveTheme('system'))
    media.addEventListener?.('change', onChange)
    return () => media.removeEventListener?.('change', onChange)
  }, [themePreference])

  const handleToggleTheme = useCallback(() => {
    const next: ThemeMode = effectiveTheme === 'dark' ? 'light' : 'dark'
    setThemePreference(next)
    setEffectiveTheme(saveThemePreference(next))
  }, [effectiveTheme])
  const handleCloseSettings = useCallback(() => setSettingsOpen(false), [])
  const handleCiWatchChanged = useCallback(() => setCiReloadTick((n) => n + 1), [])
  const handleOpenRepoPicker = useCallback(() => setLaunchModalOpen(true), [])

  const lastContiguousSeqRef = useRef<number>(0)
  const selectedRunIdRef = useRef<string | null>(selectedRunId)
  selectedRunIdRef.current = selectedRunId
  const runsAbortRef = useRef<AbortController | null>(null)
  const historyAbortRef = useRef<AbortController | null>(null)
  const costRefreshAbortRef = useRef<AbortController | null>(null)
  const costRefreshTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  const cancelPendingCostRefresh = useCallback(() => {
    if (costRefreshTimerRef.current !== null) {
      clearTimeout(costRefreshTimerRef.current)
      costRefreshTimerRef.current = null
    }
    costRefreshAbortRef.current?.abort()
    costRefreshAbortRef.current = null
  }, [])

  const scheduleCostRefresh = useCallback(
    (runId: string) => {
      if (costRefreshTimerRef.current !== null) {
        clearTimeout(costRefreshTimerRef.current)
      }
      costRefreshTimerRef.current = setTimeout(() => {
        costRefreshTimerRef.current = null
        costRefreshAbortRef.current?.abort()
        const controller = new AbortController()
        costRefreshAbortRef.current = controller

        void fetchRunDetail(token, runId, controller.signal)
          .then((detail) => {
            if (controller.signal.aborted || selectedRunIdRef.current !== runId) {
              return
            }
            setRuns((prev) =>
              prev.map((r) => (r.runId === runId ? { ...r, cost: detail.cost ?? null } : r)),
            )
          })
          .catch((err: unknown) => {
            if (controller.signal.aborted) {
              return
            }
            if (err instanceof UnauthorizedError) {
              onLogout(err.message)
            }
          })
      }, 300)
    },
    [token, onLogout],
  )

  useEffect(() => {
    return () => {
      cancelPendingCostRefresh()
    }
  }, [cancelPendingCostRefresh])

  const syncRunStateFromEvents = useCallback((runId: string, incomingEvents: readonly RunEvent[]) => {
    let lastChange: Extract<RunEvent, { type: 'StateChanged' }> | null = null
    for (const ev of incomingEvents) {
      if (ev.type === 'StateChanged' && ev.runId === runId) {
        if (!lastChange || ev.seq >= lastChange.seq) {
          lastChange = ev
        }
      }
    }

    if (!lastChange) {
      return
    }

    const change = lastChange
    setRuns((prev) =>
      prev.map((r) =>
        r.runId === runId
          ? {
              ...r,
              state: change.to,
              failureReason: change.failureReason ?? r.failureReason,
              failureDetail: change.detail ?? r.failureDetail,
              updatedAt: change.at,
            }
          : r,
      ),
    )
  }, [])

  const refreshRuns = useCallback(async (preferredRunId?: string) => {
    runsAbortRef.current?.abort()
    const controller = new AbortController()
    runsAbortRef.current = controller

    setLoadingRuns(true)
    try {
      let list = await fetchRuns(token, 50, controller.signal)
      if (controller.signal.aborted) {
        return
      }

      if (preferredRunId && !list.some((r) => r.runId === preferredRunId)) {
        try {
          const detail = await fetchRunDetail(token, preferredRunId, controller.signal)
          if (controller.signal.aborted) {
            return
          }
          const summary: RunSummary = {
            runId: detail.runId,
            shortId: detail.shortId,
            state: detail.state,
            failureReason: detail.failureReason,
            failureDetail: detail.failureDetail,
            eventId: detail.eventId,
            objectKey: detail.objectKey,
            createdAt: detail.createdAt,
            updatedAt: detail.updatedAt,
            cost: detail.cost ?? null,
          }
          list = [summary, ...list]
        } catch (detailErr) {
          if (controller.signal.aborted) {
            return
          }
          if (detailErr instanceof UnauthorizedError) {
            throw detailErr
          }
        }
      }

      setRuns(list)
      setErrorMessage(null)
      setSelectedRunId((current) => {
        if (preferredRunId && list.some((r) => r.runId === preferredRunId)) {
          return preferredRunId
        }
        if (current && list.some((r) => r.runId === current)) {
          return current
        }
        return preferredRunId ?? list[0]?.runId ?? null
      })
    } catch (err) {
      if (controller.signal.aborted) {
        return
      }
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
      } else {
        setErrorMessage(err instanceof Error ? err.message : 'Error al cargar las Ejecuciones.')
      }
    } finally {
      if (!controller.signal.aborted) {
        setLoadingRuns(false)
      }
    }
  }, [token, onLogout])

  const refreshHistoryRuns = useCallback(async () => {
    historyAbortRef.current?.abort()
    const controller = new AbortController()
    historyAbortRef.current = controller

    setLoadingHistoryRuns(true)
    try {
      const list = await fetchRuns(token, 200, controller.signal)
      if (controller.signal.aborted) {
        return
      }
      setHistoryRuns(list)
      setHistoryError(null)
    } catch (err) {
      if (controller.signal.aborted) {
        return
      }
      if (err instanceof UnauthorizedError) {
        onLogout(err.message)
      } else {
        setHistoryError(
          err instanceof Error ? err.message : 'Error al cargar el historial de Ejecuciones.',
        )
      }
    } finally {
      if (!controller.signal.aborted) {
        setLoadingHistoryRuns(false)
      }
    }
  }, [token, onLogout])

  useEffect(() => {
    if (initialRuns === null) {
      void refreshRuns()
    }
    return () => {
      runsAbortRef.current?.abort()
      runsAbortRef.current = null
    }
  }, [initialRuns, refreshRuns])

  useEffect(() => {
    if (activeTab !== 'history') {
      return
    }
    void refreshHistoryRuns()
    return () => {
      historyAbortRef.current?.abort()
      historyAbortRef.current = null
    }
  }, [activeTab, refreshHistoryRuns])

  const handleCloseLaunchModal = useCallback(() => {
    setLaunchModalOpen(false)
  }, [])

  const handleRefreshRunsFromModal = useCallback(() => {
    void refreshRuns()
  }, [refreshRuns])

  const handleRunLaunched = useCallback(
    (runId: string) => {
      setLaunchModalOpen(false)
      if (runId !== selectedRunIdRef.current) {
        setEvents([])
        setSelectedNodeId(null)
        setHasManualNodeSelection(false)
        lastContiguousSeqRef.current = 0
        setSelectedRunId(runId)
      }
      setActiveTab('live')
      void refreshRuns(runId)
    },
    [refreshRuns],
  )

  const handleDeleteLiveRun = useCallback(
    async (runId: string) => {
      try {
        await deleteHistoryItem(token, 'runs', runId)
        setRuns((prev) => {
          const next = prev.filter((r) => r.runId !== runId)
          if (selectedRunIdRef.current === runId) {
            setEvents([])
            setSelectedNodeId(null)
            setHasManualNodeSelection(false)
            lastContiguousSeqRef.current = 0
            setSelectedRunId(next[0]?.runId ?? null)
          }
          return next
        })
        setHistoryRuns((prev) => prev.filter((r) => r.runId !== runId))
      } catch (err) {
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
          return
        }
        throw err
      }
    },
    [token, onLogout],
  )

  const handleOpenLiveFromHistory = useCallback(
    (runId: string) => {
      const fromHistory = historyRuns.find((r) => r.runId === runId)
      if (fromHistory) {
        setRuns((prev) =>
          prev.some((r) => r.runId === runId)
            ? prev.map((r) => (r.runId === runId ? fromHistory : r))
            : [fromHistory, ...prev],
        )
      }
      if (runId !== selectedRunIdRef.current) {
        setEvents([])
        setSelectedNodeId(null)
        setHasManualNodeSelection(false)
        lastContiguousSeqRef.current = 0
        setSelectedRunId(runId)
      }
      setActiveTab('live')
    },
    [historyRuns],
  )

  const catchUpEvents = useCallback(
    async (runId: string, afterSeq: number, signal?: AbortSignal) => {
      try {
        const fetched = await fetchRunEvents(token, runId, afterSeq, signal)
        if (signal?.aborted || selectedRunIdRef.current !== runId) {
          return
        }
        setEvents((prev) => {
          const merged = mergeRunEvents(prev, fetched)
          lastContiguousSeqRef.current = computeLastContiguousSeq(merged)
          return merged
        })
        syncRunStateFromEvents(runId, fetched)
        if (fetched.some((ev) => ev.type === 'TokensConsumed')) {
          scheduleCostRefresh(runId)
        }
      } catch (err) {
        if (signal?.aborted || selectedRunIdRef.current !== runId) {
          return
        }
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
        } else {
          setErrorMessage(err instanceof Error ? err.message : 'Error al recuperar eventos.')
        }
      }
    },
    [token, onLogout, syncRunStateFromEvents, scheduleCostRefresh],
  )

  // Carga inicial de eventos al cambiar de Ejecución seleccionada.
  useEffect(() => {
    setEvents([])
    setSelectedNodeId(null)
    setHasManualNodeSelection(false)
    lastContiguousSeqRef.current = 0
    if (!selectedRunId) {
      return
    }
    const controller = new AbortController()
    void catchUpEvents(selectedRunId, 0, controller.signal)
      return () => {
      controller.abort()
      cancelPendingCostRefresh()
    }
  }, [selectedRunId, catchUpEvents, cancelPendingCostRefresh])

  // Conexión SignalR a /hubs/runs con reconexión automática y reanudación por afterSeq.
  useEffect(() => {
    if (activeTab !== 'live' || !selectedRunId) {
      setHubStatus('disconnected')
      return
    }

    let cancelled = false
    const builder = new HubConnectionBuilder()
    const connection = (
      token === COOKIE_SESSION_TOKEN
        ? builder.withUrl('/hubs/runs', {
            // El negotiate es un POST: en modo cookie lleva el token anti-CSRF.
            headers: ((): Record<string, string> => {
              const csrf = readCsrfCookie()
              return csrf ? { 'X-CSRF-Token': csrf } : {}
            })(),
          })
        :builder.withUrl('/hubs/runs', { accessTokenFactory: () => token })
    )
      .withAutomaticReconnect()
      .configureLogging(LogLevel.Warning)
      .build()

    connection.on('RunEvent', (incoming: RunEvent) => {
      if (cancelled || incoming.runId !== selectedRunId) {
        return
      }

      const previousContiguous = lastContiguousSeqRef.current
      setEvents((prev) => {
        const merged = mergeRunEvents(prev, [incoming])
        lastContiguousSeqRef.current = computeLastContiguousSeq(merged)
        return merged
      })
      syncRunStateFromEvents(selectedRunId, [incoming])

      // Si se detecta un hueco respecto al último seq contiguo, recuperar eventos perdidos vía HTTP.
      if (incoming.seq > previousContiguous + 1) {
        void catchUpEvents(selectedRunId, previousContiguous)
      }

      if (incoming.type === 'TokensConsumed') {
        scheduleCostRefresh(selectedRunId)
      }
    })

    connection.onreconnecting(() => {
      if (!cancelled) {
        setHubStatus('reconnecting')
      }
    })

    connection.onreconnected(() => {
      if (cancelled) return
      void connection
        .invoke('SubscribeRun', selectedRunId)
        .then(async () => {
          if (cancelled) return
          setHubStatus('connected')
          setErrorMessage(null)
          await catchUpEvents(selectedRunId, lastContiguousSeqRef.current)
        })
        .catch((err: unknown) => {
          if (cancelled) return
          if (isHubUnauthorizedError(err)) {
            onLogout('Tu sesión ha caducado o el admin-token ya no es válido.')
            return
          }
          setHubStatus('disconnected')
          setErrorMessage('No se pudo reanudar la suscripción en vivo tras reconectar.')
        })
    })

    connection.onclose((err) => {
      if (cancelled) return
      if (isHubUnauthorizedError(err)) {
        onLogout('Tu sesión ha caducado o el admin-token ya no es válido.')
        return
      }
      setHubStatus('disconnected')
    })

    setHubStatus('connecting')
    void connection
      .start()
      .then(async () => {
        if (cancelled) return
        await connection.invoke('SubscribeRun', selectedRunId)
        if (!cancelled) {
          setHubStatus('connected')
          setErrorMessage(null)
          // Recuperar cualquier evento emitido entre la carga HTTP inicial y SubscribeRun.
          await catchUpEvents(selectedRunId, lastContiguousSeqRef.current)
        }
      })
      .catch((err: unknown) => {
        if (cancelled) return
        if (isHubUnauthorizedError(err)) {
          onLogout('Tu sesión ha caducado o el admin-token ya no es válido.')
          return
        }
        setHubStatus('disconnected')
      })

    return () => {
      cancelled = true
      if (connection.state === HubConnectionState.Connected) {
        void connection
          .invoke('UnsubscribeRun', selectedRunId)
          .catch(() => undefined)
          .finally(() => {
            void connection.stop().catch(() => undefined)
          })
      } else {
        void connection.stop().catch(() => undefined)
      }
    }
  }, [activeTab, token, selectedRunId, reconnectAttempt, catchUpEvents, syncRunStateFromEvents, scheduleCostRefresh, onLogout])

  const selectedRun = useMemo(
    () => runs.find((r) => r.runId === selectedRunId) ?? null,
    [runs, selectedRunId],
  )

  const runEvents = useMemo(
    () => (selectedRunId ? events.filter((e) => e.runId === selectedRunId) : []),
    [events, selectedRunId],
  )

  const liveRunInfo = useMemo(
    () => (selectedRun ? deriveCurrentState(selectedRun, runEvents) : null),
    [selectedRun, runEvents],
  )

  const baseGraph = useMemo(
    () => (selectedRun ? buildPipelineGraph(selectedRun, runEvents) : { nodes: [], edges: [] }),
    [selectedRun, runEvents],
  )

  const effectiveSelectedNodeId = useMemo(() => {
    if (
      hasManualNodeSelection &&
      selectedNodeId &&
      baseGraph.nodes.some((n) => n.id === selectedNodeId)
    ) {
      return selectedNodeId
    }
    return selectDefaultNodeId(baseGraph.nodes, runEvents)
  }, [hasManualNodeSelection, selectedNodeId, baseGraph.nodes, runEvents])

  const graph = useMemo(
    () => ({
      edges: baseGraph.edges,
      nodes: baseGraph.nodes.map((node) => {
        const isSelected = effectiveSelectedNodeId !== null && node.id === effectiveSelectedNodeId
        return {
          ...node,
          selected: isSelected,
          data: {
            ...node.data,
            selected: isSelected,
          },
        }
      }),
    }),
    [baseGraph, effectiveSelectedNodeId],
  )

  const selectedNodeLabel = useMemo(() => {
    const match = graph.nodes.find((n) => n.id === effectiveSelectedNodeId)
    return match?.data.label ?? 'Sin nodo'
  }, [graph.nodes, effectiveSelectedNodeId])

  const handleCancelLiveRun = useCallback(
    async (runId: string) => {
      setCancellingRunIds((prev) => {
        const next = new Set(prev)
        next.add(runId)
        return next
      })
      if (selectedRunIdRef.current === runId) {
        setErrorMessage(null)
      }
      try {
        const result = await cancelRun(token, runId)
        setRuns((prev) =>
          prev.map((r) => {
            if (r.runId !== runId) {
              return r
            }
            const alreadyTerminal =
              r.state === 'PullRequestCreated' || r.state === 'Failed' || r.state === 'Cancelled'
            const nextTerminal =
              result.state === 'PullRequestCreated' ||
              result.state === 'Failed' ||
              result.state === 'Cancelled'
            if (alreadyTerminal && !nextTerminal) {
              return r
            }
            return { ...r, state: result.state }
          }),
        )
        if (selectedRunIdRef.current === runId) {
          void catchUpEvents(runId, lastContiguousSeqRef.current)
        }
      } catch (err) {
        if (err instanceof UnauthorizedError) {
          onLogout(err.message)
        } else if (selectedRunIdRef.current === runId) {
          setErrorMessage(
            err instanceof Error ? err.message : 'No se pudo cancelar la Ejecución.',
          )
        }
      } finally {
        setCancellingRunIds((prev) => {
          if (!prev.has(runId)) {
            return prev
          }
          const next = new Set(prev)
          next.delete(runId)
          return next
        })
      }
    },
    [token, onLogout, catchUpEvents],
  )

  const handleNodeClick = useCallback((_event: React.MouseEvent, node: PipelineFlowNode) => {
    setSelectedNodeId(node.id)
    setHasManualNodeSelection(true)
  }, [])

  const prOpenedEvent = useMemo(
    () => runEvents.find((e) => e.type === 'PullRequestOpened') ?? null,
    [runEvents],
  )

  const liveDot =
    hubStatus === 'connected'
      ? { className: 'live-dot live-dot--on', label: 'En vivo' }
      : hubStatus === 'reconnecting'
        ? { className: 'live-dot live-dot--warn', label: 'Reconectando…' }
        : hubStatus === 'connecting'
          ? { className: 'live-dot', label: 'Conectando…' }
          : { className: 'live-dot live-dot--off', label: 'Sin conexión en vivo' }

  const tabs: ReadonlyArray<{ id: PanelTab; label: string }> = [
    { id: 'live', label: 'En vivo' },
    { id: 'history', label: 'Historial' },
    { id: 'ci', label: 'CI' },
  ]

  return (
    <div className="panel-shell">
      <header className="topbar">
        <div className="topbar-left">
          <span className="brand">
            <BrandMark size={26} />
            CodeNetix
          </span>
          <nav className="view-tabs" role="tablist" aria-label="Vistas del Panel">
            {tabs.map((tab) => (
              <button
                key={tab.id}
                id={`tab-${tab.id}`}
                type="button"
                role="tab"
                aria-selected={activeTab === tab.id}
                aria-controls={`panel-${tab.id}`}
                className={`view-tab${activeTab === tab.id ? ' active' : ''}`}
                onClick={() => setActiveTab(tab.id)}
              >
                {tab.label}
              </button>
            ))}
          </nav>
        </div>
        <div className="topbar-right">
          {authUser ? (
            <span className="user-chip" title={`Conectado como @${authUser.login}`}>
              {isSafeHttpUrl(authUser.avatarUrl) ? (
                <img className="user-avatar" src={authUser.avatarUrl} alt="" />
              ) : null}
              <span>@{authUser.login}</span>
            </span>
          ) : null}
          <button
            type="button"
            className="btn btn-primary"
            onClick={() => setLaunchModalOpen(true)}
          >
            <Icon name="plus" />
            Lanzar trabajo
          </button>
          <MoreMenu
            theme={effectiveTheme}
            hasGitHubSession={authUser !== null}
            onToggleTheme={handleToggleTheme}
            onSettings={() => setSettingsOpen(true)}
            onChangeToken={() => onLogout()}
          />
        </div>
      </header>

      {activeTab === 'history' ? (
        <RunHistoryView
          token={token}
          runs={historyRuns}
          loadingRuns={loadingHistoryRuns}
          runsError={historyError}
          onRefreshRuns={() => void refreshHistoryRuns()}
          onOpenLive={handleOpenLiveFromHistory}
          onLogout={onLogout}
        />
      ) : activeTab === 'ci' ? (
        <CiWatchView
          token={token}
          reloadTick={ciReloadTick}
          onOpenRun={handleRunLaunched}
          onOpenRepoPicker={handleOpenRepoPicker}
          onLogout={onLogout}
        />
      ) : (
      <div id="panel-live" role="tabpanel" aria-labelledby="tab-live" className="panel-body">
        <aside className="sidebar">
          <div className="sidebar-header">
            <h2>
              Ejecuciones <span className="count">{runs.length}</span>
            </h2>
            <button
              type="button"
              className="btn btn-ghost btn-sm"
              onClick={() => void refreshRuns()}
              disabled={loadingRuns}
              aria-label="Actualizar la lista"
            >
              <Icon name={loadingRuns ? 'spinner' : 'refresh'} />
              {loadingRuns ? 'Actualizando…' : 'Actualizar'}
            </button>
          </div>
          {runs.length > 0 ? (
            <div className="history-cleanup-row">
              <CleanupButton token={token} noun={RUNS_NOUN} onCleaned={() => void refreshRuns()} onLogout={onLogout} />
            </div>
          ) : null}
          <div className="runs-list">
            {runs.length === 0 ? (
              loadingRuns ? (
                <Loading label="Cargando…" />
              ) : (
                <EmptyState
                  title="Aún no hay ejecuciones"
                  hint="Elige una issue y CodeNetix propondrá el arreglo."
                  action={
                    <button type="button" className="btn btn-primary btn-sm" onClick={() => setLaunchModalOpen(true)}>
                      Lanza la primera
                      <Icon name="arrow" />
                    </button>
                  }
                />
              )
            ) : (
              runs.map((run) => {
                const origin = getRunOrigin(run.objectKey)
                const failureLabel = formatFailureReasonLabel(run.failureReason)
                const footerParts = [
                  failureLabel,
                  origin ? RUN_ORIGIN_LABELS[origin] : null,
                  `#${run.shortId}`,
                ].filter((part): part is string => Boolean(part))

                return (
                  <div key={run.runId} className="run-row">
                    <button
                      type="button"
                      aria-current={run.runId === selectedRunId ? 'true' : undefined}
                      className={`run-item${run.runId === selectedRunId ? ' selected' : ''}`}
                      onClick={() => {
                        if (run.runId !== selectedRunId) {
                          setEvents([])
                          setSelectedNodeId(null)
                          setHasManualNodeSelection(false)
                          lastContiguousSeqRef.current = 0
                          setSelectedRunId(run.runId)
                        }
                      }}
                    >
                      <div className="run-item-top">
                        <div className="run-object-key" title={run.objectKey}>
                          {formatRunTitle(run.objectKey)}
                        </div>
                      </div>
                      <div className="run-item-top">
                        <RunStatusBadge state={run.state} stage={STATE_LABELS[run.state]} />
                        <span className="run-meta">{formatShortDateTime(run.createdAt)}</span>
                      </div>
                      <div className="run-summary-line" title={footerParts.join(' · ')}>
                        {footerParts.join(' · ')}
                      </div>
                    </button>
                    <DeleteItemButton
                      what={`la Ejecución #${run.shortId}`}
                      disabledReason={isRunFinished(run.state) ? undefined : 'Solo puedes borrar Ejecuciones terminadas.'}
                      onDelete={() => handleDeleteLiveRun(run.runId)}
                    />
                  </div>
                )
              })
            )}
          </div>
        </aside>

        <main className="workspace">
          {errorMessage ? (
            <div className="error-banner run-alert" role="alert">
              {errorMessage}
            </div>
          ) : null}

          {selectedRun && liveRunInfo ? (
            <>
              <div className="view-header">
                <div>
                  <h1>{selectedRun.objectKey}</h1>
                  <div className="view-header-sub">
                    <RunStatusBadge state={liveRunInfo.state} stage={STATE_LABELS[liveRunInfo.state]} />
                    {!isRunFinished(liveRunInfo.state) ? (
                      <span className="meta-item">{STATE_LABELS[liveRunInfo.state]}</span>
                    ) : null}
                    <span className="meta-item">
                      Coste <strong>{formatCostDisplay(selectedRun.cost)}</strong>
                    </span>
                    <span className="run-short-id">#{selectedRun.shortId}</span>
                    <span className={liveDot.className}>{liveDot.label}</span>
                    {hubStatus === 'disconnected' ? (
                      <button
                        type="button"
                        className="btn btn-ghost btn-sm"
                        onClick={() => setReconnectAttempt((n) => n + 1)}
                      >
                        Reconectar
                      </button>
                    ) : null}
                  </div>
                </div>
                <div className="view-header-actions">
                  <button
                    type="button"
                    className="btn btn-danger"
                    disabled={
                      !isRunCancellable(liveRunInfo.state) ||
                      cancellingRunIds.has(selectedRun.runId)
                    }
                    title={
                      isRunCancellable(liveRunInfo.state)
                        ? 'Cancelar esta Ejecución sin abrir un PR'
                        : liveRunInfo.state === 'Deciding'
                          ? 'No se puede cancelar mientras la Ejecución está en Deciding (publicando el PR).'
                          : `No se puede cancelar una Ejecución en estado ${STATE_LABELS[liveRunInfo.state]}.`
                    }
                    onClick={() => void handleCancelLiveRun(selectedRun.runId)}
                  >
                    {cancellingRunIds.has(selectedRun.runId) ? 'Cancelando…' : 'Cancelar'}
                  </button>
                  {prOpenedEvent &&
                  prOpenedEvent.type === 'PullRequestOpened' &&
                  isSafeHttpUrl(prOpenedEvent.url) ? (
                    <a
                      href={prOpenedEvent.url}
                      target="_blank"
                      rel="noopener noreferrer"
                      className="btn btn-primary"
                    >
                      Ver PR #{prOpenedEvent.number}
                      <Icon name="arrow" />
                    </a>
                  ) : null}
                </div>
              </div>

              {liveRunInfo.failureReason || liveRunInfo.failureDetail ? (
                <div className="error-banner run-alert" role="alert">
                  <span>
                    {liveRunInfo.failureReason ? <strong>{liveRunInfo.failureReason}</strong> : null}
                    {liveRunInfo.failureReason && liveRunInfo.failureDetail ? ': ' : ''}
                    {liveRunInfo.failureDetail}
                  </span>
                </div>
              ) : null}

              <div className="graph-container">
                <ReactFlow
                  nodes={graph.nodes}
                  edges={graph.edges}
                  nodeTypes={nodeTypes}
                  onNodeClick={handleNodeClick}
                  fitView
                  fitViewOptions={{ padding: 0.2 }}
                  nodesDraggable={false}
                  nodesConnectable={false}
                  elementsSelectable
                  proOptions={{ hideAttribution: true }}
                >
                  <Background color="var(--border)" gap={20} />
                  <Controls showInteractive={false} />
                </ReactFlow>
              </div>

              <div className="inspector-wrap">
                <button
                  type="button"
                  className="inspector-toggle"
                  aria-expanded={inspectorOpen}
                  aria-controls="inspector-panel"
                  onClick={() => setInspectorOpen((open) => !open)}
                >
                  <span>Terminal y actividad</span>
                  <span>{inspectorOpen ? 'Ocultar' : 'Mostrar'}</span>
                </button>
                {inspectorOpen ? (
                  <div id="inspector-panel" className="inspector-panel">
                    <LiveTerminal
                      runId={selectedRun.runId}
                      selectedNodeId={effectiveSelectedNodeId}
                      selectedNodeLabel={selectedNodeLabel}
                      events={runEvents}
                      scopeMode={terminalScopeMode}
                      onScopeModeChange={setTerminalScopeMode}
                    />

                    <section className="events-panel" aria-label="Actividad">
                      <div className="events-panel-header">
                        <span>Actividad</span>
                        <span>{runEvents.length}</span>
                      </div>
                      <div className="events-list">
                        {[...runEvents].reverse().map((ev) => (
                          <div key={ev.seq} className="event-row">
                            <span className="event-seq">#{ev.seq}</span>
                            <span className="event-type">{ev.type}</span>
                            <span className="event-detail">{summarizeEvent(ev)}</span>
                            <span className="event-time">{formatTime(ev.at)}</span>
                          </div>
                        ))}
                      </div>
                    </section>
                  </div>
                ) : null}
              </div>
            </>
          ) : selectedRunId !== null && loadingRuns ? (
            <Loading label="Cargando ejecución…" />
          ) : (
            <div className="empty-workspace">
              <h2>Aún no hay ejecuciones</h2>
              <p>Lanza la primera y verás aquí cómo avanza, paso a paso.</p>
              <button
                type="button"
                className="btn btn-primary"
                style={{ marginTop: 'var(--space-3)' }}
                onClick={() => setLaunchModalOpen(true)}
              >
                Lanzar el primer trabajo
                <Icon name="arrow" />
              </button>
              <details className="fold">
                <summary>También desde la terminal</summary>
                <pre>
                  <code>{exampleCommand}</code>
                </pre>
              </details>
            </div>
          )}
        </main>
      </div>
      )}

      <LaunchWorkModal
        open={launchModalOpen}
        token={token}
        initialTab="repos"
        onClose={handleCloseLaunchModal}
        onRunLaunched={handleRunLaunched}
        onRefreshRuns={handleRefreshRunsFromModal}
        onLogout={onLogout}
        onCiWatchChanged={handleCiWatchChanged}
      />

      <SecretsSettings
        mode="modal"
        open={settingsOpen}
        token={token}
        onClose={handleCloseSettings}
        onSaved={(settings) => onHealthChange(healthFromSettings(settings))}
        onLogout={onLogout}
      />
    </div>
  )
}

/** Aviso de la vuelta desde GitHub (`?github=…`, historia 9.1). */
export function GitHubReturnBanner({ notice, onDismiss }: { notice: GitHubReturnNotice; onDismiss: () => void }) {
  return (
    <div
      className={notice.kind === 'success' ? 'success-banner github-return-banner' : 'error-banner github-return-banner'}
      role={notice.kind === 'success' ? 'status' : 'alert'}
    >
      <span>{notice.message}</span>
      <button type="button" className="btn btn-sm" onClick={onDismiss} aria-label="Cerrar aviso">
        Cerrar
      </button>
    </div>
  )
}

function readGitHubReturn(): GitHubReturnNotice | null {
  try {
    return describeGitHubReturn(window.location.search)
  } catch {
    return null
  }
}

function readInitialAuthNotice(): string | null {
  try {
    return describeAuthReturn(window.location.search)
  } catch {
    return null
  }
}

export default function App() {
  const [githubNotice, setGitHubNotice] = useState<GitHubReturnNotice | null>(readGitHubReturn)
  const [authNotice] = useState<string | null>(readInitialAuthNotice)

  // Se muestra una vez y se limpia la URL (recargar no repite el aviso).
  useEffect(() => {
    if (!githubNotice && !authNotice) return
    try {
      const cleaned = stripAuthReturnParams(stripGitHubReturnParams(window.location.href))
      window.history.replaceState(window.history.state, '', cleaned)
    } catch {
      // Sin History API: el aviso se muestra igualmente.
    }
    // Solo al montar (el aviso inicial).
  }, [])

  const notice = githubNotice ? <GitHubReturnBanner notice={githubNotice} onDismiss={() => setGitHubNotice(null)} /> : null

  return (
    <>
      {notice}
      <AppContent initialAuthNotice={authNotice} />
    </>
  )
}

function AppContent({ initialAuthNotice }: { initialAuthNotice: string | null }) {
  const [healthState, setHealthState] = useState<HealthViewState>({ kind: 'loading' })
  const [token, setToken] = useState<string | null>(() => loadStoredToken())
  const [authUser, setAuthUser] = useState<AuthUserResponse | null>(null)
  const [githubConnected, setGithubConnected] = useState(false)
  const [setupAvailable, setSetupAvailable] = useState(false)
  const [redirectUriMismatch, setRedirectUriMismatch] = useState(false)
  const [expectedRedirectUri, setExpectedRedirectUri] = useState<string | null>(null)
  const [appSettingsUrl, setAppSettingsUrl] = useState<string | null>(null)
  const [showWizard, setShowWizard] = useState(false)
  const [openLaunchAfterWizard, setOpenLaunchAfterWizard] = useState(false)
  const [sessionChecked, setSessionChecked] = useState(false)
  const [initialRuns, setInitialRuns] = useState<RunSummary[] | null>(null)
  const [logoutReason, setLogoutReason] = useState<string | null>(initialAuthNotice)

  const refreshHealthAndSession = useCallback(async (signal?: AbortSignal) => {
    const [health, session] = await Promise.all([
      fetchHealth(signal),
      fetchAuthSession(signal).catch(() => null),
    ])
    if (signal?.aborted) return health
    setHealthState({ kind: 'health', health })
    if (session) {
      setGithubConnected(session.gitHubConnected)
      setSetupAvailable(Boolean(session.setupAvailable))
      setRedirectUriMismatch(Boolean(session.redirectUriMismatch))
      setExpectedRedirectUri(session.expectedRedirectUri ?? null)
      setAppSettingsUrl(session.appSettingsUrl ?? null)
      if (session.authenticated && session.method === 'setup') {
        setAuthUser(null)
        setToken(COOKIE_SESSION_TOKEN)
        setShowWizard(true)
      } else if (session.authenticated && session.method === 'github' && session.user) {
        setAuthUser(session.user)
        setToken(COOKIE_SESSION_TOKEN)
      }
    }
    setSessionChecked(true)
    return health
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout> | undefined

    const load = async () => {
      try {
        const health = await refreshHealthAndSession(controller.signal)
        if (controller.signal.aborted) return
        if (health.status === 'Starting') {
          timer = setTimeout(load, retryDelayMs)
        }
      } catch {
        if (controller.signal.aborted) return
        setHealthState({ kind: 'error' })
        timer = setTimeout(load, retryDelayMs)
      }
    }

    void load()
    return () => {
      controller.abort()
      clearTimeout(timer)
    }
  }, [refreshHealthAndSession])

  const handleAuthenticated = useCallback((validatedToken: string, loadedRuns: RunSummary[]) => {
    setLogoutReason(null)
    setAuthUser(null)
    setInitialRuns(loadedRuns)
    setToken(validatedToken)
  }, [])

  const handleLogout = useCallback(
    (reason?: string) => {
      if (token === COOKIE_SESSION_TOKEN) {
        void logoutSession(token)
      }
      clearStoredToken()
      setAuthUser(null)
      setShowWizard(false)
      setInitialRuns(null)
      setLogoutReason(reason ?? null)
      setToken(null)
    },
    [token],
  )

  const handleConfirmRedirectUri = useCallback(async () => {
    await confirmGitHubRedirectUri(token ?? COOKIE_SESSION_TOKEN)
    await refreshHealthAndSession()
  }, [token, refreshHealthAndSession])

  // Guardar claves desde el Panel (historia 8.1) cambia la salud sin reiniciar: Diagnostic → Ready abre el Panel en vivo.
  const handleHealthChange = useCallback((health: HealthInfo) => {
    setHealthState({ kind: 'health', health })
  }, [])

  if (healthState.kind === 'loading' || (!sessionChecked && !token)) {
    return (
      <main className="status-screen">
        <section className="status-card">
          <Loading label="Comprobando CodeNetix…" inline />
        </section>
      </main>
    )
  }

  if (healthState.kind === 'error') {
    return (
      <main className="status-screen">
        <section className="status-card">
          <h1>No se oye a CodeNetix</h1>
          <Loading label="Reintentando…" inline />
        </section>
      </main>
    )
  }

  const { health } = healthState

  if (health.status === 'Starting') {
    return (
      <main className="status-screen">
        <section className="status-card">
          <h1>CodeNetix está arrancando</h1>
          <Loading label="Un momento…" inline />
        </section>
      </main>
    )
  }

  if (token && showWizard) {
    return (
      <SetupWizard
        token={token}
        onFinish={(action) => {
          setShowWizard(false)
          setOpenLaunchAfterWizard(action === 'launch')
          void refreshHealthAndSession()
        }}
        onExit={() => {
          setShowWizard(false)
          void refreshHealthAndSession()
        }}
        onLogout={handleLogout}
      />
    )
  }

  if (health.status === 'Diagnostic') {
    if (!token) {
      return (
        <LoginScreen
          notice={logoutReason}
          githubConnected={githubConnected}
          setupAvailable={setupAvailable}
          redirectUriMismatch={redirectUriMismatch}
          expectedRedirectUri={expectedRedirectUri}
          appSettingsUrl={appSettingsUrl}
          diagnosticReasons={health.reasons}
          onConfirmRedirectUri={handleConfirmRedirectUri}
          onAuthenticated={handleAuthenticated}
        />
      )
    }

    if (health.details && health.details.length > 0 && !health.details.some((d) => d.code.startsWith('missing_'))) {
      return (
        <DiagnosticScreen
          reasons={health.reasons}
          details={health.details}
          onOpenWizard={() => setShowWizard(true)}
          onRetry={() => void refreshHealthAndSession()}
        />
      )
    }

    return (
      <SecretsSettings
        mode="setup"
        token={token}
        onSaved={(settings) => handleHealthChange(healthFromSettings(settings))}
        onLogout={handleLogout}
      />
    )
  }

  if (!token) {
    return (
      <LoginScreen
        notice={logoutReason}
        githubConnected={githubConnected}
        setupAvailable={setupAvailable}
        redirectUriMismatch={redirectUriMismatch}
        expectedRedirectUri={expectedRedirectUri}
        appSettingsUrl={appSettingsUrl}
        onConfirmRedirectUri={handleConfirmRedirectUri}
        onAuthenticated={handleAuthenticated}
      />
    )
  }

  return (
    <LivePanel
      token={token}
      authUser={authUser}
      initialRuns={initialRuns}
      initialLaunchOpen={openLaunchAfterWizard}
      onLogout={handleLogout}
      onHealthChange={handleHealthChange}
    />
  )
}
