// Archivo generado automáticamente desde /openapi/v1.json (AD-14). No editar a mano.
// Regenerar con: npm run generate:api

export interface AccessPolicyResponse {
  ownerLogin: string | null
  allowedUsers: string[]
  allowedOrganization: string | null
  canEdit: boolean
  canEditOwner?: boolean
}

export interface AuthSessionResponse {
  authenticated: boolean
  method: string
  gitHubConnected: boolean
  ownerLogin: string | null
  user: null | AuthUserResponse
  csrfToken: string | null
  isSetupSession?: boolean
  setupAvailable?: boolean
  redirectUriMismatch?: boolean
  expectedRedirectUri?: string | null
  appSettingsUrl?: string | null
}

export interface AuthUserResponse {
  login: string
  id: number
  avatarUrl: string
  isOwner: boolean
}

export interface CancelRunResponse {
  runId: string
  shortId: string
  state: RunState
  cancellationRequested: boolean
}

export interface CiFailureInfo {
  id: string
  repository: string
  workflowId: number
  workflow: string
  workflowRunId: number
  runNumber: number
  branch: string
  headSha: string
  event: string
  conclusion: string
  runUrl: string
  failedAt: string
  detectedAt: string
  outcome: CiFailureOutcome
  detail: string | null
  eventId: string | null
  runId: string | null
}

export type CiFailureOutcome = "RunLaunched" | "Duplicate" | "AlreadyFixed" | "DailyLimit" | "SelfCaused"

export interface CiPermissionWarningResponse {
  mode: string
  message: string
  settingsUrl: string | null
  manageUrl: string | null
}

export type CiRepositoryStatus = "Pending" | "Ok" | "MissingPermission" | "Unavailable"

export interface CiWatchedRepository {
  fullName: string
  watchedSince: string
  status: CiRepositoryStatus
  branch: string | null
  message: string | null
  lastCheckedAt: string | null
}

export interface CiWatchOverviewResponse {
  watchedRepositories: CiWatchedRepository[]
  failures: CiFailureInfo[]
  permissionWarning: null | CiPermissionWarningResponse
}

export interface CleanupResponse {
  count: number
  dryRun: boolean
}

export interface CommitCheck {
  name: string
  state: CommitChecksState
  url: string | null
}

export type CommitChecksState = "Pending" | "Success" | "Failure" | "None" | "Unavailable"

export type ConfigSource = "file" | "defaults"

export interface CreateGitHubAppManifestRequest {
  organization: string | null
  origin: string | null
  ownerLogin?: string | null
}

export interface EventResponse {
  eventId: string
  status: string
  reason: string | null
  runId: string | null
}

export type FailureReason = "InvalidRepoConfig" | "CloneFailed" | "NotAutomatable" | "SchemaInvalid" | "TestsFailed" | "ReviewRejected" | "ReviewRoundsExhausted" | "BudgetExceeded" | "Timeout" | "HostRestarted" | "StageError" | null

export interface GitHubAppDisconnectResponse {
  settingsUrl: string
}

export interface GitHubAppManifestResponse {
  postUrl: string
  manifest: string
  state: string
}

export interface GitHubAppResponse {
  slug: string
  account: string
  accountType: string
  htmlUrl: string
  installUrl: string
  settingsUrl: string
  installed: boolean
}

export interface GitHubConnectionResponse {
  mode: string
  tokenSource: SecretSource
  tokenVariable: string | null
  panelTokenIgnored: boolean
  app: null | GitHubAppResponse
  installations: GitHubInstallationResponse[]
  installationsError: string | null
}

export interface GitHubInstallationResponse {
  id: number
  account: string
  accountType: string
  allRepositories: boolean
  suspended: boolean
  manageUrl: string
  actionsRead?: boolean
  checksRead?: boolean
}

export interface GitHubIssueResponse {
  number: number
  title: string
  htmlUrl: string
  labels: string[]
  updatedAt: string
}

export interface GitHubRepositoryResponse {
  fullName: string
  owner: string
  name: string
  private: boolean
  defaultBranch: string
  htmlUrl: string
}

export interface HealthResponse {
  status: string
  reasons: string[]
  details: InstanceHealthReason[]
}

export interface IgnoredEventSummary {
  eventId: string
  source: string
  objectKey: string
  reason: string | null
  receivedAt: string
}

export interface InstanceHealthReason {
  code: string
  title: string
  action: string
  actionKind: string
  technicalDetail: string
}

export type NotAutomatableCategory = "missing_information" | "too_large" | "out_of_scope"

export type NotificationKind = "NotAutomatable" | "PullRequestCreated" | "RunFailed" | "RunCancelled"

export type PanelSecretId = "GitHubToken" | "AnthropicApiKey" | "OpenAIApiKey"

