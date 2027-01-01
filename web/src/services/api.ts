export interface Principal { userName: string; role: string }
export type AppearanceTheme = 'default' | 'minimal'
export type AppearanceColorMode = 'light' | 'dark'
export interface AppearanceSettings { theme: AppearanceTheme; colorMode: AppearanceColorMode }

export interface Metrics {
  totalRequests: number
  successfulRequests: number
  failedRequests: number
  averageLatencyMs: number
  requestsPerMinute: number
  requestsToday: number
  activeRequests: number
  platforms: PlatformMetric[]
}

export interface PlatformMetric { platform: string; requests: number; errors: number; averageLatencyMs: number }
export interface Platform { name: string; pluginKey: string; displayName: string; probeEndpoint: string | null; enabled: boolean; magpie?: boolean; credentialKinds?: string[] }
// retryCount 沿用服务端字段名，表示含首次请求的总尝试次数；null 继承插件。
export interface ModelMappingTarget { pluginKey: string; platform: string; model: string; enabled: boolean; retryCount: number | null; failureThreshold: number; cooldownSeconds: number; hideFromModelList: boolean }
export interface ModelMapping { id: string; name: string; enabled: boolean; targets: ModelMappingTarget[] }
export interface MappingPreviewTarget { pluginKey: string; platform: string; model: string; state: 'mappingDisabled' | 'targetDisabled' | 'platformMissing' | 'platformDisabled' | 'pluginMismatch' | 'cooldown' | 'first' | 'standby'; cooldownUntil: string | null }

export interface PageResult<T> { items: T[]; page: number; pageSize: number; total: number; totalPages: number }
export type PrivacyAction = 'off' | 'warn' | 'block' | 'redact'
export interface PrivacyCustomRule { id: string; name: string; pattern: string; enabled: boolean; action: PrivacyAction | null }
export interface PrivacySettings { enabled: boolean; dryRun: boolean; defaultAction: PrivacyAction; categoryActions: Record<string, PrivacyAction>; customRules: PrivacyCustomRule[]; whitelistPlugins?: string[] }
export interface PrivacyHit { ruleId: string; category: string; action: PrivacyAction; count: number; samples: string[] }
export interface PrivacyReport { dryRun: boolean; blocked: boolean; redactions: number; hits: PrivacyHit[]; error: string | null }
export interface PrivacySummary { inspected: number; matched: number; blocked: number; dryRun: number; redactions: number; categories: { category: string; hits: number }[] }
export interface TraceStage { id: string; parentId: string; name: string; startMs: number; durationMs: number; outcome: string; statusCode: number | null; pluginKey: string | null; platform: string | null; model: string | null }
export interface TraceData { endpoint: string; startedAt: string; durationMs: number; truncated: boolean; stages: TraceStage[] }
export interface ObservedRequest { id: string; traceId: string; endpoint: string | null; platform: string | null; model: string | null; success: boolean; cancelled: boolean; statusCode: number; durationMs: number; createdAt: string; privacy: PrivacyReport | null; trace: TraceData | null }
export interface TraceTopologyClient { endpoint: string; requests: number; failures: number; averageLatencyMs: number }
export interface TraceTopologyLink extends TraceTopologyClient { pluginKey: string; attempts: number }
export interface TraceTopology { clients: TraceTopologyClient[]; links: TraceTopologyLink[] }
export type ObservationRange = { fromUtc?: Date; toUtc?: Date; pluginKey?: string }
/** 测试窗口一次直连 /v1 的结果：正文或音频二选一，音频只在 content-type 为 audio/* 时出现。 */
export interface V1TestResult { status: number; body: string; contentType: string; audio: { url: string; size: number } | null }
export type PageParams = { page?: number; pageSize?: 20 | 50 | 100 }

export interface Account {
  id: string
  pluginKey: string
  platform: string
  label: string | null
  enabled: boolean
  credentialKind: string
  credential: Record<string, unknown>
  state?: string
  expiresAt?: string | null
}

export interface ProxyEndpoint {
  id: string
  subscriptionId: string
  scheme: string
  host: string
  port: number
  enabled: boolean
  state: string
  latencyMs: number
  averageLatencyMs: number
  averageSpeedBytesPerSecond: number
  compositeScore: number
  lastProbeAt: string | null
  probeStatus: string
  probeError?: string | null
  probeConfigurationVersion: number
}

export interface ProxyProbeResult {
  success: boolean
  latencyMs: number
  speedBytesPerSecond: number
  status: string
  error?: string | null
}

export interface ProxySubscription {
  id: string
  name: string
  url: string
  scheme: string
  enabled: boolean
  refreshIntervalMinutes: number
  refreshIntervalSeconds: number
  lastRefreshAt: string | null
  endpointCount: number
  lastError?: string | null
}

export interface PluginTask { name: string; cron: string; description: string | null }
export interface PluginDescriptor {
  pluginKey: string
  name: string
  version: string
  description: string | null
  runtime: string
  state: string
  directoryPath: string
  loadedAt: string
  inFlight: number
  hasMainPage: boolean
  mainPageTitle: string | null
  mainPageVersion: string | null
  tasks: PluginTask[]
  routes: string[]
  hasDashboard: boolean
  hasRealPage: boolean
  requiresBackend: boolean
  pageOnly: boolean
  hasProviders: boolean
}

