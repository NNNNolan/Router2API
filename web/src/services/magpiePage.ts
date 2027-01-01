import { api, type AnalyticsBucket, type MagpiePage } from './api'
import type { PluginAppearance } from './pluginAppearance'
import pageStyles from './magpiePage.css?raw'

// 在独立沙箱里执行，序列化后不能引用模块变量。
function installMagpieBridge(channel: string, dashboard: boolean, service: string) {
  type Theme = { lang: string; dark: boolean; mode: string }
  const listeners = new Set<(value: Theme) => void>()
  let theme: Theme | undefined
  let ready!: (theme: Theme) => void
  const initialized = new Promise<Theme>(resolve => { ready = resolve })

  function call(action: string, name?: string, params?: unknown) {
    return new Promise((resolve, reject) => {
      const { port1, port2 } = new MessageChannel()
      port1.onmessage = ({ data }) => {
        port1.close()
        if (data.error) reject(new Error(data.error))
        else resolve(data.body)
      }
      parent.postMessage({ type: 'magpie-request', channel, action, name, params }, '*', [port2])
    })
  }

  Object.assign(window, { magpie: {
    ready: initialized,
    get theme() { return theme },
    onTheme(listener: (value: Theme) => void) {
      listeners.add(listener)
      return () => listeners.delete(listener)
    },
    options: { get: () => call('get'), set: (value: unknown) => call('set', undefined, value) },
    ...(service ? { service } : {}),
    ...(dashboard ? { open: (url: string) => call('open', url) } : {}),
    read: (name: string, params: unknown) => call('read', name, params),
  } })
  window.addEventListener('message', event => {
    if (event.source !== parent || event.data?.type !== 'router2api-appearance') return
    const { colors, colorMode } = event.data.appearance as PluginAppearance
    theme = { lang: 'zh', dark: colorMode === 'dark', mode: colorMode }
    const root = document.documentElement
    // 部分 WebView 的子文档视口比 iframe 实际可见区域宽。
    if (event.data.width > 0) root.style.maxWidth = event.data.width + 'px'
    root.lang = theme.lang
    root.dataset.mode = colorMode
    root.style.colorScheme = colorMode
    const palette = {
      bg: colors.background, card: colors.surface, fg: colors.text, muted: colors.muted, line: colors.border,
      heading: theme.dark ? '#f9fafb' : '#141b2b', accent: theme.dark ? '#87afff' : '#285ee1', red: theme.dark ? '#ff8585' : '#b91c1c',
    }
    for (const [name, value] of Object.entries(palette)) root.style.setProperty('--magpie-' + name, value)
    ready(theme)
    for (const listener of listeners) listener(theme)
  })
  parent.postMessage({ type: 'router2api-appearance-ready' }, '*')
}

const media: Record<string, string> = {
  js: 'text/javascript', css: 'text/css', svg: 'image/svg+xml', png: 'image/png', jpg: 'image/jpeg', webp: 'image/webp',
}

