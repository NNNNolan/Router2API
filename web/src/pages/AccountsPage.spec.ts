import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { NButton, NDataTable, NInput, NModal, NPagination, NSelect, NSwitch, type DialogOptions } from 'naive-ui'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, type Account, type MagpieUsage, type Platform } from '@/services/api'
import AccountsPage from './AccountsPage.vue'

const message = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }))
const dialog = vi.hoisted(() => ({ warning: vi.fn() }))
vi.mock('naive-ui', async importOriginal => ({
  ...await importOriginal<typeof import('naive-ui')>(),
  useMessage: () => message,
  useDialog: () => dialog,
}))

let view: VueWrapper | undefined
let client: QueryClient | undefined
let confirmation: DialogOptions
const accounts: Account[] = ['a', 'b', 'c'].map(id => ({
  id, pluginKey: `plugin-${id}`, platform: `platform-${id}`, label: `账号 ${id}`,
  enabled: true, credentialKind: 'apiKey', credential: {},
}))
const usageWindow = (name: string, display: string, amount: number, limit: number) => ({
  name, used: 0, resetsAt: '2099-01-01T00:00:00Z', resetSecs: 0, display, amount, limit,
  unit: 'credits', balance: null, runsOutAt: '', runsOut: 0, aside: name !== 'Total credits',
})
const usageFixture = (): MagpieUsage => ({
  plan: 'Free plan', balance: '', error: '', signIn: 'kept', resets: null,
  windows: [
    usageWindow('Credits', '0.05 / 500', 0.05, 500),
    usageWindow('Extra credits', '0 / 157', 0, 157),
    usageWindow('Total credits', '0.05 / 657', 0.05, 657),
  ],
})

beforeEach(() => {
  dialog.warning.mockImplementation((options: DialogOptions) => {
    confirmation = options
    return options
  })
})
afterEach(() => { view?.unmount(); client?.clear(); vi.restoreAllMocks(); vi.clearAllMocks() })

async function render(initial = accounts, platforms: Platform[] = [], pluginKey?: string, usage?: MagpieUsage) {
  let stored = [...initial]
  vi.spyOn(api, 'accounts').mockImplementation(async (params = {}) => {
    const filtered = stored.filter(account => (!params.pluginKey || account.pluginKey === params.pluginKey)
      && (!params.platform || account.platform === params.platform)
      && (!params.state || params.state === 'Active')
      && (!params.keyword || account.label?.includes(params.keyword)))
    const page = params.page ?? 1
    const pageSize = params.pageSize ?? 20
    return { items: filtered.slice((page - 1) * pageSize, page * pageSize), page, pageSize, total: filtered.length, totalPages: Math.ceil(filtered.length / pageSize) }
  })
  vi.spyOn(api, 'platforms').mockResolvedValue(platforms)
  vi.spyOn(api, 'magpieUsage').mockResolvedValue(usage ?? {
    plan: '', balance: '', error: '', signIn: '', resets: null, windows: [],
  })
  vi.spyOn(api, 'deleteAccount').mockImplementation(async (id, pluginKey) => {
    stored = stored.filter(account => account.id !== id || account.pluginKey !== pluginKey)
  })
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  view = mount(AccountsPage, { props: { pluginKey }, global: {
    plugins: [[VueQueryPlugin, { queryClient: client }]],
    renderStubDefaultSlot: true,
    stubs: Object.fromEntries(['NForm', 'NFormItem', 'NInput', 'NModal', 'NPagination', 'NSelect', 'ResponsiveFilterPanel', 'RouterLink'].map(name => [name, true])),
  } })
  await flushPromises()
  return view
}

const platformFixture = (name: string, pluginKey: string, credentialKinds?: string[], enabled = true): Platform => ({ name, displayName: name, pluginKey, credentialKinds, enabled, probeEndpoint: null })
const formSelect = (placeholder: string) => view!.findAllComponents(NSelect).find(select => select.props('placeholder') === placeholder)!
const action = (label: string) => view!.findAllComponents(NButton).find(button => button.text() === label)!