export interface PluginRepository { owner: string; repo: string }
export interface MagpieSource { id: string; name: string; registry?: string; index?: string }
export interface MagpieSources { sources: MagpieSource[]; installations: Record<string, { source: string; name: string; spec: string }> }
export interface MagpieSelection { source: string; spec: string; version?: string; revision?: string; replace?: boolean }
export interface MagpieListing {
  id: string
  package: string
  name: string
  description: string
  providers: string[]
  kind: 'provider' | 'middleware' | 'privacy' | 'agent' | 'tools' | 'page'
  repository?: string | null
  stars?: number
  revision: string
  version: string
  unsupported: string | null
  readsUsage: boolean
  pageOnly?: boolean
  requiresBackend?: boolean
}
export interface MagpiePage {
  html: string
  files: Record<string, string>
  permissions: string[]
  options: Record<string, unknown>
  pageOnly?: boolean
  hasDashboard?: boolean
  hasRealPage?: boolean
  requiresBackend?: boolean
  externalTitle?: string | null
  defaultPort?: number | null
  servicePort?: number | null
  serviceUrl?: string | null
}
export interface MagpieSubscription { kind: 'magpie-subscription'; name: string; version: string }
export interface MagpieDashboard { kind: 'magpie-dashboard'; revision: string }
export interface DashboardProxy { url: string; title: string; revision: string }
export interface DashboardMapping {
  pluginKey: string
  name: string | null
  address: string | null
  invalid: boolean
  revision: string
  defaultPort?: number | null
  monitoring: boolean
  observation: { health: DashboardStatus; checkedAt: string; durationMs: number } | null
}
export type DashboardEdit = { address: string } | { monitoring: boolean }
export type DashboardStatus = { state: 'listening' | 'unbound'; port: number } | { state: 'httpError'; status: number }
  | { state: 'online' | 'notHtml' | 'timeout' | 'unreachable' | 'unavailable' }
export interface MagpieMethod { type: 'api' | 'oauth'; label: string; labels?: { zh?: string }; keyAsked?: boolean; keyless?: boolean; placeholder?: string }
export interface MagpieOption {
  key: string
  label: string
  labels?: { zh?: string }
  description?: string
  descriptions?: { zh?: string }
  confirm?: string
  confirms?: { zh?: string }
  value: boolean
}
export interface MagpieProvider { id: string; name: string; methods: MagpieMethod[]; options: MagpieOption[] }
export interface MagpiePrompt { key: string; message: string; messages?: { zh?: string }; placeholder?: string; options?: { label: string; value: string }[] }
export interface MagpieAuthorization {
  session: string
  generation: string
  method: string
  url: string
  instructions: string
  opened: boolean
}
export interface MagpieModelFilter { models: string[]; noModels: boolean }
export interface MagpieModelFilterModel { id: string; name: string; context: number; reasoning: boolean; free: boolean }
export interface MagpieModelFilterProvider { id: string; name: string; models: MagpieModelFilterModel[]; filter: MagpieModelFilter }
export interface MagpieModelFilterConfig { pluginKey: string; providers: MagpieModelFilterProvider[] }
export interface MagpiePublicLoginProvider {
  pluginKey: string
  provider: string
  providerName: string
}
export interface MagpieUsageWindow {
  name: string
  used: number | null
  resetsAt: string
  resetSecs: number
  display: string
  amount: number
  limit: number
  unit: string
  balance: number | null
  runsOutAt: string
  runsOut: number
  aside: boolean
}
export interface MagpieUsage {
  plan: string
  balance: string
  error: string
  signIn: string
  resets: { count: number; until: string } | null
  windows: MagpieUsageWindow[]
}
export interface MagpieCheckinRecord {
  day: string
  at: string
  outcome: string
  credit: number
  streak: number
  msg: string
  until: string
}
export interface MagpieCheckinAccount {
  accountId: string
  label: string
  enabled: boolean
  record: MagpieCheckinRecord | null
}
export interface MagpieCheckinProvider {
  pluginKey: string
  provider: string
  name: string
  enabled: boolean
  accounts: MagpieCheckinAccount[]
}
export interface MagpieCheckins {
  today: string
  providers: MagpieCheckinProvider[]
}
export interface MagpieCheckinRun {
  today: string
  provider: string
  results: Array<{ accountId: string; label: string; record: MagpieCheckinRecord }>
}
export interface PluginReloadResult { pluginKey: string; outcome: 'loaded' | 'failed' | 'disabled' | 'removed'; activeVersion: string | null; reason: string | null }
export interface PluginReleaseSummary { tag: string; publishedAt: string | null }
export interface PluginReleaseEntry { id: string; name: string; description: string; runtime: string; version: string; asset: string; sha256: string; contentSha256?: string | null; sizeBytes: number }
export interface PluginReleaseIndex { schemaVersion: number; tag: string; plugins: PluginReleaseEntry[] }
export interface PluginInstallation { pluginId: string; owner: string; repo: string; tag: string; sha256: string; contentSha256?: string | null; description: string }
export interface PluginAvailableUpdate { installed: PluginInstallation; available: PluginReleaseEntry; tag: string }

