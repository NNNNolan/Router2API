import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, expect, it, vi } from 'vitest'
import { api, type DashboardMapping } from '@/services/api'
import { dashboardAddress, magpieRequests, prepareMagpiePage } from '@/services/magpiePage'
import { readDashboard } from '@/services/magpieDashboard'
import AdminLayout from '@/layouts/AdminLayout.vue'
import styles from '@/styles.css?raw'
import PluginPage from './PluginPage.vue'
import MagpieDashboard from './MagpieDashboard.vue'

vi.mock('naive-ui', async importOriginal => ({
  ...await importOriginal<typeof import('naive-ui')>(),
  useMessage: () => ({ success: vi.fn(), error: vi.fn() }),
  useDialog: () => ({ warning: vi.fn() }),
}))

let view: VueWrapper | undefined
let client: QueryClient | undefined
let sheet: HTMLStyleElement | undefined
const usagePage = {
  html: '<html><head><script src="_magpie/bridge.js"></script><script src="./app.js" defer></script><script>inline()</script></head><body></body></html>',
  files: { 'app.js': btoa('magpie.ready') }, permissions: ['usage:summary'], options: { period: 'today' },
}

it('订阅页展示同包的两个平台，按选中的平台登录并按插件过滤账号', async () => {
  const pluginKey = 'magpie-opencode-workbuddy-auth'
  vi.spyOn(api, 'pluginPage').mockResolvedValue({ kind: 'magpie-subscription', name: 'WorkBuddy / WorkBuddy AI', version: '0.2.92' })
  const platforms = ['workbuddy', 'workbuddy-ai'].map((name, index) => ({ name, displayName: index ? 'WorkBuddy AI' : 'WorkBuddy', enabled: true, pluginKey, probeEndpoint: null }))
  vi.spyOn(api, 'platforms').mockResolvedValue(platforms)
  vi.spyOn(api, 'accounts').mockResolvedValue({ items: [], total: 0, page: 1, pageSize: 20, totalPages: 1 })
  const login = vi.spyOn(api, 'magpieLogin').mockResolvedValueOnce(platforms.map(p => ({ id: p.name, name: p.displayName, methods: [{ type: 'oauth', label: '浏览器登录' }] }))).mockResolvedValue({ prompt: null })
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/plugins/:pluginKey', component: PluginPage }] })
  await router.push('/plugins/' + pluginKey)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], { theme: 'minimal', colorMode: 'light' })
  view = mount(PluginPage, { global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]], stubs: { NModal: true, ResponsiveFilterPanel: true } } })
  await flushPromises()
  expect(view.find('iframe').exists()).toBe(false)
  expect(view.text()).toContain('Magpie 订阅 · v0.2.92')
  const button = (label: string) => view!.findAll('button').find(item => item.text() === label)!
  await button('WorkBuddy AI').trigger('click')
  await flushPromises()
  expect(api.accounts).toHaveBeenLastCalledWith(expect.objectContaining({ pluginKey, platform: 'workbuddy-ai' }))
  await button('账号与设置').trigger('click')
  await flushPromises()
  expect(login).toHaveBeenLastCalledWith(pluginKey, expect.objectContaining({ action: 'prompt', provider: 'workbuddy-ai' }), expect.any(AbortSignal))
})

it('Magpie 页面仅加载包内脚本和独立桥，拒绝外部资源及普通插件任务', async () => {
  expect(() => prepareMagpiePage({ ...usagePage, html: '<script src="https://example.org/a.js"></script>' })).toThrow('外部地址')
  vi.spyOn(api, 'pluginPage').mockResolvedValue(usagePage)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/plugins/:pluginKey', component: PluginPage }] })
  await router.push('/plugins/magpie-page-usage')
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], { theme: 'minimal', colorMode: 'light' })
  view = mount(PluginPage, { attachTo: document.body, global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]] } })
  await flushPromises()
  const frame = view.get('iframe')
  expect(view.find('.dashboard-bar').exists()).toBe(false)
  expect(frame.attributes('sandbox')).toBe('allow-scripts')
  const html = frame.attributes('srcdoc')!
  expect(html).toContain('Content-Security-Policy')
  expect(html).toContain('data:text/javascript;base64,' + usagePage.files['app.js'])
  expect(html).toContain('magpie-request')
  expect(html).toContain('button[type=submit]')
  expect(html).toContain('prefers-reduced-motion')
  expect(html).not.toContain('inline()')
  expect(html).not.toContain('window.Router2API')
  const fetchSpy = vi.spyOn(window, 'fetch')
  const source = (frame.element as HTMLIFrameElement).contentWindow!
  window.dispatchEvent(new MessageEvent('message', { source, data: { type: 'router2api-task', task: 'run' } }))
  expect(fetchSpy).not.toHaveBeenCalled()
})

