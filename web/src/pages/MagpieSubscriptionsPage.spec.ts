import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { NButton, NInput, NPopconfirm, NSelect, NSwitch } from 'naive-ui'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  api, type Account, type MagpieCheckinRecord, type MagpieCheckins, type MagpieModelFilter,
  type MagpieModelFilterConfig, type MagpieModelFilterProvider, type MagpieUsage, type Platform,
  type PluginDescriptor,
} from '@/services/api'
import MagpieModelFilterModal from '@/components/MagpieModelFilterModal.vue'
import MagpieLogin from './MagpieLogin.vue'
import MagpieSubscriptionsPage from './MagpieSubscriptionsPage.vue'

const message = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), warning: vi.fn() }))
vi.mock('naive-ui', async importOriginal => ({
  ...await importOriginal<typeof import('naive-ui')>(),
  useMessage: () => message,
}))

let view: VueWrapper | undefined
let client: QueryClient | undefined
afterEach(() => { view?.unmount(); client?.clear(); vi.restoreAllMocks(); vi.clearAllMocks() })

function descriptor(pluginKey: string, name: string, overrides: Partial<PluginDescriptor> = {}): PluginDescriptor {
  return {
    pluginKey, name, version: '1.0.0', description: null, runtime: 'magpie', state: 'Active',
    directoryPath: '', loadedAt: '', inFlight: 0, hasMainPage: true, mainPageTitle: name, mainPageVersion: '1.0.0',
    tasks: [], routes: [], hasDashboard: false, hasRealPage: false, requiresBackend: false, pageOnly: false, hasProviders: true,
    ...overrides,
  }
}

function account(id: string, pluginKey: string, platform: string, overrides: Partial<Account> = {}): Account {
  return {
    id, pluginKey, platform, label: id, enabled: true, credentialKind: 'Magpie',
    credential: { authType: 'oauth', accountId: id, uid: 'uid-' + id, refreshSupported: true },
    expiresAt: null, ...overrides,
  }
}

function platform(name: string, pluginKey: string): Platform {
  return { name, pluginKey, displayName: name.toUpperCase(), probeEndpoint: null, enabled: true, magpie: true }
}

function emptyUsage(): MagpieUsage {
  return { plan: '', balance: '', error: '', signIn: '', resets: null, windows: [] }
}

function usage(amount: number, limit: number): MagpieUsage {
  return {
    plan: 'Free plan', balance: '', error: '', signIn: '', resets: null,
    windows: [{
      name: 'Total credits', used: limit ? amount / limit * 100 : 0, resetsAt: '2099-01-01T00:00:00Z', resetSecs: 0,
      display: `${amount} / ${limit}`, amount, limit, unit: 'credits', balance: null, runsOutAt: '', runsOut: 0, aside: false,
    }],
  }
}

interface RenderOptions {
  plugins?: PluginDescriptor[]
  order?: string[]
  platforms?: Platform[]
  accounts?: Account[]
  usage?: Record<string, MagpieUsage>
  checkins?: MagpieCheckins
  modelFilters?: Record<string, Record<string, MagpieModelFilter>>
  modelFilterConfigs?: Record<string, MagpieModelFilterProvider[]>
  initialPlugin?: string
}