export interface ModelDescriptor { id: string; displayName: string; platform?: string; preferredEndpoint?: string; isFree?: boolean; contextWindow?: number; inputLimit?: number; outputLimit?: number; supportsStreaming?: boolean; supportsEmbeddings?: boolean; supportsReasoning?: boolean; reasoningLevels?: string[]; reasoningTokenLimit?: number | null }
export interface ModelPlazaModel {
  id: string
  platform: string
  platformName: string
  displayName: string
  isFree: boolean
  contextWindow: number
  inputLimit: number
  outputLimit: number
  supportsReasoning: boolean
  reasoningLevels: string[]
  reasoningTokenLimit: number | null
}
export interface ModelPlazaPlatformResult { platform: string; modelCount: number | null; error: string | null }
export interface ModelPlazaResponse { updatedAt: string; source: string; models: ModelPlazaModel[]; platformResults: ModelPlazaPlatformResult[] }
export interface RequestAttemptDetail { proxyId: string | null; proxyAddress: string; statusCode: number | null; outcome: string; isTransportFailure: boolean; reason: string | null; durationMs: number }
export type RequestLogOutcome = 'Success' | 'Failed' | 'Cancelled'
export interface UsageMetadata { source: 'plugin' | 'response' | 'estimated' | 'mixed' | 'unknown'; inputSource: string; outputSource: string; totalSource?: string | null; isPartial: boolean; algorithm: string | null; warning?: string | null }
export interface RequestLog { cancelled?: boolean; id: string; traceId: string; platform: string | null; model: string | null; success: boolean; statusCode: number; durationMs: number; ttfbMs: number | null; usage: { promptTokens: number; completionTokens: number; totalTokens: number } | null; usageMetadata?: UsageMetadata | null; attemptDetails?: RequestAttemptDetail[]; createdAt: string }
export interface TaskLog { id: string; pluginKey: string; platform: string | null; taskName: string; accountId: string | null; status: string; message: string | null; error: string | null; detailsJson: string | null; durationMs: number; startedAt: string; finishedAt: string | null }
export interface PluginLog { id: string; pluginKey: string; platform: string | null; level: string; eventType: string; message: string; traceId: string | null; taskName: string | null; accountId: string | null; model: string | null; statusCode: number | null; durationMs: number | null; detailsJson: string | null; createdAt: string }
export interface ConfigSnapshot {
  magpie?: { bunPath: string; resolvedPath: string | null; downloadVersion: string | null; error: string | null; checkinStartTime: string }
  appearance: AppearanceSettings
  configPath: string
  fileExists: boolean
  source: string
  auth: { adminEnabled: boolean; sessionLifetimeHours: number; administratorCount: number; apiKeyEnabled: boolean; apiKeyPreview: string; apiKeyConfigured: boolean }
  database: { path: string; logPath: string }
  redis: { connectionString: string; instanceName: string }
  logging: { dataRetentionDays: number; cleanupCron: string; minimumPluginLogLevel: string }
}
export interface LogMigrationStatus {
  status: 'idle' | 'running' | 'completed' | 'failed'
  phase: 'idle' | 'scanning' | 'copying' | 'verifying' | 'deleting' | 'completed' | 'failed'
  sourcePath: string
  targetPath: string
  restartRequired: boolean
  totalRows: number
  copiedRows: number
  verifiedRows: number
  totalTables: number
  deletedTables: number
  currentTable: string | null
  progressPercent: number
  error: string | null
  startedAt: string | null
  finishedAt: string | null
}
export interface UsageBreakdown { name: string; requests: number; inputTokens: number; outputTokens: number; tokens: number; estimatedRequests: number }
export interface AnalyticsBucket { startUtc: string; requests: number; successes: number; failures: number; tokens: number; averageLatencyMs: number; p95LatencyMs: number; inputTokens?: number; outputTokens?: number }
export interface AnalyticsReport { fromUtc: string; toUtc: string; requests: number; successes: number; failures: number; tokens: number; averageLatencyMs: number; p95LatencyMs: number; buckets: AnalyticsBucket[]; byPlatform: Record<string, number>; inputTokens?: number; outputTokens?: number; estimatedRequests?: number; partialRequests?: number; unknownUsageRequests?: number; platforms?: UsageBreakdown[]; models?: UsageBreakdown[] }

export class ApiError extends Error {
  constructor(public readonly status: number, message: string) { super(message); this.name = 'ApiError' }
}

type ApiRequestInit = Omit<RequestInit, 'body'> & { body?: unknown }
type JsonObject = Record<string, unknown>

function asObject(value: unknown): JsonObject { return typeof value === 'object' && value !== null && !Array.isArray(value) ? value as JsonObject : {} }
function pick(object: JsonObject, ...keys: string[]): unknown { for (const key of keys) if (object[key] !== undefined && object[key] !== null) return object[key]; return undefined }
function asString(value: unknown): string | null { return typeof value === 'string' ? value : value == null ? null : String(value) }
function asNumber(value: unknown): number | undefined { const number = typeof value === 'number' ? value : Number(value); return Number.isFinite(number) ? number : undefined }
function asBoolean(value: unknown): boolean | undefined { if (typeof value === 'boolean') return value; if (typeof value === 'number') return value !== 0; if (typeof value === 'string') return /^(true|active|enabled|on|1)$/i.test(value) ? true : /^(false|inactive|disabled|off|0)$/i.test(value) ? false : undefined; return undefined }
function asArray(value: unknown): unknown[] { if (Array.isArray(value)) return value; const object = asObject(value); for (const key of ['data', 'items', 'results', 'records']) if (Array.isArray(object[key])) return object[key] as unknown[]; return [] }
function enumName(value: unknown): string | null { if (typeof value === 'number') return ['Active', 'Cooling', 'Draining', 'Invalid', 'Disabled', 'Removed'][value] ?? null; return asString(value) }
function isActive(value: unknown): boolean { const state = enumName(value); return state === null || /^(active|enabled|on)$/i.test(state) }