it('Magpie 页面按日用量权限也展示宿主用量说明', async () => {
  vi.spyOn(api, 'pluginPage').mockResolvedValue({ ...usagePage, permissions: ['usage:day'] })
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/plugins/:pluginKey', component: PluginPage }] })
  await router.push('/plugins/magpie-page-day-card')
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], { theme: 'minimal', colorMode: 'light' })
  view = mount(PluginPage, { global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]] } })
  await flushPromises()
  expect(view.find('.usage-note').exists()).toBe(true)
})

it('已配置的面板走管理员转发，在沙箱内加载脚本、模块和样式，拒绝站外地址', async () => {
  const key = 'magpie-page-status'
  const prefix = '/api/admin/plugins/' + key + '/dashboard/'
  const files: Record<string, string> = {
    '': '<link rel="stylesheet" href="/base.css"><script type="module" src="js/app.js"></script>',
    'base.css': 'body { color: blue }',
    'js/app.js': 'import { status } from "./data.js"; document.title = status',
    'js/data.js': 'export const status = "OK"',
  }
  const fetch = vi.spyOn(window, 'fetch').mockImplementation(async path => {
    const name = String(path).slice(prefix.length)
    return new Response(files[name], { headers: { 'X-Panel-Media-Type': name ? 'text/plain' : 'text/html' } })
  })
  vi.spyOn(api, 'pluginPage').mockResolvedValue({ kind: 'magpie-dashboard', revision: 'first' })
  vi.spyOn(api, 'dashboardMappings').mockResolvedValue([])
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/plugins/:pluginKey', component: PluginPage }] })
  await router.push('/plugins/' + key)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], { theme: 'minimal', colorMode: 'light' })
  view = mount(PluginPage, { global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]] } })
  await vi.waitFor(() => expect(view!.find('iframe').exists()).toBe(true))
  expect(view.find('.dashboard-link').exists()).toBe(false)
  expect(view.get('iframe').attributes('sandbox')).toBe('allow-scripts')
  const html = view.get('iframe').attributes('srcdoc')!
  expect(html).toContain('Content-Security-Policy')
  expect(html).toContain('data:text/css')
  expect(html).toContain('https://panel.invalid/js/data.js')
  expect(fetch.mock.calls.map(([url]) => url)).toEqual(Object.keys(files).map(name => prefix + name))
  const signal = new AbortController().signal
  await expect(readDashboard(key, '//another.invalid/', signal, 'first')).rejects.toThrow('看板自身')
  expect(fetch).toHaveBeenCalledTimes(4)
  fetch.mockResolvedValueOnce(new Response('', { status: 401 }))
  await expect(readDashboard(key, '/data?day=1', signal, 'first')).rejects.toThrow('重新登录')
  expect(fetch).toHaveBeenLastCalledWith(prefix + 'data?day=1', expect.objectContaining({ redirect: 'error' }))
  const first = view.get('iframe').element
  const check = () => client!.refetchQueries({ queryKey: ['plugin-page', key] })
  await check()
  expect(view.get('iframe').element).toBe(first)
  vi.mocked(api.pluginPage).mockResolvedValue({ kind: 'magpie-dashboard', revision: 'second' })
  await check()
  await vi.waitFor(() => expect(view!.get('iframe').element).not.toBe(first))
  expect(fetch).toHaveBeenLastCalledWith(prefix + 'js/data.js', expect.objectContaining({ headers: { 'X-Panel-Revision': 'second' } }))
  vi.mocked(api.pluginPage).mockResolvedValueOnce({ ...usagePage, pageOnly: true, hasDashboard: true }).mockResolvedValueOnce(undefined)
  await check()
  await flushPromises()
  expect(view.find('.dashboard-bar').exists()).toBe(true)
  const direct = view.get('iframe').element
  await check()
  expect(api.pluginPage).toHaveBeenLastCalledWith(key, true)
  expect(view.get('iframe').element).toBe(direct)
})

