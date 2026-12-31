import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { api, type PluginDescriptor } from '@/services/api'
import PluginsPage from './PluginsPage.vue'
import MagpieMarket from './MagpieMarket.vue'
import MagpieUpdates from './MagpieUpdates.vue'

vi.mock('naive-ui', async importOriginal => ({
  ...await importOriginal<typeof import('naive-ui')>(),
  useMessage: () => ({ success: vi.fn(), error: vi.fn() }),
}))

let view: VueWrapper | undefined
let client: QueryClient | undefined
afterEach(() => {
  view?.unmount()
  client?.clear()
  vi.restoreAllMocks()
})

async function render(plugins: PluginDescriptor[] = [], order: string[] = []) {
  vi.spyOn(api, 'magpieStats').mockResolvedValue({})
  vi.spyOn(api, 'plugins').mockResolvedValue(plugins)
  vi.spyOn(api, 'pluginOrder').mockResolvedValue({ keys: order })
  vi.spyOn(api, 'pluginRepositories').mockResolvedValue([])
  vi.spyOn(api, 'pluginInstallations').mockResolvedValue([])
  const reload = vi.spyOn(api, 'reloadPlugins').mockResolvedValue([])
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  view = mount(PluginsPage, {
    global: {
      plugins: [[VueQueryPlugin, { queryClient: client }]],
      renderStubDefaultSlot: true,
      stubs: {
        RouterLink: true,
        ...Object.fromEntries(['NAlert', 'NCard', 'NCheckbox', 'NDataTable', 'NEmpty', 'NInput', 'NModal',
          'NPopconfirm', 'NSelect', 'NSpin', 'NTabPane', 'NTabs', 'NTag'].flatMap(name => [[name, true], [name.slice(1), true]])),
        Button: { props: ['disabled'], emits: ['click'], template: '<button :disabled="disabled" @click="$emit(\'click\')"><slot /></button>' },
      },
    },
  })
  await flushPromises()
  return reload
}

async function select(file: File) {
  const input = view!.get<HTMLInputElement>('#plugin-upload-file')
  Object.defineProperty(input.element, 'files', { value: [file], configurable: true })
  await input.trigger('change')
}

function submit() {
  return view!.findAll('button').find(button => button.text() === '上传、覆盖并加载')!
}