function normalizePrincipal(value: unknown): Principal {
  const raw = asObject(value)
  const roles = asArray(pick(raw, 'roles')).map(asString).filter((role): role is string => role !== null)
  return { userName: asString(pick(raw, 'userName', 'username', 'user', 'displayName')) ?? '', role: asString(pick(raw, 'role')) ?? roles[0] ?? '' }
}

function normalizeAccount(value: unknown): Account {
  const raw = asObject(value); const status = asObject(pick(raw, 'status')); const state = enumName(pick(raw, 'state')) ?? enumName(pick(status, 'state'))
  return { id: asString(pick(raw, 'id', 'accountId')) ?? '', pluginKey: asString(pick(raw, 'pluginKey')) ?? '', platform: asString(pick(raw, 'platform', 'platformName')) ?? '', label: asString(pick(raw, 'label', 'displayName', 'name')), enabled: asBoolean(pick(raw, 'enabled')) ?? isActive(state), credentialKind: asString(pick(raw, 'credentialKind', 'credential_kind')) ?? 'custom', credential: asObject(pick(raw, 'credential', 'credentials')), state: state ?? undefined, expiresAt: asString(pick(raw, 'expiresAt', 'expires_at')) }
}

function normalizeProxy(value: unknown): ProxyEndpoint {
  const raw = asObject(value); const status = asObject(pick(raw, 'status')); const state = enumName(pick(raw, 'state')) ?? enumName(pick(status, 'state')) ?? 'Active'
  return { id: asString(pick(raw, 'id')) ?? '', subscriptionId: asString(pick(raw, 'subscriptionId', 'subscription_id')) ?? '', scheme: asString(pick(raw, 'scheme')) ?? 'http', host: asString(pick(raw, 'host')) ?? '', port: asNumber(pick(raw, 'port')) ?? 0, enabled: asBoolean(pick(raw, 'enabled')) ?? isActive(state), state, latencyMs: asNumber(pick(raw, 'latencyMs')) ?? 0, averageLatencyMs: asNumber(pick(raw, 'averageLatencyMs', 'avgLatencyMs')) ?? 0, averageSpeedBytesPerSecond: asNumber(pick(raw, 'averageSpeedBytesPerSecond')) ?? 0, compositeScore: asNumber(pick(raw, 'compositeScore')) ?? 0, lastProbeAt: asString(pick(raw, 'lastProbeAt', 'lastProbedAt')), probeStatus: asString(pick(raw, 'probeStatus')) ?? 'Unknown', probeConfigurationVersion: asNumber(pick(raw, 'probeConfigurationVersion')) ?? 0 }
}

function normalizeSubscription(value: unknown): ProxySubscription {
  const raw = asObject(value)
  return { id: asString(pick(raw, 'id')) ?? '', name: asString(pick(raw, 'name')) ?? '', url: asString(pick(raw, 'url')) ?? '', scheme: asString(pick(raw, 'scheme')) ?? 'http', enabled: asBoolean(pick(raw, 'enabled')) ?? true, refreshIntervalMinutes: asNumber(pick(raw, 'refreshIntervalMinutes')) ?? 60, refreshIntervalSeconds: asNumber(pick(raw, 'refreshIntervalSeconds')) ?? (asNumber(pick(raw, 'refreshIntervalMinutes')) ?? 60) * 60, lastRefreshAt: asString(pick(raw, 'lastRefreshAt', 'lastFetchedAt')), endpointCount: asNumber(pick(raw, 'endpointCount', 'lastFetchedCount')) ?? 0, lastError: asString(pick(raw, 'lastError')) }
}

function normalizePlugin(value: unknown): PluginDescriptor {
  const raw = asObject(value)
  const tasks = asArray(pick(raw, 'tasks')).map(item => { const task = asObject(item); return { name: asString(pick(task, 'name')) ?? '', cron: asString(pick(task, 'cron')) ?? '', description: asString(pick(task, 'description')) } })
  return { pluginKey: asString(pick(raw, 'pluginKey', 'name')) ?? '', name: asString(pick(raw, 'name', 'pluginKey')) ?? '', version: asString(pick(raw, 'version')) ?? '', description: asString(pick(raw, 'description')), runtime: asString(pick(raw, 'runtime')) ?? 'dotnet', state: asString(pick(raw, 'state')) ?? '', directoryPath: asString(pick(raw, 'directoryPath')) ?? '', loadedAt: asString(pick(raw, 'loadedAt')) ?? '', inFlight: asNumber(pick(raw, 'inFlight')) ?? 0, hasMainPage: asBoolean(pick(raw, 'hasMainPage')) ?? false, mainPageTitle: asString(pick(raw, 'mainPageTitle')), mainPageVersion: asString(pick(raw, 'mainPageVersion')), tasks, routes: asArray(pick(raw, 'routes')).map(asString).filter((route): route is string => route !== null), hasDashboard: asBoolean(pick(raw, 'hasDashboard')) ?? false, hasRealPage: asBoolean(pick(raw, 'hasRealPage')) ?? false, requiresBackend: asBoolean(pick(raw, 'requiresBackend')) ?? false, pageOnly: asBoolean(pick(raw, 'pageOnly')) ?? false, hasProviders: asBoolean(pick(raw, 'hasProviders')) ?? false }
}