export function prepareMagpiePage(page: MagpiePage) {
  const channel = crypto.getRandomValues(new Uint32Array(4)).join('-')
  let serviceUrl = ''
  if (page.serviceUrl) {
    const url = new URL(page.serviceUrl, window.location.origin)
    if (url.origin !== window.location.origin || !url.pathname.startsWith('/api/magpie/page-service/'))
      throw new Error('无效的 Magpie 页面服务地址')
    serviceUrl = url.href
  }
  const metadata = {
    channel,
    permissions: page.permissions,
    options: page.options,
    pageOnly: !!page.pageOnly,
    hasDashboard: !!page.hasDashboard,
    hasRealPage: page.hasRealPage ?? !page.pageOnly,
    requiresBackend: !!page.requiresBackend,
    externalTitle: page.externalTitle ?? null,
    defaultPort: page.defaultPort ?? null,
  }
  if (page.pageOnly && page.externalTitle) return { ...metadata, srcdoc: '' }
  // 使用无浏览上下文的文档，避免解析原始 HTML 时在管理页加载资源。
  const doc = document.implementation.createHTMLDocument()
  doc.documentElement.innerHTML = page.html
  doc.querySelectorAll('base,meta[http-equiv],iframe,object,embed,script:not([src]),link:not([rel="stylesheet"])').forEach(el => el.remove())
  const csp = doc.createElement('meta')
  csp.httpEquiv = 'Content-Security-Policy'
  csp.content = "default-src 'none'; script-src data:; style-src data: 'unsafe-inline'; img-src data:; connect-src 'none'; frame-src 'none'; base-uri 'none'; form-action 'none'"
  doc.head.prepend(csp)
  let budget = 16 * 1024 * 1024
  for (const el of doc.querySelectorAll('script[src],link[href],img[src]')) {
    const attr = el.localName === 'link' ? 'href' : 'src'
    const path = el.getAttribute(attr)!.replace(/^\.\//, '')
    if (path === '_magpie/bridge.js' && el.localName === 'script') {
      el.remove()
      continue
    }
    const mime = media[path.split('.').pop()!]
    if (!mime || !Object.hasOwn(page.files, path) || path.split('/').includes('..') || /[:\\]|^\//.test(path))
      throw new Error('缺少本地资源或引用了外部地址：' + path.slice(0, 160))
    const data = page.files[path]!
    budget -= data.length
    if (budget < 0) throw new Error('页面引用的资源过大')
    el.setAttribute(attr, 'data:' + mime + ';base64,' + data)
  }
  const bridge = doc.createElement('script')
  const source = '(' + installMagpieBridge.toString() + ')(' + JSON.stringify(channel) + ',' +
    !!page.hasDashboard + ',' + JSON.stringify(serviceUrl) + ')'
  bridge.src = 'data:text/javascript;charset=utf-8,' + encodeURIComponent(source)
  csp.after(bridge)
  const styles = doc.createElement('style')
  styles.textContent = pageStyles
  doc.head.append(styles)
  return { ...metadata, srcdoc: '<!doctype html>' + doc.documentElement.outerHTML }
}

export function dashboardAddress(value: string) {
  const raw = value.trim()
  if (!raw) return ''
  if (!/^https?:\/\//i.test(raw) || !URL.canParse(raw)) throw new Error('请输入完整的 HTTP 或 HTTPS 看板地址')
  const url = new URL(raw)
  if (url.username || url.password || url.search || url.hash) throw new Error('看板地址请去掉账号、密码、查询参数和片段')
  return url.href
}

const pageReads = new Set(['usage:summary', 'usage:day', 'providers:list'])

function readParams(value: unknown): Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? value as Record<string, unknown> : {}
}

function localDate(date: Date, timeZone: string) {
  const parts: Record<string, string> = {}
  for (const part of new Intl.DateTimeFormat('en-US', {
    timeZone, year: 'numeric', month: '2-digit', day: '2-digit',
  }).formatToParts(date)) parts[part.type] = part.value
  return `${parts.year}-${parts.month}-${parts.day}`
}

function validDate(value: string) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) return false
  const [year, month, day] = value.split('-').map(Number)
  const date = new Date(Date.UTC(year, month - 1, day))
  return date.getUTCFullYear() === year && date.getUTCMonth() === month - 1 && date.getUTCDate() === day
}

function shiftDate(value: string, days: number) {
  return new Date(Date.parse(value + 'T00:00:00Z') + days * 86_400_000).toISOString().slice(0, 10)
}

function resolveTimeZone(value: unknown) {
  const local = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
  if (value === undefined || value === null || value === '') return local
  if (typeof value !== 'string' || value.length > 64) throw new Error('无效的时区')
  try {
    new Intl.DateTimeFormat('en-US', { timeZone: value })
    return value
  } catch {
    throw new Error('无效的时区')
  }
}