describe('按插件配置账号', () => {
  it('Magpie 显示登录身份，只提交别名，新增账号走插件登录', async () => {
    const platform = { ...platformFixture('workbuddy', 'magpie-opencode-workbuddy-auth', ['Custom']), magpie: true }
    const account = { ...accounts[0], pluginKey: platform.pluginKey, platform: platform.name, label: '开发组', credentialKind: 'Magpie',
      expiresAt: '2020-01-01T00:00:00Z', credential: { accountId: '测试用户', uid: 'user-1', authType: 'oauth', refreshSupported: true } }
    const save = vi.spyOn(api, 'saveAccount').mockResolvedValue(account)
    const page = await render([account], [platform], undefined, usageFixture())
    expect(page.get('tbody').text()).toContain('Magpie · OAuth')
    expect(page.get('tbody').text()).toContain('Free plan')
    expect(page.get('tbody').text()).toContain('总积分 0.05 / 657 积分')
    expect(api.magpieUsage).toHaveBeenCalledWith(platform.pluginKey, platform.name, account.id, expect.any(AbortSignal))
    await action('编辑').trigger('click')
    const identity = document.body.querySelector('.magpie-identity')
    expect(identity?.textContent).toContain('测试用户')
    expect(identity?.textContent).toContain('UID user-1')
    expect(identity?.textContent).toContain('待刷新')
    expect(identity?.textContent).toContain('账户积分')
    expect(identity?.textContent).toContain('额外积分')
    expect(identity?.textContent).toContain('0.05 / 657 积分')
    const check = vi.spyOn(api, 'checkAccount').mockResolvedValue({ valid: true })
    await action('检测账号').trigger('click')
    await flushPromises()
    expect(check).toHaveBeenCalledWith(account.id)
    expect(formSelect('先选择平台')).toBeUndefined()
    page.findAllComponents(NInput).at(-1)!.vm.$emit('update:value', '新别名')
    await action('保存修改').trigger('click')
    await flushPromises()
    expect(save).toHaveBeenCalledWith('workbuddy', { id: account.id, label: '新别名' })
    await action('编辑').trigger('click')
    page.getComponent(NSwitch).vm.$emit('update:value', false)
    await action('保存修改').trigger('click')
    await flushPromises()
    expect(save).toHaveBeenLastCalledWith('workbuddy', { id: account.id, label: '开发组', enabled: false })

    const login = vi.spyOn(api, 'magpieLogin')
      .mockResolvedValueOnce([{ id: 'workbuddy', methods: [{ type: 'oauth', label: '授权' }] }])
      .mockResolvedValueOnce({ prompt: null })
      .mockResolvedValueOnce({ session: 'session', generation: 'generation', method: 'auto' })
      .mockResolvedValueOnce({ linked: true, provider: 'workbuddy', label: '测试用户' })
    await action('新增账号').trigger('click')
    await action('前往登录').trigger('click')
    await flushPromises()
    await action('登录').trigger('click')
    await flushPromises()
    await action('完成授权').trigger('click')
    await flushPromises()
    expect(login).toHaveBeenLastCalledWith(platform.pluginKey, expect.objectContaining({ action: 'callback', provider: 'workbuddy' }), expect.any(AbortSignal))
    expect(message.success).toHaveBeenCalledWith('已关联账号 测试用户')
    expect(api.accounts).toHaveBeenLastCalledWith(expect.objectContaining({ platform: 'workbuddy' }))
    expect(save).toHaveBeenCalledTimes(2)
  })

  it('只在一个实际平台可用时预选；多平台手动选择，按逐平台声明保存', async () => {
    await render([], [platformFixture('one', 'package', ['OAuth']), platformFixture('two', 'package', ['Cookie']),
      platformFixture('elsewhere', 'other'), platformFixture('off', 'package', [], false)], 'package')
    expect(api.accounts).toHaveBeenCalledWith(expect.objectContaining({ pluginKey: 'package' }))
    await action('新增账号').trigger('click')
    const platform = formSelect('请选择实际平台')
    const kinds = formSelect('先选择平台')
    expect(platform.props('value')).toBeNull()
    expect(platform.props('options')!.map(option => option.value)).toEqual(['one', 'two'])
    expect(action('保存账号').props('disabled')).toBe(true)
    platform.vm.$emit('update:value', 'one')
    await flushPromises()
    expect(kinds.props('options')!.map(option => option.value)).toEqual(['oauth'])
    platform.vm.$emit('update:value', 'two')
    await flushPromises()
    expect(kinds.props('options')!.map(option => option.value)).toEqual(['cookie'])
    const save = vi.spyOn(api, 'saveAccount').mockResolvedValue(accounts[0])
    view!.findAllComponents(NInput).at(-1)!.vm.$emit('update:value', 'fixture')
    await action('保存账号').trigger('click')
    expect(save).toHaveBeenCalledWith('two', expect.objectContaining({ credentialKind: 'cookie', credential: { cookie: 'fixture' } }))
  })

  it('未声明类型保留手工录入；账号原有类型即使不再声明也可以编辑', async () => {
    await render([accounts[0]], [platformFixture('only', 'legacy'), platformFixture(accounts[0].platform, accounts[0].pluginKey, ['Cookie'])], 'legacy')
    await action('新增账号').trigger('click')
    expect(formSelect('请选择实际平台').props('value')).toBe('only')
    expect(formSelect('先选择平台').props('options')).toHaveLength(6)
    await view!.setProps({ pluginKey: accounts[0].pluginKey })
    await flushPromises()
    await view!.get('tbody').findAll('button').find(button => button.text() === '编辑')!.trigger('click')
    expect(formSelect('先选择平台').props('options')!.map(option => option.value)).toEqual(['apiKey', 'cookie'])
    expect(formSelect('先选择平台').props('value')).toBe('apiKey')
  })

  it('没有可用平台时引导插件管理，不允许保存到假平台', async () => {
    const page = await render([], [platformFixture('disabled', 'empty', [], false)], 'empty')
    expect(page.text()).toContain('前往插件管理')
    expect(action('新增账号').props('disabled')).toBe(true)
    expect(page.getComponent(NModal).props('show')).toBe(false)
  })
})