function normalizeModelPlaza(value: unknown): ModelPlazaResponse {
  const raw = asObject(value)
  const models = asArray(pick(raw, 'models', 'data')).map(item => {
    const model = asObject(item)
    return {
      id: asString(pick(model, 'id')) ?? '',
      platform: asString(pick(model, 'platform')) ?? '',
      platformName: asString(pick(model, 'platformName', 'platform_name', 'platform')) ?? '',
      displayName: asString(pick(model, 'displayName', 'name', 'id')) ?? '',
      isFree: asBoolean(pick(model, 'isFree', 'is_free', 'free')) ?? false,
      contextWindow: asNumber(pick(model, 'contextWindow', 'context_window')) ?? 0,
      inputLimit: asNumber(pick(model, 'inputLimit', 'input_limit')) ?? 0,
      outputLimit: asNumber(pick(model, 'outputLimit', 'output_limit')) ?? 0,
      supportsReasoning: asBoolean(pick(model, 'supportsReasoning', 'reasoning')) ?? false,
      reasoningLevels: asArray(pick(model, 'reasoningLevels', 'reasoning_levels')).map(asString).filter((level): level is string => level !== null),
      reasoningTokenLimit: asNumber(pick(model, 'reasoningTokenLimit', 'reasoning_token_limit')) ?? null,
    }
  }).filter(model => model.id.length > 0)
  const platformResults = raw.platformResults
  if (!Array.isArray(platformResults) || !platformResults.every((item: unknown): item is ModelPlazaPlatformResult => {
    const { platform, modelCount, error } = asObject(item)
    return typeof platform === 'string' && platform.length > 0 && (
      (error === null && typeof modelCount === 'number' && Number.isSafeInteger(modelCount) && modelCount >= 0)
      || (modelCount === null && typeof error === 'string' && error.length > 0))
  })) throw new Error('宿主未返回有效的逐平台模型查询结果')
  return { updatedAt: asString(pick(raw, 'updatedAt', 'updated_at')) ?? '', source: asString(pick(raw, 'source')) ?? 'plugins', models, platformResults }
}

function normalizeMagpieUsage(value: unknown): MagpieUsage {
  const raw = asObject(value)
  const windows = asArray(raw.windows).map(item => {
    const window = asObject(item)
    return {
      name: asString(window.name) ?? '',
      used: asNumber(pick(window, 'used')) ?? null,
      resetsAt: asString(window.resetsAt) ?? '',
      resetSecs: asNumber(window.resetSecs) ?? 0,
      display: asString(window.display) ?? '',
      amount: asNumber(window.amount) ?? 0,
      limit: asNumber(window.limit) ?? 0,
      unit: asString(window.unit) ?? '',
      balance: asNumber(pick(window, 'balance')) ?? null,
      runsOutAt: asString(window.runsOutAt) ?? '',
      runsOut: asNumber(window.runsOut) ?? 0,
      aside: asBoolean(window.aside) ?? false,
    }
  }).filter(window => window.name.length > 0)
  const rawResets = raw.resets && typeof raw.resets === 'object' && !Array.isArray(raw.resets) ? asObject(raw.resets) : null
  return {
    plan: asString(raw.plan) ?? '',
    balance: asString(raw.balance) ?? '',
    error: asString(raw.error) ?? '',
    signIn: asString(raw.signIn) ?? '',
    resets: rawResets ? { count: asNumber(rawResets.count) ?? 0, until: asString(rawResets.until) ?? '' } : null,
    windows,
  }
}

function queryString(values: Record<string, unknown>): string {
  const params = new URLSearchParams()
  for (const [key, value] of Object.entries(values)) if (value !== undefined && value !== null && value !== '') params.set(key, value instanceof Date ? value.toISOString() : String(value))
  const text = params.toString(); return text ? `?${text}` : ''
}

async function sendRequest(path: string, init: ApiRequestInit = {}): Promise<Response> {
  const headers = new Headers(init.headers); const csrf = typeof document !== 'undefined' ? document.cookie.split('; ').find(item => item.startsWith('router_admin_csrf='))?.split('=').slice(1).join('=') : undefined
  if (csrf && ['POST', 'PUT', 'PATCH', 'DELETE'].includes((init.method ?? 'GET').toUpperCase())) headers.set('X-CSRF-Token', decodeURIComponent(csrf))
  let body = init.body
  if (body !== undefined && body !== null && typeof body !== 'string' && !(body instanceof FormData)) { headers.set('Content-Type', 'application/json'); body = JSON.stringify(body) }
  return fetch(path, { ...init, body: body as BodyInit | null | undefined, credentials: 'include', headers })
}

export async function request<T>(path: string, init: ApiRequestInit = {}): Promise<T> {
  const response = await sendRequest(path, init)
  const text = await response.text(); let payload: unknown
  if (text) { try { payload = JSON.parse(text) } catch { payload = text } }
  if (!response.ok) { const raw = asObject(payload); throw new ApiError(response.status, asString(raw.error) ?? `请求失败（${response.status}）`) }
  return payload as T
}

function page<T>(value: unknown, map: (value: unknown) => T): PageResult<T> { const raw = asObject(value); const items = asArray(raw.items ?? value).map(map); return { items, page: asNumber(raw.page) ?? 1, pageSize: asNumber(raw.pageSize) ?? 20, total: asNumber(raw.total) ?? items.length, totalPages: asNumber(raw.totalPages) ?? 1 } }