function zoneDateUtc(value: string, timeZone: string) {
  const [year, month, day] = value.split('-').map(Number)
  const target = Date.UTC(year, month - 1, day)
  const formatter = new Intl.DateTimeFormat('en-US', {
    timeZone, year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23',
  })
  let timestamp = target
  for (let i = 0; i < 3; i++) {
    const parts: Record<string, string> = {}
    for (const part of formatter.formatToParts(new Date(timestamp))) parts[part.type] = part.value
    const observed = Date.UTC(Number(parts.year), Number(parts.month) - 1, Number(parts.day),
      Number(parts.hour), Number(parts.minute), Number(parts.second))
    const offset = observed - Math.floor(timestamp / 1000) * 1000
    if (!offset) break
    timestamp = target - offset
  }
  return new Date(timestamp)
}

function dayTotals(calls: number, errors: number, input: number, output: number) {
  return {
    calls, errors, input, output, cacheRead: 0, cacheWrite: 0, reasoning: 0,
    cost: 0, unpriced: 0, cacheUnknown: 0,
  }
}

function groupDays(buckets: AnalyticsBucket[], timeZone: string, date: string) {
  const days = new Map<string, { calls: number; errors: number; input: number; output: number }>()
  for (const bucket of buckets) {
    const key = localDate(new Date(bucket.startUtc), timeZone)
    if (key > date) continue
    const day = days.get(key) ?? { calls: 0, errors: 0, input: 0, output: 0 }
    day.calls += bucket.requests ?? 0
    day.errors += bucket.failures ?? 0
    day.input += bucket.inputTokens ?? 0
    day.output += bucket.outputTokens ?? 0
    days.set(key, day)
  }
  return days
}

function sortedModels(models: { model: string; calls: number; input: number; output: number }[]) {
  return models.sort((a, b) =>
    b.input + b.output - a.input - a.output || b.calls - a.calls || a.model.localeCompare(b.model))
}

async function usageSummary(params: Record<string, unknown>) {
  const rawPeriod = params.period
  if (rawPeriod !== undefined && rawPeriod !== null && typeof rawPeriod !== 'string') throw new Error('不支持该统计周期')
  const period = rawPeriod || 'today'
  if (period !== 'today' && period !== '7d' && period !== '30d') throw new Error('不支持该统计周期')
  const toUtc = new Date()
  const fromUtc = new Date(toUtc)
  fromUtc.setHours(0, 0, 0, 0)
  fromUtc.setDate(fromUtc.getDate() - { today: 0, '7d': 6, '30d': 29 }[period])
  const report = await api.analytics({ fromUtc, toUtc, bucket: 'day' })
  const models = sortedModels((report.models ?? []).map(model => ({
    model: model.name, calls: model.requests ?? 0, input: model.inputTokens ?? 0, output: model.outputTokens ?? 0,
  }))).slice(0, 20).map(model => ({ ...model, cost: 0 }))
  return {
    period, since: report.fromUtc, calls: report.requests ?? 0, errors: report.failures ?? 0,
    input: report.inputTokens ?? 0, output: report.outputTokens ?? 0, cacheRead: 0, cost: 0, models,
  }
}