describe('插件手动重载', () => {
  it('入口页已加载时单独展示看板检查结果和日志入口', async () => {
    vi.spyOn(api, 'magpieSources').mockResolvedValue({ sources: [], installations: {} })
    vi.spyOn(api, 'dashboardMappings').mockResolvedValue([{
      pluginKey: 'magpie-page-status', name: 'Status', address: 'http://panel/', invalid: false, revision: 'v1', monitoring: true,
      observation: { health: { state: 'httpError', status: 503 }, checkedAt: new Date().toISOString(), durationMs: 10 },
    }])
    await render([{ pluginKey: 'magpie-page-status', name: 'Status', state: 'Active', runtime: 'magpie-page', hasDashboard: true, tasks: [] } as unknown as PluginDescriptor])
    const card = view!.get('.plugin-card')
    expect(card.text()).toContain('页面已加载')
    expect(card.text()).toContain('看板返回 HTTP 503')
    expect(card.text()).toContain('监测日志')
    expect(card.text()).not.toContain('运行中')
  })

  it('进入市场才加载索引，安装时绑定来源、包名、版本和摘要并刷新已安装列表', async () => {
    vi.spyOn(api, 'magpieSources').mockResolvedValue({ sources: [{ id: 'community', name: 'Magpie 社区' }], installations: {} })
    const market = vi.spyOn(api, 'magpieMarket').mockResolvedValue([
      { id: 'magpie-test', name: 'Test', package: '@magpie-community/test', description: '模拟平台', providers: ['demo'], kind: 'provider', version: '1.0', revision: 'sha512-test', unsupported: null, readsUsage: false },
      { id: 'magpie-page-chat', name: 'Chat', package: '@magpie-community/page-chat', description: '聊天', providers: [], kind: 'page', version: '1.1', revision: 'sha512-chat', unsupported: '需要本地服务，暂不支持', readsUsage: false },
    ])
    const install = vi.spyOn(api, 'installMagpie').mockResolvedValue({ version: '1.0', state: 'Active' } as PluginDescriptor)
    await render()
    expect(market).not.toHaveBeenCalled()
    view!.getComponent({ name: 'Tabs' }).vm.$emit('update:value', 'magpie')
    await flushPromises()
    const panel = view!.getComponent(MagpieMarket)
    expect(panel.text()).toContain('模拟平台')
    expect(panel.text()).toContain('需要本地服务')
    expect(market).toHaveBeenCalledWith('community')
    const buttons = panel.findAll('button').filter(b => b.text() === '安装')
    expect(buttons).toHaveLength(1)
    await buttons[0].trigger('click')
    expect(install).not.toHaveBeenCalled()
    await panel.findAll('button').find(b => b.text() === '确认安装')!.trigger('click')
    await flushPromises()
    expect(install).toHaveBeenCalledWith({ source: 'community', spec: '@magpie-community/test', version: '1.0', revision: 'sha512-test', replace: false })
    expect(api.plugins).toHaveBeenCalledTimes(2)
  })

  it('第三方目录按社区包名去重，分页前按六类计数，GitHub 卡片按仓库解析', async () => {
    vi.spyOn(api, 'magpieSources').mockResolvedValue({ sources: [
      { id: 'community', name: '社区' }, { id: 'npm', name: 'npm' }, { id: 'github', name: 'GitHub' },
    ], installations: {} })
    const provider = { id: 'magpie-one', package: 'one', name: 'One', description: '', providers: [], kind: 'provider' as const,
      version: '1.0.0', unsupported: null, readsUsage: false, revision: '' }
    const page = { ...provider, kind: 'page' as const, package: '@team/overview', repository: 'team/overview', name: 'Overview' }
    const market = vi.spyOn(api, 'magpieMarket').mockImplementation(async source => source === 'community' ? [provider] : [
      { ...provider, repository: 'other/one' }, page,
      ...Array.from({ length: 26 }, (_, index) => ({ ...provider, package: 'package-' + index, name: 'Plugin ' + index })),
      ...(['agent', 'middleware', 'privacy', 'tools'] as const).map(kind => ({ ...provider, package: kind, kind, unsupported: '暂不支持' })),
    ])
    const resolve = vi.spyOn(api, 'resolveMagpie').mockResolvedValue({ ...page, pageOnly: true })
    await render()
    vi.mocked(api.magpieStats).mockResolvedValue({ 'github:team/overview': { users: 30, likes: 1 } })
    view!.getComponent({ name: 'Tabs' }).vm.$emit('update:value', 'magpie')
    await flushPromises()
    const panel = view!.getComponent(MagpieMarket)
    expect(market).toHaveBeenCalledTimes(2)
    expect(market).toHaveBeenCalledWith('tagged')
    expect(panel.findAll('.market-card')).toHaveLength(24)
    expect(panel.get('.market-card').text()).toContain('Overview')
    const kinds = panel.findAll('.market-kinds button')
    expect(kinds.map(button => button.text())).toEqual(['全部 32', '订阅 27', '中间件 1', '隐私 1', 'Agent 1', '工具 1', '页面 1'])
    await kinds[6].trigger('click')
    expect(panel.findAll('.market-card')).toHaveLength(1)
    await panel.get('.market-card button').trigger('click')
    expect(resolve).toHaveBeenCalledWith({ source: 'github', spec: 'team/overview', version: '1.0.0' })
    await flushPromises()
    expect(panel.text()).toContain('仅安装看板入口页')
    expect(panel.findAll('button').some(button => button.text() === '仅安装入口页')).toBe(true)
    expect(panel.text()).not.toContain('共享 Magpie 登录数据')
  })

  it('Magpie 插件更新只列出有版本的已安装插件并可单独更新', async () => {
    vi.spyOn(api, 'magpieSources').mockResolvedValue({
      sources: [{ id: 'community', name: 'Magpie 社区' }],
      installations: {
        'magpie-workbuddy': { source: 'community', name: 'Magpie 社区', spec: '@magpie-community/opencode-workbuddy-auth' },
        'magpie-current': { source: 'community', name: 'Magpie 社区', spec: '@magpie-community/current' },
      },
    })
    vi.spyOn(api, 'magpieMarket').mockResolvedValue([
      { id: 'magpie-workbuddy', package: '@magpie-community/opencode-workbuddy-auth', name: 'WorkBuddy', description: '新版本', providers: ['workbuddy'], kind: 'provider', version: '1.1.0', revision: 'sha512-new', unsupported: null, readsUsage: false },
      { id: 'magpie-current', package: '@magpie-community/current', name: 'Current', description: '', providers: [], kind: 'provider', version: '1.0.0', revision: 'sha512-same', unsupported: null, readsUsage: false },
      { id: 'magpie-other', package: '@magpie-community/other', name: 'Other', description: '', providers: [], kind: 'provider', version: '2.0.0', revision: 'sha512-other', unsupported: null, readsUsage: false },
    ])
    const install = vi.spyOn(api, 'installMagpie').mockResolvedValue({ version: '1.1.0', state: 'Active' } as PluginDescriptor)
    await render([
      { pluginKey: 'magpie-workbuddy', name: 'WorkBuddy', version: '1.0.0', runtime: 'magpie', state: 'Active', tasks: [], hasProviders: true } as unknown as PluginDescriptor,
      { pluginKey: 'magpie-current', name: 'Current', version: '1.0.0', runtime: 'magpie', state: 'Active', tasks: [], hasProviders: true } as unknown as PluginDescriptor,
    ])
    view!.getComponent({ name: 'Tabs' }).vm.$emit('update:value', 'magpie-updates')
    await flushPromises()
    const panel = view!.getComponent(MagpieUpdates)
    expect(panel.text()).toContain('WorkBuddy')
    expect(panel.text()).toContain('v1.0.0 → v1.1.0')
    expect(panel.text()).not.toContain('Current')
    expect(panel.text()).not.toContain('Other')
    await panel.findAll('button').find(button => button.text() === '更新')!.trigger('click')
    await flushPromises()
    expect(install).toHaveBeenCalledWith({
      source: 'community',
      spec: '@magpie-community/opencode-workbuddy-auth',
      version: '1.1.0',
      revision: 'sha512-new',
      replace: true,
    })
  })

  it('第三方目录的 Magpie 插件更新先解析摘要再安装', async () => {
    vi.spyOn(api, 'magpieSources').mockResolvedValue({
      sources: [
        { id: 'community', name: 'Magpie 社区' },
        { id: 'npm', name: '第三方 · npm' },
        { id: 'github', name: '非官方插件 · GitHub' },
      ],
      installations: { 'magpie-github': { source: 'github', name: '非官方插件 · GitHub', spec: 'team/plugin' } },
    })
    const listing = {
      id: 'magpie-github', package: 'plugin', name: 'GitHub Plugin', description: '', providers: [], kind: 'provider' as const,
      version: '2.0.0', revision: '', unsupported: null, readsUsage: false, repository: 'team/plugin',
    }
    vi.spyOn(api, 'magpieMarket').mockImplementation(async source => source === 'tagged' ? [listing] : [])
    const resolve = vi.spyOn(api, 'resolveMagpie').mockResolvedValue({ ...listing, revision: 'abcdef1234567890' })
    const install = vi.spyOn(api, 'installMagpie').mockResolvedValue({ version: '2.0.0', state: 'Active' } as PluginDescriptor)
    await render([
      { pluginKey: 'magpie-github', name: 'GitHub Plugin', version: '1.0.0', runtime: 'magpie', state: 'Active', tasks: [], hasProviders: true } as unknown as PluginDescriptor,
    ])
    view!.getComponent({ name: 'Tabs' }).vm.$emit('update:value', 'magpie-updates')
    await flushPromises()
    const panel = view!.getComponent(MagpieUpdates)
    await panel.findAll('button').find(button => button.text() === '更新')!.trigger('click')
    await flushPromises()
    expect(resolve).toHaveBeenCalledWith({ source: 'github', spec: 'team/plugin', version: '2.0.0' })
    expect(install).toHaveBeenCalledWith({
      source: 'github',
      spec: 'team/plugin',
      version: '2.0.0',
      revision: 'abcdef1234567890',
      replace: true,
    })
  })

  it('分别展示本次失败、仍在服务的旧版本和跳过项', async () => {
    const reload = await render()
    reload.mockResolvedValue([
      { pluginKey: 'one', outcome: 'loaded', activeVersion: '2.0', reason: null },
      { pluginKey: 'two', outcome: 'failed', activeVersion: '1.0', reason: '入口校验失败' },
      { pluginKey: 'three', outcome: 'disabled', activeVersion: null, reason: null },
    ])
    await view!.findAll('button').find(button => button.text() === '重新加载')!.trigger('click')
    await flushPromises()
    expect(view!.text()).toContain('one：已加载')
    expect(view!.text()).toContain('two：重载失败，仍由旧版 v1.0 提供服务。入口校验失败')
    expect(view!.text()).toContain('three：已禁用，跳过重载')
  })

  it('重载单个插件时只提交该 ID', async () => {
    const reload = await render([{ pluginKey: 'one', name: 'One', state: 'Active', tasks: [] } as unknown as PluginDescriptor])
    reload.mockResolvedValue([{ pluginKey: 'one', outcome: 'failed', activeVersion: null, reason: '校验失败' }])
    await view!.findAll('button').find(button => button.text() === '重载此插件')!.trigger('click')
    await flushPromises()
    expect(reload).toHaveBeenCalledWith('one')
    expect(view!.text()).toContain('one：重载失败，无运行版本。校验失败')
  })
})