async function render(options: RenderOptions = {}) {
  const store = [...(options.accounts ?? [])]
  const checkins: MagpieCheckins = structuredClone(options.checkins ?? { today: '2026-12-30', providers: [] })
  const modelFilters = structuredClone(options.modelFilters ?? {})
  const modelFilterConfigs = structuredClone(options.modelFilterConfigs ?? {})
  vi.spyOn(api, 'plugins').mockResolvedValue(options.plugins ?? [])
  vi.spyOn(api, 'platforms').mockResolvedValue(options.platforms ?? [])
  vi.spyOn(api, 'pluginOrder').mockResolvedValue({ keys: options.order ?? [] })
  vi.spyOn(api, 'accounts').mockImplementation(async (params = {}) => {
    const filtered = store.filter(item => !params.pluginKey || item.pluginKey === params.pluginKey)
    return { items: filtered, page: 1, pageSize: 100, total: filtered.length, totalPages: 1 }
  })
  vi.spyOn(api, 'magpieUsage').mockImplementation(async (_pluginKey, _platform, accountId) =>
    options.usage?.[accountId] ?? emptyUsage())
  vi.spyOn(api, 'magpieCheckins').mockImplementation(async () => structuredClone(checkins))
  vi.spyOn(api, 'magpieModelFilters').mockImplementation(async () => structuredClone(modelFilters))
  vi.spyOn(api, 'magpieModelFilter').mockImplementation(async pluginKey => {
    const config: MagpieModelFilterConfig = {
      pluginKey,
      providers: structuredClone(modelFilterConfigs[pluginKey] ?? []),
    }
    return config
  })
  const setModelFilter = vi.spyOn(api, 'setMagpieModelFilter').mockImplementation(
    async (pluginKey, provider, models, noModels) => {
      const filter: MagpieModelFilter = { models: [...models], noModels }
      modelFilters[pluginKey] ??= {}
      modelFilters[pluginKey][provider] = filter
      const configured = modelFilterConfigs[pluginKey]?.find(item => item.id === provider)
      if (configured) configured.filter = structuredClone(filter)
      return structuredClone(filter)
    })
  const setCheckin = vi.spyOn(api, 'setMagpieCheckin').mockImplementation(async (pluginKey, provider, enabled) => {
    const row = checkins.providers.find(item => item.pluginKey === pluginKey && item.provider === provider)
    if (row) row.enabled = enabled
    return enabled
  })
  const runCheckin = vi.spyOn(api, 'runMagpieCheckin').mockImplementation(async (pluginKey, provider) => {
    const row = checkins.providers.find(item => item.pluginKey === pluginKey && item.provider === provider)
    const record: MagpieCheckinRecord = {
      day: checkins.today, at: '2026-12-30T05:00:00.000Z', outcome: 'claimed',
      credit: 100, streak: 3, msg: '', until: '',
    }
    const results = (row?.accounts ?? []).map(item => {
      const next = { ...record }
      item.record = next
      return { accountId: item.accountId, label: item.label, record: next }
    })
    return { today: checkins.today, provider, results }
  })
  const save = vi.spyOn(api, 'saveAccount').mockImplementation(async (platformName, payload) => {
    const index = store.findIndex(item => item.id === payload.id)
    if (index < 0) throw new Error('account not found')
    const current = store[index]!
    const next: Account = {
      ...current,
      label: typeof payload.label === 'string' ? payload.label : current.label,
      enabled: typeof payload.enabled === 'boolean' ? payload.enabled : current.enabled,
    }
    store[index] = next
    return next
  })
  const remove = vi.spyOn(api, 'deleteAccount').mockImplementation(async (id, pluginKey) => {
    const index = store.findIndex(item => item.id === id && (!pluginKey || item.pluginKey === pluginKey))
    if (index >= 0) store.splice(index, 1)
  })
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  view = mount(MagpieSubscriptionsPage, {
    props: options.initialPlugin ? { initialPlugin: options.initialPlugin } : {},
    global: {
      plugins: [[VueQueryPlugin, { queryClient: client }]],
      renderStubDefaultSlot: true,
      stubs: { RouterLink: true },
    },
  })
  await flushPromises()
  return { save, remove, setCheckin, runCheckin, setModelFilter }
}

const button = (label: string) => view!.findAllComponents(NButton).find(item => item.text() === label)!
const bodyButton = (label: string) => [...document.body.querySelectorAll<HTMLButtonElement>('button')]
  .find(item => item.textContent?.replace(/\s+/g, ' ').trim() === label)

async function setTextInput(input: HTMLInputElement, value: string) {
  input.value = value
  input.dispatchEvent(new Event('input', { bubbles: true }))
  await flushPromises()
}