function batchDelete() {
  return view!.findAllComponents(NButton).find(button => button.text() === '批量删除')!
}

async function selectAll() {
  await view!.get('thead [role="checkbox"]').trigger('click')
  await flushPromises()
}

async function confirm() {
  await confirmation.onPositiveClick!(new MouseEvent('click'))
  await flushPromises()
}

describe('账号多选与批量删除', () => {
  it('支持单选、半选、全选当前页及取消全选，未选中时禁用删除', async () => {
    const page = await render()
    expect(batchDelete().props('disabled')).toBe(true)
    await page.get('tbody [role="checkbox"]').trigger('click')
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual(['a'])
    expect(page.get('thead [role="checkbox"]').attributes('aria-checked')).toBe('mixed')
    expect(page.text()).toContain('已选 1 个账号')
    expect(batchDelete().props('disabled')).toBe(false)
    await selectAll()
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual(['a', 'b', 'c'])
    expect(page.get('thead [role="checkbox"]').attributes('aria-checked')).toBe('true')
    await selectAll()
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual([])
    expect(batchDelete().props('disabled')).toBe(true)
  })

  it.each(['page', 'pageSize', 'platform', 'state', 'keyword'])('%s 改变时清空选择，不携带旧页或旧筛选的账号', async change => {
    const page = await render()
    await selectAll()
    if (change === 'page' || change === 'pageSize') {
      page.getComponent(NPagination).vm.$emit(`update:${change === 'page' ? 'page' : 'page-size'}`, change === 'page' ? 2 : 50)
    } else if (change === 'keyword') {
      page.getComponent(NInput).vm.$emit('update:value', '账号 a')
    } else {
      page.findAllComponents(NSelect)[change === 'platform' ? 0 : 1].vm.$emit('update:value', change === 'platform' ? 'platform-a' : 'Active')
    }
    await flushPromises()
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual([])
    expect(batchDelete().props('disabled')).toBe(true)
    expect(api.deleteAccount).not.toHaveBeenCalled()
  })

  it('确认前不发送删除，确认后仅删除所选账号并携带所属插件，完成后刷新', async () => {
    const page = await render()
    await page.get('tbody [role="checkbox"]').trigger('click')
    await batchDelete().trigger('click')
    expect(confirmation.content).toContain('账号 a')
    expect(api.deleteAccount).not.toHaveBeenCalled()
    await confirm()
    expect(api.deleteAccount).toHaveBeenCalledExactlyOnceWith('a', 'plugin-a')
    expect(api.accounts).toHaveBeenCalledTimes(2)
    expect(page.getComponent(NDataTable).props('data')!.map(account => account.id)).toEqual(['b', 'c'])
    expect(batchDelete().props('disabled')).toBe(true)
    expect(message.success).toHaveBeenCalledWith('账号已删除')
  })

  it('部分删除失败时显示成功和失败数量与原因，仅保留失败项选中以便重试', async () => {
    const page = await render()
    vi.mocked(api.deleteAccount).mockRejectedValueOnce(new Error('账号 a 删除失败'))
    await selectAll()
    await batchDelete().trigger('click')
    expect(confirmation.content).toContain('3 个账号')
    await confirm()
    expect(api.deleteAccount).toHaveBeenCalledTimes(3)
    expect(api.deleteAccount).toHaveBeenCalledWith('b', 'plugin-b')
    expect(api.deleteAccount).toHaveBeenCalledWith('c', 'plugin-c')
    expect(message.error).toHaveBeenCalledWith('已删除 2 个账号，1 个删除失败：账号 a 删除失败')
    expect(message.success).not.toHaveBeenCalled()
    expect(page.getComponent(NDataTable).props('data')!.map(account => account.id)).toEqual(['a'])
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual(['a'])
    expect(batchDelete().props('disabled')).toBe(false)
    await batchDelete().trigger('click')
    await confirm()
    expect(page.getComponent(NDataTable).props('data')).toEqual([])
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual([])
  })

  it('删除过程中显示加载状态、禁用重复操作并固定本次确认的账号', async () => {
    const page = await render()
    let finish!: () => void
    vi.mocked(api.deleteAccount).mockImplementationOnce(() => new Promise<void>(resolve => { finish = resolve }))
    await selectAll()
    await batchDelete().trigger('click')
    const pending = confirmation.onPositiveClick!(new MouseEvent('click'))
    await flushPromises()
    expect(batchDelete().props('loading')).toBe(true)
    expect(batchDelete().props('disabled')).toBe(true)
    expect(confirmation.loading).toBe(true)
    expect(confirmation.negativeButtonProps?.disabled).toBe(true)
    await selectAll()
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual(['a', 'b', 'c'])
    expect(await confirmation.onPositiveClick!(new MouseEvent('click'))).toBe(false)
    expect(api.deleteAccount).toHaveBeenCalledTimes(3)
    finish()
    await pending
    await flushPromises()
    expect(batchDelete().props('loading')).toBe(false)
    expect(message.success).toHaveBeenCalledWith('已删除 3 个账号')
  })

  it('末页删空后回到有效页，全选不会删除其他页', async () => {
    const initial = Array.from({ length: 21 }, (_, index) => ({ ...accounts[0], id: `account-${index}`, label: `账号 ${index}` }))
    const page = await render(initial)
    page.getComponent(NPagination).vm.$emit('update:page', 2)
    await flushPromises()
    await selectAll()
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual(['account-20'])
    await batchDelete().trigger('click')
    await confirm()
    expect(api.deleteAccount).toHaveBeenCalledExactlyOnceWith('account-20', 'plugin-a')
    expect(page.getComponent(NPagination).props('page')).toBe(1)
    expect(page.getComponent(NDataTable).props('data')).toHaveLength(20)
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual([])
  })

  it('原有单个删除同步清理已选账号，空列表无法批量删除', async () => {
    const page = await render([accounts[0]])
    await selectAll()
    await page.get('tbody').findAll('button').find(button => button.text() === '删除')!.trigger('click')
    expect(api.deleteAccount).not.toHaveBeenCalled()
    await confirm()
    expect(api.deleteAccount).toHaveBeenCalledExactlyOnceWith('a', 'plugin-a')
    expect(page.getComponent(NDataTable).props('checkedRowKeys')).toEqual([])
    expect(page.text()).toContain('还没有账号')
    expect(batchDelete().props('disabled')).toBe(true)
  })
})