export interface ProblemDetails {
  type?: string | null
  title?: string | null
  status?: number | null
  detail?: string | null
  instance?: string | null
}

export type ProjectProfileKind = "dotnet" | "node" | "python" | "java" | "custom"

export type ProjectProfileOrigin = "config" | "detected"

export interface PullRequestInfo {
  number: number
  url: string
  branchName: string
  commitSha: string
  title: string
  createdAt: string
}

export type ReviewerKind = "security" | "quality" | "tests"

export interface ReviewFinding {
  severity: string
  file: string
  line: number | null
  message: string
}

export type RiskClass = "Minor" | "NeedsAttention"

export interface RunChecksResponse {
  state: CommitChecksState
  total: number
  succeeded: number
  failed: number
  pending: number
  commitSha: string
  checksUrl: string
  checks: CommitCheck[]
  missingPermission: boolean
  reason: string | null
  permissionAdvice: string | null
  appSettingsUrl: string | null
}

export interface RunCostSummary {
  estimatedCostUsd: number | null
  isEstimable: boolean
  hasUnpricedModels: boolean
  totalInputTokens: number
  totalOutputTokens: number
  budgetLimitUsd: number | null
}

export type RunEvent =
  | RunEventRunCreated
  | RunEventStateChanged
  | RunEventRepositoryPrepared
  | RunEventRepoConfigResolved
  | RunEventAnalystOutputRejected
  | RunEventSpecGenerated
  | RunEventAnalysisRejected
  | RunEventIssueCommented
  | RunEventNotificationFailed
  | RunEventSandboxCreated
  | RunEventSandboxReleased
  | RunEventTokensConsumed
  | RunEventEgressBlocked
  | RunEventOutputAppended
  | RunEventOutputTruncated
  | RunEventCodingAttemptFailed
  | RunEventReviewerOutputRejected
  | RunEventVerdictRecorded
  | RunEventRiskClassified
  | RunEventPullRequestOpened
  | RunEventSentryContextAttached
  | RunEventSentryContextUnavailable
  | RunEventProjectProfileResolved
  | RunEventCiFailureContextAttached
  | RunEventCiFailureContextUnavailable