export const api = {
  privacySettings: () => request<PrivacySettings>('/api/admin/privacy/settings'),
  savePrivacySettings: (body: PrivacySettings) => request<PrivacySettings>('/api/admin/privacy/settings', { method: 'PUT', body }),
  privacyTest: (text: string) => request<{ report: PrivacyReport; text: string }>('/api/admin/privacy/test', { method: 'POST', body: { text } }),
  privacySummary: (range: ObservationRange) => request<PrivacySummary>(`/api/admin/privacy/summary${queryString(range)}`),
  privacyEvents: (params: ObservationRange & PageParams) => request<PageResult<ObservedRequest>>(`/api/admin/privacy/events${queryString(params)}`),
  traceTopology: (range: ObservationRange) => request<TraceTopology>(`/api/admin/traces/topology${queryString(range)}`),
  traceRequests: (params: ObservationRange & PageParams) => request<PageResult<ObservedRequest>>(`/api/admin/traces/requests${queryString(params)}`),
  traceRequest: (id: string) => request<ObservedRequest>(`/api/admin/traces/requests/${encodeURIComponent(id)}`),
  appearance: () => request<AppearanceSettings>('/api/appearance'),
  login: async (username: string, password: string) => normalizePrincipal(await request<unknown>('/api/admin/login', { method: 'POST', body: { username, password } })),
  logout: () => request<void>('/api/admin/logout', { method: 'POST' }),
  me: async () => normalizePrincipal(await request<unknown>('/api/admin/me')),
  hostVersion: () => request<{ version: string }>('/api/admin/version'),
  metrics: (params: { timezone?: string } = {}) => request<Metrics>(`/api/admin/dashboard${queryString(params)}`),
  analyticsOverview: (params: { fromUtc?: Date; toUtc?: Date; timezone?: string; platform?: string; model?: string } = {}) => request<{ range: AnalyticsReport; live: { activeConnections: number } }>(`/api/admin/analytics/overview${queryString(params)}`),
  analytics: (params: { fromUtc?: Date; toUtc?: Date; platform?: string; model?: string; bucket?: string } = {}) => request<AnalyticsReport>(`/api/admin/analytics${queryString(params)}`),
  logs: async (params: PageParams & { fromUtc?: Date; toUtc?: Date; platform?: string; model?: string; keyword?: string; outcome?: RequestLogOutcome | null } = {}) => page(await request<unknown>(`/api/admin/logs${queryString(params)}`), value => asObject(value) as unknown as RequestLog),
  taskLogs: async (params: PageParams & { fromUtc?: Date; toUtc?: Date; pluginKey?: string; platform?: string; taskName?: string; status?: string; keyword?: string } = {}) => page(await request<unknown>(`/api/admin/task-logs${queryString(params)}`), value => asObject(value) as unknown as TaskLog),
  platforms: async (): Promise<Platform[]> => (asArray(await request<unknown>('/api/admin/platforms')).map(asObject) as JsonObject[]).map(item => ({ name: asString(pick(item, 'name')) ?? '', pluginKey: asString(pick(item, 'pluginKey')) ?? '', displayName: asString(pick(item, 'displayName')) ?? '', probeEndpoint: asString(pick(item, 'probeEndpoint')), enabled: asBoolean(pick(item, 'enabled')) ?? true, magpie: asBoolean(pick(item, 'magpie')) ?? false, credentialKinds: asArray(pick(item, 'credentialKinds')).filter((kind): kind is string => typeof kind === 'string') })),
  pluginLogs: async (params: PageParams & { fromUtc?: Date; toUtc?: Date; pluginKey?: string; platform?: string; taskName?: string; level?: string; eventType?: string; keyword?: string } = {}) => page(await request<unknown>('/api/admin/plugin-logs' + queryString(params)), value => asObject(value) as unknown as PluginLog),
  accounts: async (params: PageParams & { pluginKey?: string; platform?: string; state?: string; keyword?: string } = {}) => page(await request<unknown>(`/api/admin/accounts${queryString(params)}`), normalizeAccount),
  saveAccount: (platform: string, payload: Record<string, unknown>) => request<Account>(`/api/admin/platforms/${encodeURIComponent(platform)}/accounts`, { method: 'POST', body: payload }),
  checkAccount: (id: string) => request<{ valid: boolean }>(`/api/admin/test/credentials/${encodeURIComponent(id)}`, { method: 'POST' }),
  deleteAccount: (id: string, pluginKey?: string) => request<void>(`/api/admin/accounts/${encodeURIComponent(id)}${queryString({ pluginKey })}`, { method: 'DELETE' }),
  proxies: async (params: PageParams & { subscriptionIds?: string[]; state?: string } = {}) => page(await request<unknown>(`/api/admin/proxies${queryString({ ...params, subscriptionIds: params.subscriptionIds?.join(',') })}`), normalizeProxy),
  subscriptions: async () => (asArray(await request<unknown>('/api/admin/proxy-subscriptions')).map(normalizeSubscription)),
  saveProxy: (payload: Record<string, unknown>) => request<ProxyEndpoint>('/api/admin/proxies', { method: 'POST', body: payload }),
  deleteProxy: (id: string) => request<void>(`/api/admin/proxies/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  probeProxy: (id: string) => request<ProxyProbeResult>(`/api/admin/proxies/${encodeURIComponent(id)}/probe`, { method: 'POST' }),
  saveSubscription: (payload: Record<string, unknown>) => request<ProxySubscription>('/api/admin/proxy-subscriptions', { method: 'POST', body: payload }),
  deleteSubscription: (id: string) => request<void>(`/api/admin/proxy-subscriptions/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  refreshSubscription: (id: string) => request<{ queued: boolean }>(`/api/admin/proxy-subscriptions/${encodeURIComponent(id)}/refresh`, { method: 'POST' }),
  plugins: async () => (asArray(await request<unknown>('/api/admin/plugins')).map(normalizePlugin)),
  pluginOrder: () => request<{ keys: string[] }>('/api/admin/plugins/order'),
  savePluginOrder: (keys: string[]) => request<{ keys: string[] }>('/api/admin/plugins/order', { method: 'PUT', body: { keys } }),
  pluginManifest: (pluginKey: string) => request<PluginDescriptor>(`/api/admin/plugins/${encodeURIComponent(pluginKey)}/manifest`),
  pluginPage: (pluginKey: string, direct = false) => request<string | MagpiePage | MagpieSubscription | MagpieDashboard | undefined>(
    '/api/admin/plugins/' + encodeURIComponent(pluginKey) + '/page' + (direct ? '?direct=true' : '')),
  pluginOptions: (pluginKey: string) => request<Record<string, unknown>>(
    '/api/admin/plugins/' + encodeURIComponent(pluginKey) + '/options'),
  savePluginOptions: (pluginKey: string, options: Record<string, unknown>) => request<Record<string, unknown>>(
    '/api/admin/plugins/' + encodeURIComponent(pluginKey) + '/options', { method: 'PUT', body: options }),
  dashboardMappings: () => request<DashboardMapping[]>('/api/admin/magpie/dashboards'),
  dashboardProxy: (pluginKey: string) => request<DashboardProxy>(
    '/api/admin/magpie/dashboards/' + encodeURIComponent(pluginKey) + '/proxy', { method: 'POST' }),
  dashboardStatus: (key: string, revision: string, signal: AbortSignal) => request<DashboardStatus>(
    '/api/admin/magpie/dashboards/' + encodeURIComponent(key) + '/status?revision=' + encodeURIComponent(revision), { signal }),
  saveDashboardMapping: (pluginKey: string, edit: DashboardEdit, revision: string) => request<DashboardMapping[]>(
    '/api/admin/magpie/dashboards/' + encodeURIComponent(pluginKey), { method: 'PUT', body: { ...edit, revision } }),
  runPluginTask: (pluginKey: string, taskName: string) => request<void>(`/api/admin/plugins/${encodeURIComponent(pluginKey)}/tasks/${encodeURIComponent(taskName)}/run`, { method: 'POST' }),
  reloadPlugins: (pluginKey?: string) => request<PluginReloadResult[]>(`/api/admin/plugins${pluginKey ? '/' + encodeURIComponent(pluginKey) : ''}/reload?details=true`, { method: 'POST' }),
  uploadPlugin: async (file: File) => {
    const body = new FormData()
    body.append('file', file)
    return normalizePlugin(await request<unknown>('/api/admin/plugins/upload', { method: 'POST', body }))
  },
  setPluginEnabled: (pluginKey: string, enabled: boolean) => request<PluginDescriptor>(`/api/admin/plugins/${encodeURIComponent(pluginKey)}/state`, { method: 'POST', body: { enabled } }),
  deletePlugin: (pluginKey: string) => request<void>(`/api/admin/plugins/${encodeURIComponent(pluginKey)}`, { method: 'DELETE' }),
  pluginRepositories: () => request<PluginRepository[]>('/api/admin/plugin-repositories'),
  magpieSources: () => request<MagpieSources>('/api/admin/magpie/sources'),
  addMagpieSource: (body: Omit<MagpieSource, 'id'>) => request<MagpieSource>('/api/admin/magpie/sources', { method: 'POST', body }),
  removeMagpieSource: (id: string) => request<boolean>('/api/admin/magpie/sources/' + encodeURIComponent(id), { method: 'DELETE' }),
  magpieMarket: (source: string) => request<MagpieListing[]>('/api/admin/magpie/market?source=' + encodeURIComponent(source)),
  magpieStats: () => request<Record<string, { users: number; likes: number }>>('/api/admin/magpie/stats'),
  resolveMagpie: (body: MagpieSelection) => request<MagpieListing>('/api/admin/magpie/resolve', { method: 'POST', body }),
  installMagpie: (body: MagpieSelection) => request<PluginDescriptor>('/api/admin/magpie/install', { method: 'POST', body }),
  setMagpieOption: (id: string, provider: string, key: string, value: boolean) =>
    request<boolean>('/api/admin/magpie/' + encodeURIComponent(id) + '/option', { method: 'PUT', body: { provider, key, value } }),
  magpieModelFilters: () => request<Record<string, Record<string, MagpieModelFilter>>>('/api/admin/magpie/model-filters'),
  magpieModelFilter: (id: string) =>
    request<MagpieModelFilterConfig>(`/api/admin/magpie/${encodeURIComponent(id)}/model-filter`),
  setMagpieModelFilter: (id: string, provider: string, models: string[], noModels: boolean) =>
    request<MagpieModelFilter>(`/api/admin/magpie/${encodeURIComponent(id)}/model-filter`, {
      method: 'PUT', body: { provider, models, noModels },
    }),
  magpieLogin: <T>(id: string, body: Record<string, unknown>, signal: AbortSignal) =>
    request<T>(`/api/admin/magpie/${encodeURIComponent(id)}/login`, { method: 'POST', body, signal }),
  magpiePublicLoginProviders: (signal?: AbortSignal) =>
    request<MagpiePublicLoginProvider[]>('/api/magpie/login/providers', { signal }),
  magpiePublicLogin: <T>(id: string, body: Record<string, unknown>, signal: AbortSignal) =>
    request<T>(`/api/magpie/login/${encodeURIComponent(id)}`, { method: 'POST', body, signal }),
  magpieUsage: async (id: string, provider: string, accountId: string, signal?: AbortSignal) =>
    normalizeMagpieUsage(await request<unknown>(
      `/api/admin/magpie/${encodeURIComponent(id)}/usage${queryString({ provider, accountId })}`, { signal })),
  magpieCheckins: () => request<MagpieCheckins>('/api/admin/magpie/checkins'),
  setMagpieCheckin: (id: string, provider: string, enabled: boolean) =>
    request<boolean>('/api/admin/magpie/' + encodeURIComponent(id) + '/checkin',
      { method: 'PUT', body: { provider, enabled } }),
  runMagpieCheckin: (id: string, provider: string) =>
    request<MagpieCheckinRun>('/api/admin/magpie/' + encodeURIComponent(id) + '/checkin',
      { method: 'POST', body: { provider } }),
  addPluginRepository: (owner: string, repo: string) => request<PluginRepository>('/api/admin/plugin-repositories', { method: 'POST', body: { owner, repo } }),
  pluginReleases: (owner: string, repo: string) => request<PluginReleaseSummary[]>(`/api/admin/plugin-repositories/${encodeURIComponent(owner)}/${encodeURIComponent(repo)}/releases`),
  pluginReleaseIndex: (owner: string, repo: string, tag: string) => request<PluginReleaseIndex>(`/api/admin/plugin-repositories/${encodeURIComponent(owner)}/${encodeURIComponent(repo)}/releases/${encodeURIComponent(tag)}`),
  installPlugins: (owner: string, repo: string, tag: string, pluginIds: string[]) => request<{ installed: string[] }>('/api/admin/plugin-repositories/install', { method: 'POST', body: { owner, repo, tag, pluginIds } }),
  pluginInstallations: () => request<PluginInstallation[]>('/api/admin/plugin-installations'),
  pluginUpdates: () => request<PluginAvailableUpdate[]>('/api/admin/plugin-updates'),
  models: () => request<{ data: ModelDescriptor[] }>('/v1/models'),
  modelMappings: () => request<ModelMapping[]>('/api/admin/model-mappings'),
  previewModelMapping: (draft: ModelMapping) => request<MappingPreviewTarget[]>('/api/admin/model-mappings/preview', { method: 'POST', body: draft }),
  saveModelMapping: (mapping: ModelMapping) => request<ModelMapping>(mapping.id ? `/api/admin/model-mappings/${encodeURIComponent(mapping.id)}` : '/api/admin/model-mappings', { method: mapping.id ? 'PUT' : 'POST', body: mapping }),
  deleteModelMapping: (id: string) => request<void>(`/api/admin/model-mappings/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  modelPlaza: async () => normalizeModelPlaza(await request<unknown>('/api/admin/model-plaza')),
  refreshModelPlaza: async (platform?: string) => normalizeModelPlaza(await request<unknown>(`/api/admin/model-plaza/refresh${queryString({ platform })}`, { method: 'POST' })),
  refreshModelMetadata: () => request<{ updatedAt: string; modelCount: number; protocolCount: number; protocolsUpdatedAt: string | null }>('/api/admin/model-metadata/refresh', { method: 'POST' }),
  apiKey: () => request<{ key: string }>('/api/admin/api-key'),
  rawApiKey: () => request<{ key: string }>('/api/admin/api-key/raw'),
  rotateApiKey: () => request<{ key: string }>('/api/admin/api-key/rotate', { method: 'POST' }),
  config: () => request<ConfigSnapshot>('/api/admin/config'),
  saveConfig: (payload: Record<string, unknown>) => request<ConfigSnapshot>('/api/admin/config', { method: 'PUT', body: payload }),
  logMigrationStatus: () => request<LogMigrationStatus>('/api/admin/log-migration'),
  logMigrationStart: () => request<LogMigrationStatus>('/api/admin/log-migration', { method: 'POST' }),
  v1Request: async (path: string, payload: Record<string, unknown>, key: string): Promise<V1TestResult> => {
    const response = await sendRequest(path, {
      method: 'POST',
      headers: { Authorization: `Bearer ${key}` },
      body: payload,
    })
    const contentType = response.headers.get('content-type') ?? ''
    // 语音合成返回二进制音频：换成 Blob URL 供 <audio> 试听，正文留给错误响应。
    if (contentType.toLowerCase().startsWith('audio/')) {
      const blob = await response.blob()
      return { status: response.status, body: '', contentType, audio: { url: URL.createObjectURL(blob), size: blob.size } }
    }
    // 测试窗口保留成功及失败响应的原始正文，不解析 JSON 或提取 error。
    return { status: response.status, body: await response.text(), contentType, audio: null }
  },
}