async function usageDay(params: Record<string, unknown>) {
  const timeZone = resolveTimeZone(params.tz)
  const today = localDate(new Date(), timeZone)
  const rawDate = params.date
  if (rawDate !== undefined && rawDate !== null && typeof rawDate !== 'string') throw new Error('日期格式无效，应为 YYYY-MM-DD')
  const date = rawDate || today
  if (!validDate(date)) throw new Error('日期格式无效，应为 YYYY-MM-DD')
  if (date > today) throw new Error('日期不能晚于今天')
  const rawFrom = params.from
  if (rawFrom !== undefined && rawFrom !== null && typeof rawFrom !== 'string') throw new Error('起始日期格式无效，应为 YYYY-MM-DD')
  const fromParam = rawFrom ?? ''
  if (fromParam !== '' && fromParam !== 'all' && !validDate(fromParam)) throw new Error('起始日期格式无效，应为 YYYY-MM-DD')
  if (fromParam !== '' && fromParam !== 'all' && fromParam > date) throw new Error('起始日期不能晚于结束日期')

  const query = (start: string, end: string) => api.analytics({
    fromUtc: zoneDateUtc(start, timeZone), toUtc: zoneDateUtc(shiftDate(end, 1), timeZone), bucket: 'day',
  })
  const rangeStart = fromParam === 'all' ? '2000-01-01' : fromParam || date
  const report = await query(rangeStart, date)
  const historyStart = shiftDate(date, -370)
  const history = fromParam === 'all' || rangeStart <= historyStart ? report : await query(historyStart, date)
  const historyDays = groupDays(history.buckets ?? [], timeZone, date)
  const days = [...historyDays.entries()]
    .filter(([key, day]) => key >= historyStart && day.calls > 0)
    .sort(([left], [right]) => left.localeCompare(right))
    .map(([key, day]) => ({ date: key, calls: day.calls, tokens: day.input + day.output, cost: 0 }))

  let from = fromParam === '' ? date : fromParam
  if (fromParam === 'all') {
    const first = [...groupDays(report.buckets ?? [], timeZone, date).entries()]
      .filter(([, day]) => day.calls > 0)
      .map(([key]) => key)
      .sort()[0]
    from = first ?? date
  }

  const totals = dayTotals(report.requests ?? 0, report.failures ?? 0, report.inputTokens ?? 0, report.outputTokens ?? 0)
  const models = sortedModels((report.models ?? []).map(model => ({
    model: model.name, calls: model.requests ?? 0, input: model.inputTokens ?? 0, output: model.outputTokens ?? 0,
  })))
  const agents = totals.calls === 0 ? [] : [{
    id: '', name: '', icon: 'generic', ...totals,
    models: models.slice(0, 12).map(model => ({
      model: model.model, provider: '', providerName: '', icon: 'generic',
      ...dayTotals(model.calls, 0, model.input, model.output),
    })),
    ...(models.length > 12 ? { moreModels: models.length - 12 } : {}),
  }]
  return { from, date, today, ...totals, agents, days, icons: {}, currency: 'USD', rate: 0 }
}

export function magpieRequests(key: string, page: ReturnType<typeof prepareMagpiePage>, dashboardUrl = '') {
  let lastWrite = 0
  return async function handle({ action, name, params }: { action: string; name?: string; params?: Record<string, unknown> }) {
    if (action === 'get') {
      const options = { ...await api.pluginOptions(key) }
      delete options.dashboardUrl
      // 看板地址只能由服务端看板配置提供，插件自己的 options 不能扩大可打开的范围。
      return page.hasDashboard ? { ...options, dashboardUrl } : options
    }
    if (action === 'open') {
      if (!page.hasDashboard || !dashboardUrl || typeof name !== 'string' || dashboardAddress(name) !== dashboardUrl)
        throw new Error('仅可打开管理页指定的看板地址')
      if (!navigator.userActivation?.isActive) throw new Error('请点击页面上方的看板链接')
      const tab = window.open('about:blank', '_blank')
      if (!tab) throw new Error('浏览器拦截了新窗口，请点击页面上方的看板链接')
      tab.opener = null
      const link = tab.document.createElement('a')
      link.rel = 'noreferrer'
      link.href = dashboardUrl
      link.click()
      return { ok: true }
    }
    if (action === 'set') {
      if (!params || Object.getPrototypeOf(params) !== Object.prototype) throw new Error('偏好设置必须是对象')
      if (Object.prototype.hasOwnProperty.call(params, 'dashboardUrl')) throw new Error('看板地址只能由管理页设置')
      if (Date.now() - lastWrite < 1000) throw new Error('偏好设置每秒只能保存一次')
      const text = JSON.stringify(params)
      if (new TextEncoder().encode(text).length > 16_384) throw new Error('偏好设置过大')
      const saved = await api.savePluginOptions(key, params)
      lastWrite = Date.now()
      return saved
    }
    if (action !== 'read' || typeof name !== 'string' || !page.permissions.includes(name) || !pageReads.has(name))
      throw new Error('页面没有该读取权限')
    const input = readParams(params)
    if (name === 'providers:list') {
      return (await api.platforms()).map(platform => ({
        id: platform.name, name: platform.displayName || platform.name,
      }))
    }
    return name === 'usage:summary' ? usageSummary(input) : usageDay(input)
  }
}