it('看板连接中断时定时重试，恢复后挂载页面，鉴权失败时停止自动重试', async () => {
  const fetch = vi.spyOn(window, 'fetch')
    .mockResolvedValueOnce(Response.json({ error: '服务暂不可用', retryable: true }, { status: 502 }))
    .mockResolvedValueOnce(new Response('', { status: 401 }))
    .mockResolvedValueOnce(new Response('<main>可访问</main>', { headers: { 'X-Panel-Media-Type': 'text/html' } }))
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
  try {
    view = mount(MagpieDashboard, { props: { pluginKey: 'magpie-page-status', revision: 'test' }, global: { stubs: { RouterLink: true } } })
    await flushPromises()
    expect(view.get('[role="status"]').text()).toContain('自动重试')
    await vi.advanceTimersByTimeAsync(3000)
    await flushPromises()
    expect(view.text()).toContain('重新登录')
    await vi.advanceTimersByTimeAsync(10000)
    expect(fetch).toHaveBeenCalledTimes(2)
    await view.get('button').trigger('click')
    await flushPromises()
    expect(view.get('iframe').attributes('srcdoc')).toContain('可访问')
  } finally { vi.useRealTimers() }
})

it('独立看板通过服务端映射保存和清除地址，阻止非网页链接且不写浏览器存储', async () => {
  let mappings: DashboardMapping[] = [{
    pluginKey: 'dashboard-a', name: 'Dashboard A', address: 'http://localhost:4321/', invalid: false, revision: 'rev-a', monitoring: false, observation: null,
  }]
  vi.spyOn(api, 'pluginPage').mockImplementation(async key => key === 'dashboard-b'
    ? { ...usagePage, pageOnly: true, hasDashboard: true, hasRealPage: false, externalTitle: 'WorkBuddy Plus' }
    : { ...usagePage, pageOnly: true, hasDashboard: true })
  vi.spyOn(api, 'dashboardMappings').mockImplementation(async () => mappings)
  const save = vi.spyOn(api, 'saveDashboardMapping').mockImplementation(async (key, edit, revision) => {
    const current = mappings.find(row => row.pluginKey === key)
    expect(revision).toBe(current?.revision ?? '')
    const address = 'address' in edit ? edit.address || null : current?.address ?? null
    mappings = [...mappings.filter(row => row.pluginKey !== key), {
      pluginKey: key, name: key, address, invalid: false, revision: address ? 'rev-' + address : '', monitoring: false, observation: null,
    }]
    return mappings
  })
  const storage = vi.spyOn(Storage.prototype, 'setItem')
  const router = createRouter({ history: createMemoryHistory(), routes: [
    { path: '/plugins/:pluginKey', component: PluginPage },
    { path: '/dashboards/:pluginKey', name: 'dashboard-proxy', component: { template: '<div />' } },
  ] })
  await router.push('/plugins/dashboard-a')
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], { theme: 'minimal', colorMode: 'light' })
  view = mount(PluginPage, { global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]] } })
  await flushPromises()
  const before = view.get('iframe').element
  const saveAddress = async (value: string) => {
    await view!.get('.dashboard-bar input').setValue(value)
    await view!.get('.dashboard-bar form').trigger('submit')
    await flushPromises()
  }
  expect(view.get('.dashboard-link').attributes('href')).toBe('http://localhost:4321/')
  await view.get('.dashboard-bar button').trigger('click')
  await saveAddress('javascript:alert(1)')
  expect(view.get('[role="alert"]').text()).toContain('HTTP')
  expect(save).not.toHaveBeenCalled()
  await saveAddress('https://board.example.com')
  expect(save).toHaveBeenCalledWith('dashboard-a', { address: 'https://board.example.com/' }, 'rev-a')
  expect(view.get('.dashboard-link').attributes('href')).toBe('https://board.example.com/')
  expect(view.get('iframe').element).toBe(before)
  await router.push('/plugins/dashboard-b')
  await flushPromises()
  expect(view.get('.external-dashboard').text()).toContain('WorkBuddy Plus')
  expect(view.find('iframe').exists()).toBe(false)
  expect(view.find('.dashboard-link').exists()).toBe(false)
  await saveAddress('https://board.example.com')
  expect(save).toHaveBeenCalledWith('dashboard-b', { address: 'https://board.example.com/' }, '')
  expect(view.get('.dashboard-link').attributes('href')).toBe('https://board.example.com/')
  await router.push('/plugins/dashboard-a')
  await flushPromises()
  expect(view.get('.dashboard-link').attributes('href')).toBe('https://board.example.com/')
  await view.get('.dashboard-bar button').trigger('click')
  await saveAddress('')
  expect(save).toHaveBeenLastCalledWith('dashboard-a', { address: '' }, 'rev-https://board.example.com/')
  expect(view.find('.dashboard-link').exists()).toBe(false)
  expect(storage).not.toHaveBeenCalled()
})