export interface RunEventAnalysisRejected {
  type: "AnalysisRejected"
  category: NotAutomatableCategory
  attempts: number
  model: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventAnalystOutputRejected {
  type: "AnalystOutputRejected"
  attempt: number
  error: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventCiFailureContextAttached {
  type: "CiFailureContextAttached"
  workflowRunId: number
  workflow: string
  jobs: number
  characters: number
  truncated: boolean
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventCiFailureContextUnavailable {
  type: "CiFailureContextUnavailable"
  workflowRunId: number | null
  reason: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventCodingAttemptFailed {
  type: "CodingAttemptFailed"
  attempt: number
  reason: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventEgressBlocked {
  type: "EgressBlocked"
  target: string
  reason: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventIssueCommented {
  type: "IssueCommented"
  kind: NotificationKind
  commentUrl: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventNotificationFailed {
  type: "NotificationFailed"
  kind: NotificationKind
  error: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventOutputAppended {
  type: "OutputAppended"
  text: string
  stream?: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventOutputTruncated {
  type: "OutputTruncated"
  maxBytes?: number
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventProjectProfileResolved {
  type: "ProjectProfileResolved"
  profile: ProjectProfileKind
  origin: ProjectProfileOrigin
  workdir: string
  install: string | null
  build: string | null
  test: string
  testResults: string | null
  testFormat: null | TestResultFormat
  testsCounted: boolean
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventPullRequestOpened {
  type: "PullRequestOpened"
  number: number
  url: string
  branch: string
  commitSha: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventRepoConfigResolved {
  type: "RepoConfigResolved"
  source: ConfigSource
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventRepositoryPrepared {
  type: "RepositoryPrepared"
  baseSha: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventReviewerOutputRejected {
  type: "ReviewerOutputRejected"
  round: number
  reviewer: ReviewerKind
  attempt: number
  error: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventRiskClassified {
  type: "RiskClassified"
  riskClass: RiskClass
  diffLines: number
  matchedProtectedPaths: string[]
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventRunCreated {
  type: "RunCreated"
  eventId: string
  objectKey: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventSandboxCreated {
  type: "SandboxCreated"
  image: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventSandboxReleased {
  type: "SandboxReleased"
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventSentryContextAttached {
  type: "SentryContextAttached"
  sentryIssueId: string
  frames: number
  breadcrumbs: number
  characters: number
  truncated: boolean
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventSentryContextUnavailable {
  type: "SentryContextUnavailable"
  sentryIssueId: string | null
  reason: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventSpecGenerated {
  type: "SpecGenerated"
  attempts: number
  model: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventStateChanged {
  type: "StateChanged"
  from: null | RunState
  to: RunState
  failureReason?: null | FailureReason
  detail?: string | null
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventTokensConsumed {
  type: "TokensConsumed"
  role: string
  provider: string
  model: string
  inputTokens: number
  outputTokens: number
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunEventVerdictRecorded {
  type: "VerdictRecorded"
  round: number
  reviewer: ReviewerKind
  decision: VerdictDecision
  findingCount: number
  model: string
  seq: number
  runId: string
  stageId?: string | null
  at: string
}

export interface RunResponse {
  runId: string
  shortId: string
  state: RunState
  failureReason: null | FailureReason
  failureDetail: string | null
  eventId: string
  objectKey: string
  createdAt: string
  updatedAt: string
  spec: null | Spec
  testReport: null | TestReport
  verdicts: RunVerdict[]
  pullRequest: null | PullRequestInfo
  events: RunEvent[]
  cost?: null | RunCostSummary
}

export type RunState = "Received" | "Analyzing" | "Coding" | "Reviewing" | "Deciding" | "PullRequestCreated" | "Failed" | "Cancelled"

export interface RunSummary {
  runId: string
  shortId: string
  state: RunState
  failureReason: null | FailureReason
  failureDetail: string | null
  eventId: string
  objectKey: string
  createdAt: string
  updatedAt: string
  cost?: null | RunCostSummary
}

export interface RunVerdict {
  stageId: string
  round: number
  reviewer: ReviewerKind
  decision: VerdictDecision
  summary: string
  model: string
  attempts: number
  createdAt: string
  findings: ReviewFinding[]
}

export interface SecretCheckResponse {
  id: PanelSecretId
  message: string
}

export interface SecretSettingResponse {
  id: PanelSecretId
  configured: boolean
  source: SecretSource
  editable: boolean
  environmentVariable: string
  hint: string | null
  detectedVariable: string | null
}

export type SecretSource = "None" | "Environment" | "ConfigFile" | "Panel" | "StandardVariable"

export interface SecretsSettingsResponse {
  status: string
  reasons: string[]
  keysMissing: boolean
  secrets: SecretSettingResponse[]
  notice: string | null
  checks: SecretCheckResponse[]
}

export interface SetCiWatchedRepositoryRequest {
  watched: boolean
}

export interface SetCiWatchedRepositoryResponse {
  fullName: string
  watched: boolean
}

export interface SetupAiStatus {
  ok: boolean
  provider: string | null
  title: string
  action: string
}

export interface SetupDockerStatus {
  ok: boolean
  state: string
  title: string
  action: string
  technicalDetail: string | null
}

export interface SetupGitHubStatus {
  ok: boolean
  appConnected: boolean
  installed: boolean
  ownerLogin: string | null
  title: string
  action: string
}

export interface SetupProviderCheckRequest {
  provider: string
  apiKey: string | null
  baseUrl?: string | null
}

export interface SetupProviderCheckResponse {
  valid: boolean
  message: string
}

export interface SetupStatusResponse {
  ready: boolean
  setupEligible: boolean
  docker: SetupDockerStatus
  ai: SetupAiStatus
  gitHub: SetupGitHubStatus
}

export interface Spec {
  problem: string
  probableCause: string
  proposedChange: string
  acceptanceCriteria: string[]
  affectedFiles: string[]
  summary?: string | null
}

export interface SubmitManualEventRequest {
  url: string | null
  requestId: string | null
}

export interface SubmitManualEventResponse {
  eventId: string
  created: boolean
  status: string
  reason: string | null
  actor: string | null
  repository: string
}

export interface TestCaseResult {
  name: string
  outcome: string
  errorMessage?: string | null
  stackTrace?: string | null
}

export interface TestReport {
  buildSucceeded: boolean
  totalTests: number
  passedTests: number
  failedTests: number
  skippedTests: number
  newTests: string[]
  failedTestCases: TestCaseResult[]
  duration: string
  buildOutput?: string | null
  preexistingFailures?: TestCaseResult[]
  fixedTests?: string[]
  testsCounted?: boolean
  passed?: boolean
}

export type TestResultFormat = "junit" | "trx" | "jest-json" | null

export interface UpdateAccessPolicyRequest {
  allowedUsers: string[]
  allowedOrganization: string | null
  ownerLogin?: string | null
}

export interface UpdateSecretsRequest {
  gitHubToken: string | null
  anthropicApiKey: string | null
  openAIApiKey: string | null
}

export type VerdictDecision = "approved" | "changes_requested" | "rejected"

export type RunEventType = RunEvent['type']