describe('插件 ZIP 上传', () => {
  it('发送文件并刷新列表，不调用全量重载', async () => {
    const reload = await render()
    const upload = vi.spyOn(api, 'uploadPlugin').mockResolvedValue({ pluginKey: 'test', name: 'Test', state: 'Active' } as PluginDescriptor)
    const file = new File(['zip'], 'anything.zip', { type: 'application/zip' })
    await select(file)
    await submit().trigger('click')
    await flushPromises()
    expect(upload).toHaveBeenCalledWith(file)
    expect(api.plugins).toHaveBeenCalledTimes(2)
    expect(reload).not.toHaveBeenCalled()
  })

  it.each(['bad.txt', 'empty.zip'])('拒绝无效文件 %s', async name => {
    await render()
    const upload = vi.spyOn(api, 'uploadPlugin')
    await select(new File(name === 'empty.zip' ? [] : ['x'], name))
    await submit().trigger('click')
    expect(upload).not.toHaveBeenCalled()
    expect(view!.text()).toContain('请选择非空 ZIP')
  })

  it('失败展示服务端错误，保留文件以便重试', async () => {
    await render()
    vi.spyOn(api, 'uploadPlugin').mockRejectedValue(new Error('Plugin activation failed; previous package restored.'))
    await select(new File(['zip'], 'test.zip'))
    await submit().trigger('click')
    await flushPromises()
    expect(view!.text()).toContain('previous package restored')
    expect(submit().attributes('disabled')).toBeUndefined()
  })
})