describe('Magpie 统一订阅管理', () => {
  it('只汇总 Magpie 提供方插件，按插件顺序展示并聚合运行中账号积分', async () => {
    const plugins = [
      descriptor('magpie-alpha', 'Alpha'),
      descriptor('magpie-beta', 'Beta'),
      descriptor('magpie-off', 'Off', { state: 'Disabled' }),
      descriptor('magpie-page', 'Page', { runtime: 'magpie-page', hasProviders: false, hasRealPage: true }),
      descriptor('dotnet-one', 'C# 插件', { runtime: 'dotnet', hasProviders: false }),
    ]
    const platforms = [platform('alpha', 'magpie-alpha'), platform('beta', 'magpie-beta')]
    const accounts = [
      account('a1', 'magpie-alpha', 'alpha', { label: '开发组' }),
      account('a2', 'magpie-alpha', 'alpha', { label: '测试组' }),
      account('b1', 'magpie-beta', 'beta', { label: '生产组' }),
      account('off1', 'magpie-off', 'off', { label: '停用组' }),
    ]
    const usages = { a1: usage(10, 100), a2: usage(5, 50), b1: usage(1, 10), off1: usage(99, 100) }
    await render({ plugins, order: ['magpie-beta', 'magpie-alpha'], platforms, accounts, usage: usages })

    await vi.waitFor(() => expect(view!.text()).toContain('16 / 160'))
    expect(view!.findAll('.magpie-subscription-title strong').map(item => item.text()))
      .toEqual(['全部订阅', 'Beta', 'Alpha', 'Off'])
    expect(view!.text()).toContain('剩余 144 积分 · 3 个账号')
    expect(view!.findAll('.magpie-subscription-card')[1]!.text()).toContain('1 / 10 积分')
    expect(view!.findAll('.magpie-subscription-card')[2]!.text()).toContain('15 / 150 积分')
    expect(view!.findAll('.magpie-subscription-card')[3]!.text()).toContain('插件未启用')
    expect(api.magpieUsage).toHaveBeenCalledWith('magpie-alpha', 'alpha', 'a1', expect.any(AbortSignal))
    expect(api.magpieUsage).not.toHaveBeenCalledWith('magpie-off', 'off', 'off1', expect.anything())
    expect(view!.findAll('.magpie-account-row')).toHaveLength(4)
    expect(view!.findAll('.magpie-account-detail')).toHaveLength(0)
    const expand = view!.findAll('button').find(item => item.attributes('aria-label') === '展开积分明细')!
    await expand.trigger('click')
    await flushPromises()
    expect(view!.findAll('.magpie-account-detail')).toHaveLength(1)
    expect(view!.get('.magpie-account-detail').text()).toContain('账户积分')
    await button('积分明细').trigger('click')
    await flushPromises()
    expect(view!.findAll('.magpie-account-detail')).toHaveLength(4)
  })

  it('支持从插件入口预选订阅，并按关键词和状态筛选账号', async () => {
    const plugins = [descriptor('magpie-alpha', 'Alpha'), descriptor('magpie-beta', 'Beta')]
    const accounts = [
      account('a1', 'magpie-alpha', 'alpha', { label: '开发组' }),
      account('a2', 'magpie-alpha', 'alpha', { label: '测试组', enabled: false }),
      account('b1', 'magpie-beta', 'beta', { label: '生产组', state: 'Cooling' }),
    ]
    await render({ plugins, accounts, initialPlugin: 'magpie-alpha' })
    await vi.waitFor(() => expect(view!.findAll('.magpie-account-row')).toHaveLength(2))
    expect(view!.text()).toContain('Alpha 账号')
    expect(view!.text()).not.toContain('生产组')

    const search = view!.get('input[placeholder="搜索账号、备注或平台"]')
    await search.setValue('测试')
    await flushPromises()
    expect(view!.findAll('.magpie-account-row')).toHaveLength(1)
    expect(view!.findAll('.magpie-account-row')[0]!.text()).toContain('测试组')

    await search.setValue('')
    await view!.findAll('.magpie-subscription-card')[0]!.trigger('click')
    await flushPromises()
    expect(view!.findAll('.magpie-account-row')).toHaveLength(3)

    const stateFilter = view!.findAllComponents(NSelect)[1]!
    stateFilter.vm.$emit('update:value', 'cooling')
    await flushPromises()
    expect(view!.findAll('.magpie-account-row').map(card => card.text())).toEqual([expect.stringContaining('生产组')])

    stateFilter.vm.$emit('update:value', 'disabled')
    await flushPromises()
    expect(view!.findAll('.magpie-account-row').map(card => card.text())).toEqual([expect.stringContaining('测试组')])
  })

  it('账号与设置打开统一登录，编辑保存别名和启停，并支持删除账号', async () => {
    const alpha = descriptor('magpie-alpha', 'Alpha')
    const current = account('a1', 'magpie-alpha', 'alpha', { label: '开发组' })
    const login = vi.spyOn(api, 'magpieLogin')
      .mockResolvedValueOnce([{ id: 'alpha', name: 'Alpha', methods: [{ type: 'oauth', label: '授权' }] }])
      .mockResolvedValue({ prompt: null })
    const { save, remove } = await render({
      plugins: [alpha],
      platforms: [platform('alpha', 'magpie-alpha')],
      accounts: [current],
      usage: { a1: usage(10, 100) },
    })
    await vi.waitFor(() => expect(view!.findAll('.magpie-account-row')).toHaveLength(1))

    await button('账号与设置').trigger('click')
    await flushPromises()
    expect(login).toHaveBeenCalledWith('magpie-alpha', expect.objectContaining({ action: 'methods' }), expect.any(AbortSignal))
    view!.findComponent(MagpieLogin).vm.$emit('close')
    await flushPromises()
    expect(view!.findComponent(MagpieLogin).exists()).toBe(false)

    await button('编辑').trigger('click')
    await flushPromises()
    const labelInput = view!.findAllComponents(NInput).at(-1)!
    expect(labelInput.props('value')).toBe('开发组')
    labelInput.vm.$emit('update:value', '新名称')
    await button('保存修改').trigger('click')
    await flushPromises()
    expect(save).toHaveBeenCalledWith('alpha', { id: 'a1', label: '新名称' })
    expect(message.success).toHaveBeenCalledWith('账号已更新')

    await button('编辑').trigger('click')
    await flushPromises()
    view!.findComponent(NSwitch).vm.$emit('update:value', false)
    await button('保存修改').trigger('click')
    await flushPromises()
    expect(save).toHaveBeenLastCalledWith('alpha', { id: 'a1', label: '新名称', enabled: false })

    view!.findComponent(NPopconfirm).vm.$emit('positive-click')
    await flushPromises()
    expect(remove).toHaveBeenCalledWith('a1', 'magpie-alpha')
    expect(message.success).toHaveBeenCalledWith('账号已删除')
    await vi.waitFor(() => expect(view!.findAll('.magpie-account-row')).toHaveLength(0))
  })

  it('统一订阅页展示并保存每日签到，立即签到后刷新账本', async () => {
    const plugins = [descriptor('magpie-alpha', 'Alpha')]
    const accounts = [account('a1', 'magpie-alpha', 'alpha', { label: '开发组' })]
    const checkins: MagpieCheckins = {
      today: '2026-12-30',
      providers: [{
        pluginKey: 'magpie-alpha', provider: 'alpha', name: 'Alpha', enabled: false,
        accounts: [{
          accountId: 'a1', label: '开发组', enabled: true,
          record: {
            day: '2026-12-30', at: '2026-12-30T03:00:00.000Z', outcome: 'done',
            credit: 50, streak: 2, msg: '', until: '',
          },
        }],
      }],
    }
    const { setCheckin, runCheckin } = await render({ plugins, accounts, checkins })
    await vi.waitFor(() => expect(view!.find('.magpie-checkin-section').exists()).toBe(true))
    expect(view!.get('.magpie-checkin-section').text()).toContain('已签 1')
    expect(view!.get('.magpie-checkin-section').text()).toContain('+50 积分')
    expect(view!.get('.magpie-account-meta').text()).toContain('今日签到：今日已签 +50')

    const switchControl = view!.get('.magpie-checkin-section').findComponent(NSwitch)
    switchControl.vm.$emit('update:value', true)
    await flushPromises()
    expect(setCheckin).toHaveBeenCalledWith('magpie-alpha', 'alpha', true)
    expect(message.success).toHaveBeenCalledWith('已开启每日自动签到')
    await vi.waitFor(() => expect(
      view!.get('.magpie-checkin-section').findComponent(NSwitch).props('value')).toBe(true))

    await button('立即签到').trigger('click')
    await flushPromises()
    expect(runCheckin).toHaveBeenCalledWith('magpie-alpha', 'alpha')
    expect(message.success).toHaveBeenCalledWith(expect.stringContaining('签到完成'))
    await vi.waitFor(() => expect(view!.get('.magpie-checkin-section').text()).toContain('已领取 1 · +100 积分'))
  })

  it('每日签到按插件分卡展示，多个提供方的开关和手动签到互不干扰', async () => {
    const plugins = [descriptor('magpie-alpha', 'Alpha'), descriptor('magpie-beta', 'Beta')]
    const accounts = [account('a1', 'magpie-alpha', 'alpha'), account('b1', 'magpie-beta', 'beta')]
    const checkins: MagpieCheckins = {
      today: '2026-12-30',
      providers: [
        {
          pluginKey: 'magpie-alpha', provider: 'alpha', name: 'Alpha', enabled: true,
          accounts: [{
            accountId: 'a1', label: 'a1', enabled: true,
            record: { day: '2026-12-30', at: '2026-12-30T03:00:00.000Z', outcome: 'done', credit: 50, streak: 1, msg: '', until: '' },
          }],
        },
        {
          pluginKey: 'magpie-beta', provider: 'beta', name: 'Beta', enabled: false,
          accounts: [{ accountId: 'b1', label: 'b1', enabled: true, record: null }],
        },
      ],
    }
    const { setCheckin, runCheckin } = await render({ plugins, accounts, checkins })
    await vi.waitFor(() => expect(view!.findAll('.magpie-checkin-row')).toHaveLength(2))
    const rows = view!.findAll('.magpie-checkin-row')
    expect(rows[0]!.text()).toContain('Alpha')
    expect(rows[0]!.text()).toContain('已签 1')
    expect(rows[1]!.text()).toContain('Beta')
    expect(rows[1]!.text()).toContain('今日未签到')

    rows[1]!.findComponent(NSwitch).vm.$emit('update:value', true)
    await flushPromises()
    expect(setCheckin).toHaveBeenCalledWith('magpie-beta', 'beta', true)
    const runButtons = view!.findAllComponents(NButton).filter(item => item.text() === '立即签到')
    expect(runButtons).toHaveLength(2)
    await runButtons[1]!.trigger('click')
    await flushPromises()
    expect(runCheckin).toHaveBeenCalledWith('magpie-beta', 'beta')
  })

  it('展示固定公开登录地址并支持复制', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } })
    await render({
      plugins: [descriptor('magpie-alpha', 'Alpha')],
      platforms: [platform('alpha', 'magpie-alpha')],
    })

    await button('公开登录').trigger('click')
    await flushPromises()
    expect(document.body.textContent).toContain('固定地址，无令牌、不过期')
    expect(view!.findAllComponents(NInput).some(input => String(input.props('value') ?? '').endsWith('/magpie-login'))).toBe(true)

    await button('复制').trigger('click')
    await vi.waitFor(() => expect(writeText).toHaveBeenCalledWith(expect.stringMatching(/\/magpie-login$/)))
    expect(message.success).toHaveBeenCalledWith('已复制公开登录地址')
  })

  it('订阅卡片展示各插件的模型输出范围摘要', async () => {
    const plugins = [
      descriptor('magpie-alpha', 'Alpha'),
      descriptor('magpie-beta', 'Beta'),
      descriptor('magpie-gamma', 'Gamma'),
    ]
    await render({
      plugins,
      modelFilters: {
        'magpie-alpha': { alpha: { models: ['model-a', 'model-b'], noModels: false } },
        'magpie-beta': { beta: { models: [], noModels: true } },
      },
    })

    await vi.waitFor(() => {
      const cards = view!.findAll('.magpie-subscription-card')
      expect(cards[1]!.text()).toContain('已选 2 项')
      expect(cards[2]!.text()).toContain('不输出模型')
      expect(cards[3]!.text()).toContain('全部模型')
    })
    const cards = view!.findAll('.magpie-subscription-card')
    expect(cards[1]!.find('.magpie-subscription-model-row button').exists()).toBe(true)
    expect(cards[2]!.text()).toContain('输出模型：')
  })

  it('输出模型弹窗支持搜索、全选，并保留当前不可用的已选模型', async () => {
    const alpha = descriptor('magpie-alpha', 'Alpha')
    const providers: MagpieModelFilterProvider[] = [{
      id: 'alpha',
      name: 'Alpha',
      models: [
        { id: 'model-a', name: 'Model A', context: 128000, reasoning: true, free: true },
        { id: 'model-b', name: 'Model B', context: 64000, reasoning: false, free: false },
        { id: 'model-c', name: 'Model C', context: 0, reasoning: false, free: false },
      ],
      filter: { models: ['gone-model', 'model-a'], noModels: false },
    }]
    const { setModelFilter } = await render({
      plugins: [alpha],
      platforms: [platform('alpha', 'magpie-alpha')],
      modelFilterConfigs: { 'magpie-alpha': providers },
    })

    const card = view!.findAll('.magpie-subscription-card')[1]!
    await card.get('.magpie-subscription-model-row button').trigger('click')
    await flushPromises()
    expect(view!.findComponent(MagpieModelFilterModal).exists()).toBe(true)
    await vi.waitFor(() => expect(document.body.textContent).toContain('保留 1 个当前不可用'))
    expect(document.body.textContent).toContain('当前不可用')
    expect(document.body.textContent).toContain('已选 2 项')

    const search = document.body.querySelector<HTMLInputElement>('input[placeholder="搜索模型名称或 ID"]')
    expect(search).not.toBeNull()
    await setTextInput(search!, 'model-b')
    const rows = [...document.body.querySelectorAll('.magpie-model-row')]
    expect(rows).toHaveLength(1)
    expect(rows[0]!.textContent).toContain('Model B')

    bodyButton('全选')!.click()
    await flushPromises()
    expect(document.body.textContent).toContain('已选 3 项')
    bodyButton('保存')!.click()
    await flushPromises()

    expect(setModelFilter).toHaveBeenCalledWith(
      'magpie-alpha',
      'alpha',
      ['gone-model', 'model-a', 'model-b'],
      false,
    )
    expect(message.success).toHaveBeenCalledWith('模型输出范围已保存')
    await vi.waitFor(() => expect(view!.findComponent(MagpieModelFilterModal).exists()).toBe(false))
    await vi.waitFor(() => expect(card.text()).toContain('已选 3 项'))
  })

  it('输出模型弹窗按提供方切换，支持清空、不输出和恢复全部模型', async () => {
    const alpha = descriptor('magpie-alpha', 'Alpha')
    const providers: MagpieModelFilterProvider[] = [
      {
        id: 'alpha',
        name: 'Alpha 国内',
        models: [{ id: 'a1', name: 'A1', context: 32000, reasoning: false, free: false }],
        filter: { models: [], noModels: false },
      },
      {
        id: 'alpha-ai',
        name: 'Alpha 国际',
        models: [{ id: 'x1', name: 'X1', context: 0, reasoning: false, free: true }],
        filter: { models: ['x1'], noModels: false },
      },
    ]
    const { setModelFilter } = await render({
      plugins: [alpha],
      platforms: [platform('alpha', 'magpie-alpha'), platform('alpha-ai', 'magpie-alpha')],
      modelFilterConfigs: { 'magpie-alpha': providers },
    })
    const card = view!.findAll('.magpie-subscription-card')[1]!

    async function openModal() {
      await card.get('.magpie-subscription-model-row button').trigger('click')
      await vi.waitFor(() => expect(document.body.querySelectorAll('[role="tab"]').length).toBe(2))
    }

    await openModal()
    const tabs = [...document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]')]
    tabs[1]!.click()
    await flushPromises()
    expect(document.body.textContent).toContain('X1')
    expect(document.body.textContent).toContain('已选 1 项')

    bodyButton('清空')!.click()
    await flushPromises()
    expect(document.body.textContent).toContain('至少需要勾选一个模型')
    expect(bodyButton('保存')!.disabled).toBe(true)

    document.body.querySelector<HTMLInputElement>('input[type="radio"][value="none"]')!.click()
    await flushPromises()
    expect(bodyButton('保存')!.disabled).toBe(false)
    bodyButton('保存')!.click()
    await flushPromises()
    expect(setModelFilter).toHaveBeenCalledWith('magpie-alpha', 'alpha-ai', [], true)
    await vi.waitFor(() => expect(view!.findComponent(MagpieModelFilterModal).exists()).toBe(false))
    await vi.waitFor(() => expect(card.text()).toContain('不输出模型'))

    await openModal()
    const reloadedTabs = [...document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]')]
    reloadedTabs[1]!.click()
    await vi.waitFor(() => expect(document.body.textContent).toContain('不输出'))
    document.body.querySelector<HTMLInputElement>('input[type="radio"][value="all"]')!.click()
    await flushPromises()
    expect(bodyButton('保存')!.disabled).toBe(false)
    bodyButton('保存')!.click()
    await flushPromises()
    expect(setModelFilter).toHaveBeenLastCalledWith('magpie-alpha', 'alpha-ai', [], false)
    await vi.waitFor(() => expect(card.text()).toContain('全部模型'))
  })
})