it('WorkBuddy 任务入口页与看板同时渲染，默认地址、服务端覆盖和打开失败原因正确', async () => {
  const key = 'magpie-workbuddy-tasks'
  const dashboard = 'http://127.0.0.1:4390/'
  let mappings: DashboardMapping[] = []
  vi.spyOn(api, 'pluginPage').mockResolvedValue({
    ...usagePage, pageOnly: false, hasDashboard: true, hasRealPage: true, requiresBackend: true,
    defaultPort: 4390, options: { listenAddress: '', port: '' },
  })
  vi.spyOn(api, 'dashboardMappings').mockImplementation(async () => mappings)
  vi.spyOn(api, 'dashboardStatus').mockResolvedValue({ state: 'unbound', port: 4390 })
  vi.spyOn(api, 'pluginOptions').mockResolvedValue({ listenAddress: '', port: '' })
  vi.spyOn(api, 'savePluginOptions').mockResolvedValue({ listenAddress: '', port: '' })
  vi.spyOn(api, 'saveDashboardMapping').mockImplementation(async (pluginKey, edit, revision) => {
    expect(revision).toBe(mappings.find(row => row.pluginKey === pluginKey)?.revision ?? '')
    const address = 'address' in edit ? edit.address || null : null
    mappings = [{ pluginKey, name: 'WorkBuddy 任务', address, invalid: false, revision: address ? 'custom' : '', monitoring: false, observation: null }]
    return mappings
  })
  const router = createRouter({ history: createMemoryHistory(), routes: [
    { path: '/plugins/:pluginKey', component: PluginPage },
    { path: '/dashboards/:pluginKey', name: 'dashboard-proxy', component: { template: '<div />' } },
  ] })
  await router.push('/plugins/' + key)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], { theme: 'minimal', colorMode: 'light' })
  view = mount(PluginPage, { attachTo: document.body, global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]] } })
  await flushPromises()
  expect(view.find('iframe').exists()).toBe(true)
  expect(view.find('.dashboard-bar').exists()).toBe(true)
  expect(view.get('.dashboard-link').attributes('href')).toBe(dashboard)
  await vi.waitFor(() => expect(view!.text()).toContain('宿主端口 4390 未监听'))
  const request = async (action: string, name?: string, params?: Record<string, unknown>) => {
    const frame = view!.get('iframe')
    const { channel } = client!.getQueryData<ReturnType<typeof prepareMagpiePage>>(['plugin-page', key])!
    const postMessage = vi.fn()
    window.dispatchEvent(new MessageEvent('message', {
      source: (frame.element as HTMLIFrameElement).contentWindow!,
      data: { type: 'magpie-request', channel, action, name, params },
      ports: [{ postMessage, close: vi.fn() } as unknown as MessagePort],
    }))
    await flushPromises()
    return postMessage.mock.calls[0]![0]
  }
  expect((await request('get')).body).toEqual({ listenAddress: '', port: '', dashboardUrl: dashboard })
  expect((await request('open', dashboard.slice(0, -1))).error).toContain('点击')
  expect(view.get('.dashboard-bar [role="alert"]').text()).toContain('点击')
  for (const address of ['https://board.example.org/view', '']) {
    if (!view.find('.dashboard-bar form').exists()) await view.get('.dashboard-bar button').trigger('click')
    await view.get('.dashboard-bar input').setValue(address)
    await view.get('.dashboard-bar form').trigger('submit')
    await flushPromises()
    expect(view.get('.dashboard-link').attributes('href')).toBe(address || dashboard)
    expect(view.find('.dashboard-proxy-link').exists()).toBe(true)
    expect(view.get('.dashboard-proxy-link').attributes('href')).toBe('/dashboards/' + key)
    expect(view.get('.dashboard-proxy-link').attributes('target')).toBeUndefined()
    expect(view.find('.check').exists()).toBe(!address)
    expect((await request('get')).body.dashboardUrl).toBe(address || dashboard)
    expect(view.find('.dashboard-bar [role="alert"]').exists()).toBe(false)
  }
})