describe('已安装插件排序', () => {
  const plugin = (pluginKey: string, name: string) => ({
    pluginKey, name, version: '1.0.0', runtime: 'magpie', state: 'Active', tasks: [],
  }) as unknown as PluginDescriptor

  it('按保存顺序展示，拖动后保存新顺序', async () => {
    const save = vi.spyOn(api, 'savePluginOrder').mockResolvedValue({ keys: ['first', 'third', 'second'] })
    await render([plugin('first', 'First'), plugin('second', 'Second'), plugin('third', 'Third')], ['third', 'first'])
    const orderedKeys = () => view!.findAll('.plugin-card-slot').map(card => card.attributes('data-plugin-key'))
    expect(orderedKeys()).toEqual(['third', 'first', 'second'])
    const cards = view!.findAll('.plugin-card-slot')
    await cards[0].get('.plugin-card-drag-handle').trigger('dragstart')
    await cards[1].trigger('dragover')
    await cards[1].trigger('drop')
    await flushPromises()
    expect(save).toHaveBeenCalledWith(['first', 'third', 'second'])
    expect(orderedKeys()).toEqual(['first', 'third', 'second'])
  })

  it('保存失败时恢复拖动前顺序', async () => {
    vi.spyOn(api, 'savePluginOrder').mockRejectedValue(new Error('写入失败'))
    await render([plugin('first', 'First'), plugin('second', 'Second')], ['first', 'second'])
    const cards = view!.findAll('.plugin-card-slot')
    await cards[0].get('.plugin-card-drag-handle').trigger('dragstart')
    await cards[1].trigger('dragover')
    await cards[1].trigger('drop')
    await flushPromises()
    expect(view!.findAll('.plugin-card-slot').map(card => card.attributes('data-plugin-key'))).toEqual(['first', 'second'])
  })
})