it('仅声明看板的 Magpie 页面注入 magpie.open 桥', () => {
  const bridge = (srcdoc: string) => decodeURIComponent(srcdoc.match(/data:text\/javascript;charset=utf-8,([^"]+)/)![1])
  const withDashboard = bridge(prepareMagpiePage({ ...usagePage, hasDashboard: true }).srcdoc!)
  const withoutDashboard = bridge(prepareMagpiePage({ ...usagePage, hasDashboard: false }).srcdoc!)
  expect(withDashboard).toMatch(/\)\("[^"]+",true,""\)/)
  expect(withoutDashboard).toMatch(/\)\("[^"]+",false,""\)/)
  expect(withDashboard).toContain('open')
})

it('声明 page.service 的页面注入同源服务地址并拒绝外部地址', () => {
  const bridge = (srcdoc: string) => decodeURIComponent(srcdoc.match(/data:text\/javascript;charset=utf-8,([^"]+)/)![1])
  const serviceUrl = '/api/magpie/page-service/token/'
  const source = bridge(prepareMagpiePage({ ...usagePage, serviceUrl }).srcdoc!)
  expect(source).toContain(new URL(serviceUrl, window.location.origin).href)
  expect(() => prepareMagpiePage({ ...usagePage, serviceUrl: 'https://evil.example/' })).toThrow('页面服务')
})

it('看板桥仅允许用户主动打开管理页指定的地址，偏好写入拒绝 dashboardUrl', async () => {
  const page = prepareMagpiePage({ ...usagePage, hasDashboard: true })
  const url = dashboardAddress('https://dashboard.example.com/panel/')
  expect(() => dashboardAddress('https://user@example.com')).toThrow('账号')
  expect(() => dashboardAddress('https://example.com/?a=b')).toThrow('查询参数')
  const read = vi.spyOn(api, 'pluginOptions').mockResolvedValue({ period: 'today', dashboardUrl: 'https://evil.example/' })
  const write = vi.spyOn(api, 'savePluginOptions').mockImplementation(async (_key, value) => value)
  const handle = magpieRequests('dashboard', page, url)
  const other = 'https://other.example.com/'
  await expect(handle({ action: 'set', params: { dashboardUrl: other } })).rejects.toThrow('看板地址')
  expect(write).not.toHaveBeenCalled()
  await handle({ action: 'set', params: { period: '7d' } })
  expect(write).toHaveBeenCalledWith('dashboard', { period: '7d' })
  expect(await handle({ action: 'get' })).toEqual({ period: 'today', dashboardUrl: url })
  expect(read).toHaveBeenCalledWith('dashboard')
  const open = vi.spyOn(window, 'open').mockReturnValue(null)
  await expect(handle({ action: 'open', name: other })).rejects.toThrow('管理页指定')
  await expect(handle({ action: 'open', name: url })).rejects.toThrow('点击')
  expect(open).not.toHaveBeenCalled()
  vi.stubGlobal('navigator', { userActivation: { isActive: true } })
  try {
    await expect(handle({ action: 'open', name: url })).rejects.toThrow('拦截')
    const navigate = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})
    const tab = { document: document.implementation.createHTMLDocument(), opener: window }
    open.mockReturnValue(tab as unknown as Window)
    expect(await handle({ action: 'open', name: url })).toEqual({ ok: true })
    expect(tab.opener).toBeNull()
    expect(navigate.mock.contexts[0]).toMatchObject({ href: url, rel: 'noreferrer' })
  } finally { vi.unstubAllGlobals() }
})

it('Magpie 偏好经服务端 API 读取保存，按声明权限返回官方用量汇总', async () => {
  const analytics = vi.spyOn(api, 'analytics').mockResolvedValue({
    fromUtc: '2026-01-01', requests: 12, failures: 2, inputTokens: 15, outputTokens: 5,
    toUtc: '2026-01-08', successes: 10, tokens: 20, averageLatencyMs: 100, p95LatencyMs: 120, buckets: [],
    byPlatform: { private: 1 }, models: [{ name: 'demo', requests: 12, inputTokens: 15, outputTokens: 5, tokens: 20, estimatedRequests: 0 }],
  })
  const stored: Record<string, Record<string, unknown>> = {}
  const read = vi.spyOn(api, 'pluginOptions').mockImplementation(async key => stored[key] ?? usagePage.options)
  const write = vi.spyOn(api, 'savePluginOptions').mockImplementation(async (key, value) => {
    stored[key] = value
    return value
  })
  const page = prepareMagpiePage(usagePage)
  const handle = magpieRequests('usage', page)
  const other = magpieRequests('other', { ...page, permissions: [] })
  const call = { action: 'read', name: 'usage:summary', params: { period: '7d' } }
  await expect(other(call)).rejects.toThrow('权限')
  await expect(handle({ ...call, name: 'accounts' })).rejects.toThrow('权限')
  await expect(handle({ ...call, params: { period: 'all' } })).rejects.toThrow('周期')
  expect(analytics).not.toHaveBeenCalled()
  expect(await handle(call)).toEqual({ period: '7d', since: '2026-01-01', calls: 12, errors: 2, input: 15, output: 5,
    cacheRead: 0, cost: 0, models: [{ model: 'demo', calls: 12, input: 15, output: 5, cost: 0 }] })
  await handle({ action: 'set', params: call.params })
  expect(write).toHaveBeenCalledWith('usage', call.params)
  expect(await magpieRequests('usage', page)({ action: 'get' })).toEqual(call.params)
  expect(read).toHaveBeenCalledWith('usage')
  expect(await other({ action: 'get' })).toEqual(usagePage.options)
})

it('Magpie 按日用量读取支持时区、区间、全量且不节流', async () => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date('2026-01-08T10:00:00Z'))
  try {
    const analytics = vi.spyOn(api, 'analytics').mockResolvedValue({
      fromUtc: '2026-01-07T16:00:00Z', toUtc: '2026-01-08T16:00:00Z', requests: 3, successes: 2, failures: 1,
      tokens: 15, averageLatencyMs: 0, p95LatencyMs: 0, byPlatform: {}, inputTokens: 10, outputTokens: 5,
      buckets: [
        { startUtc: '2026-01-07T00:00:00Z', requests: 1, successes: 1, failures: 0, tokens: 3, averageLatencyMs: 0, p95LatencyMs: 0, inputTokens: 2, outputTokens: 1 },
        { startUtc: '2026-01-08T00:00:00Z', requests: 2, successes: 1, failures: 1, tokens: 12, averageLatencyMs: 0, p95LatencyMs: 0, inputTokens: 8, outputTokens: 4 },
        { startUtc: '2026-01-09T00:00:00Z', requests: 9, successes: 9, failures: 0, tokens: 99, averageLatencyMs: 0, p95LatencyMs: 0, inputTokens: 99, outputTokens: 0 },
      ],
      models: [{ name: 'model-a', requests: 3, inputTokens: 10, outputTokens: 5, tokens: 15, estimatedRequests: 0 }],
    })
    const page = prepareMagpiePage({ ...usagePage, permissions: ['usage:day'] })
    const handle = magpieRequests('day', page)
    const params = { date: '2026-01-08', tz: 'Asia/Shanghai' }
    const [first, second] = await Promise.all([
      handle({ action: 'read', name: 'usage:day', params }),
      handle({ action: 'read', name: 'usage:day', params }),
    ])
    expect(first).toEqual({
      from: '2026-01-08', date: '2026-01-08', today: '2026-01-08', calls: 3, errors: 1, input: 10, output: 5,
      cacheRead: 0, cacheWrite: 0, reasoning: 0, cost: 0, unpriced: 0, cacheUnknown: 0,
      agents: [{
        id: '', name: '', icon: 'generic', calls: 3, errors: 1, input: 10, output: 5,
        cacheRead: 0, cacheWrite: 0, reasoning: 0, cost: 0, unpriced: 0, cacheUnknown: 0,
        models: [{
          model: 'model-a', provider: '', providerName: '', icon: 'generic', calls: 3, errors: 0, input: 10, output: 5,
          cacheRead: 0, cacheWrite: 0, reasoning: 0, cost: 0, unpriced: 0, cacheUnknown: 0,
        }],
      }],
      days: [{ date: '2026-01-07', calls: 1, tokens: 3, cost: 0 }, { date: '2026-01-08', calls: 2, tokens: 12, cost: 0 }],
      icons: {}, currency: 'USD', rate: 0,
    })
    expect(second).toEqual(first)
    expect(analytics).toHaveBeenCalledTimes(4)
    expect(analytics).toHaveBeenNthCalledWith(1, {
      fromUtc: new Date('2026-01-07T16:00:00.000Z'), toUtc: new Date('2026-01-08T16:00:00.000Z'), bucket: 'day',
    })
    await expect(handle({ action: 'read', name: 'usage:day', params: { date: '2026-01-09', tz: 'Asia/Shanghai' } }))
      .rejects.toThrow('晚于今天')
    await expect(handle({ action: 'read', name: 'usage:day', params: { date: '2026-01-08', from: '2026-01-09', tz: 'Asia/Shanghai' } }))
      .rejects.toThrow('起始日期')
    await expect(handle({ action: 'read', name: 'usage:day', params: { date: '2026-01-08', tz: 'Invalid/Zone' } }))
      .rejects.toThrow('时区')
    analytics.mockResolvedValueOnce({
      fromUtc: '1999-12-31T16:00:00Z', toUtc: '2026-01-08T16:00:00Z', requests: 3, successes: 2, failures: 1,
      tokens: 15, averageLatencyMs: 0, p95LatencyMs: 0, byPlatform: {}, inputTokens: 10, outputTokens: 5,
      buckets: [{ startUtc: '2025-12-31T00:00:00Z', requests: 3, successes: 2, failures: 1, tokens: 15, averageLatencyMs: 0, p95LatencyMs: 0, inputTokens: 10, outputTokens: 5 }],
      models: [{ name: 'model-a', requests: 3, inputTokens: 10, outputTokens: 5, tokens: 15, estimatedRequests: 0 }],
    })
    const all = await handle({ action: 'read', name: 'usage:day', params: { date: '2026-01-08', from: 'all', tz: 'Asia/Shanghai' } })
    expect((all as { from?: string }).from).toBe('2025-12-31')
    expect(analytics).toHaveBeenLastCalledWith({
      fromUtc: new Date('1999-12-31T16:00:00.000Z'), toUtc: new Date('2026-01-08T16:00:00.000Z'), bucket: 'day',
    })
  } finally {
    vi.useRealTimers()
  }
})

it('Magpie 页面按权限返回平台列表并拒绝未声明读取', async () => {
  const platforms = vi.spyOn(api, 'platforms').mockResolvedValue([
    { name: 'workbuddy', displayName: 'WorkBuddy', pluginKey: 'p', probeEndpoint: null, enabled: true },
    { name: 'workbuddy-ai', displayName: '', pluginKey: 'p', probeEndpoint: null, enabled: true },
  ])
  const page = prepareMagpiePage({ ...usagePage, permissions: ['providers:list'] })
  const handle = magpieRequests('providers', page)
  expect(await handle({ action: 'read', name: 'providers:list' })).toEqual([
    { id: 'workbuddy', name: 'WorkBuddy' }, { id: 'workbuddy-ai', name: 'workbuddy-ai' },
  ])
  await expect(handle({ action: 'read', name: 'usage:summary' })).rejects.toThrow('权限')
  expect(platforms).toHaveBeenCalledTimes(1)
})

afterEach(() => { view?.unmount(); client?.clear(); sheet?.remove(); document.body.replaceChildren(); vi.restoreAllMocks() })

it.each([false, true])('插件加载与结束状态共用剩余高度链，没有卡片内边距（失败=%s）', async failed => {
  let finish!: () => void
  vi.spyOn(api, 'pluginPage').mockImplementation(() => new Promise<string>((resolve, reject) => {
    finish = () => failed ? reject(new Error('页面不可用')) : resolve('<html><body>插件页面</body></html>')
  }))
  vi.spyOn(api, 'plugins').mockResolvedValue([])
  vi.spyOn(api, 'hostVersion').mockResolvedValue({ version: 'test' })
  vi.spyOn(api, 'appearance').mockResolvedValue({ theme: 'minimal', colorMode: 'light' })
  const router = createRouter({ history: createMemoryHistory(), routes: [
    { path: '/plugins/:pluginKey', component: PluginPage },
    { path: '/:pathMatch(.*)*', component: { template: '<div />' } },
  ] })
  await router.push('/plugins/demo')
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  sheet = document.createElement('style')
  sheet.textContent = styles
  document.head.append(sheet)
  view = mount(AdminLayout, { attachTo: document.body, global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]], stubs: { Transition: false } } })
  await flushPromises()
  function expectHeightChain() {
    expect(view!.get('.page-content').element.matches('.page-content:has(> .route-view > .plugin-page-card)')).toBe(true)
    const main = getComputedStyle(view!.get('.page-content').element)
    expect(main.display).toBe('flex')
    expect(main.height).toBe('100%')
    expect(main.paddingTop).toBe('0px')
    expect(main.paddingBottom).toBe('0px')
    expect(main.paddingLeft).toBe('8px')
    const route = getComputedStyle(view!.get('.route-view').element)
    expect(route.flexGrow).toBe('1')
    expect(route.minHeight).toBe('0px')
    expect(getComputedStyle(view!.get('.plugin-page-card').element).height).toBe('100%')
    expect(view!.find('.plugin-page-card .n-card-content').exists()).toBe(false)
  }
  expect(view.find('.plugin-page-state').exists()).toBe(true)
  expectHeightChain()
  finish()
  await flushPromises()
  expectHeightChain()
  expect(view.find('iframe').exists()).toBe(!failed)
  expect(view.find('.plugin-page-error').exists()).toBe(failed)
  if (!failed) {
    const frame = getComputedStyle(view.get('iframe').element)
    expect(frame.position).toBe('absolute')
    expect(frame.width).toBe('1px')
    expect(frame.minWidth).toBe('100%')
    expect(frame.height).toBe('100%')
  }
})

it('注入样式脚本并同步主题，不改变 srcdoc 或重载 iframe，保持原沙箱隔离', async () => {
  vi.spyOn(api, 'pluginPage').mockResolvedValue('<html><head></head><body><input value="draft"></body></html>')
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/plugins/:pluginKey', component: PluginPage }] })
  await router.push('/plugins/demo')
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], { theme: 'minimal', colorMode: 'light' })
  view = mount(PluginPage, { attachTo: document.body, global: { plugins: [router, [VueQueryPlugin, { queryClient: client }]] } })
  await flushPromises()
  const frame = view.get('iframe')
  const source = frame.attributes('srcdoc')
  expect(source).toContain('router2api-appearance-ready')
  expect(source).toContain('window.Router2API=')
  expect(frame.attributes('sandbox')).not.toContain('allow-same-origin')
  const post = vi.spyOn((frame.element as HTMLIFrameElement).contentWindow!, 'postMessage')
  await frame.trigger('load')
  expect(post).toHaveBeenLastCalledWith(expect.objectContaining({ type: 'router2api-appearance', appearance: expect.objectContaining({ colorMode: 'light' }) }), '*')
  post.mockClear()
  window.dispatchEvent(new MessageEvent('message', { source: window, data: { type: 'router2api-appearance-ready' } }))
  expect(post).not.toHaveBeenCalled()
  window.dispatchEvent(new MessageEvent('message', { source: (frame.element as HTMLIFrameElement).contentWindow!, data: { type: 'router2api-appearance-ready' } }))
  expect(post).toHaveBeenCalledTimes(1)
  client.setQueryData(['appearance'], { theme: 'default', colorMode: 'dark' })
  await flushPromises()
  expect(post).toHaveBeenLastCalledWith(expect.objectContaining({ appearance: expect.objectContaining({ theme: 'default', colorMode: 'dark' }) }), '*')
  expect(view.get('iframe').element).toBe(frame.element)
  expect(view.get('iframe').attributes('srcdoc')).toBe(source)
})
