import { flushPromises, mount, RouterLinkStub, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { NButton, NInput, NPagination, NSelect } from 'naive-ui'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { api, type ModelPlazaModel } from '@/services/api'
import ModelPlazaPage from './ModelPlazaPage.vue'

const message = vi.hoisted(() => ({ success: vi.fn(), warning: vi.fn(), info: vi.fn(), error: vi.fn() }))
vi.mock('naive-ui', async importOriginal => ({ ...await importOriginal<typeof import('naive-ui')>(), useMessage: () => message }))

let view: VueWrapper | undefined
let client: QueryClient | undefined
const models: ModelPlazaModel[] = Array.from({ length: 30 }, (_, index) => ({
  id: `${index < 25 ? 'proxy' : 'other'}/model-${index}`,
  displayName: index === 29 ? 'DeepSeek-R1' : `CustomModel-${index}`,
  platform: index < 25 ? 'proxy' : 'other', platformName: index < 25 ? '代理平台' : '另一平台',
  isFree: false,
  contextWindow: 128000, inputLimit: 64000, outputLimit: 8000,
  supportsReasoning: true, reasoningLevels: ['high', 'low'], reasoningTokenLimit: null,
}))
const platformResults = [{ platform: 'proxy', modelCount: 25, error: null }, { platform: 'other', modelCount: 5, error: null }]

afterEach(() => { view?.unmount(); client?.clear(); vi.restoreAllMocks(); vi.clearAllMocks(); vi.unstubAllGlobals() })

function render() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  view = mount(ModelPlazaPage, { global: {
    plugins: [[VueQueryPlugin, { queryClient: client }]], renderStubDefaultSlot: true,
    stubs: { ...Object.fromEntries(['NAlert', 'NButton', 'NEmpty', 'NIcon', 'NInput', 'NPagination', 'NSelect', 'NSpin', 'ResponsiveFilterPanel'].map(name => [name, true])), RouterLink: RouterLinkStub },
  } })
  return view
}

describe('模型广场查询与操作', () => {
  it('分页、搜索、平台筛选及每页数量变化保持一致，筛选时回到第一页', async () => {
    vi.spyOn(api, 'modelPlaza').mockResolvedValue({ updatedAt: '2026-10-19T00:00:00Z', source: 'test', models, platformResults })
    const page = render()
    expect(page.find('.center-spin').exists()).toBe(true)
    await vi.waitFor(() => expect(page.findAll('article')).toHaveLength(20))
    page.getComponent(NPagination).vm.$emit('update:page', 2)
    await flushPromises()
    expect(page.findAll('article')).toHaveLength(10)
    page.getComponent(NInput).vm.$emit('update:value', 'deepseek')
    await flushPromises()
    expect(page.findAll('article')).toHaveLength(1)
    expect(page.getComponent(NPagination).props('page')).toBe(1)
    expect(page.get('article').text()).toContain('DeepSeek-R1')
    page.getComponent(NInput).vm.$emit('update:value', '')
    page.findAllComponents(NSelect)[0]!.vm.$emit('update:value', 'proxy')
    await flushPromises()
    expect(page.text()).toContain('共 25 个模型')
    expect(page.findAll('article').every(card => card.text().includes('代理平台'))).toBe(true)
    page.getComponent(NPagination).vm.$emit('update:page', 2)
    await flushPromises()
    expect(page.findAll('article')).toHaveLength(5)
    page.getComponent(NPagination).vm.$emit('update:pageSize', 40)
    await flushPromises()
    expect(page.findAll('article')).toHaveLength(25)
    expect(page.getComponent(NPagination).props('page')).toBe(1)
    expect(page.getComponent(NPagination).props('pageSizes')).toEqual([20, 40, 80])
    expect(page.getComponent(NPagination).props('showSizePicker')).toBe(true)
  })

  it('刷新替换模型缓存并收敛页码，失败保留已有目录并明确提示', async () => {
    vi.spyOn(api, 'modelPlaza').mockResolvedValue({ updatedAt: '', source: 'test', models, platformResults })
    const refresh = vi.spyOn(api, 'refreshModelPlaza').mockResolvedValue({ updatedAt: '', source: 'test', models: [models[29]!], platformResults: [{ platform: 'other', modelCount: 1, error: null }] })
    const page = render()
    await vi.waitFor(() => expect(page.findAll('article')).toHaveLength(20))
    page.getComponent(NPagination).vm.$emit('update:page', 2)
    page.getComponent(NButton).vm.$emit('click')
    await vi.waitFor(() => expect(page.findAll('article')).toHaveLength(1))
    expect(page.getComponent(NPagination).props('page')).toBe(1)
    expect(message.success).toHaveBeenCalled()
    refresh.mockRejectedValue(new Error('刷新失败'))
    page.getComponent(NButton).vm.$emit('click')
    await vi.waitFor(() => expect(message.error).toHaveBeenCalledWith('刷新失败'))
    expect(page.get('article').text()).toContain('DeepSeek-R1')
  })

  it('目录加载失败显示重试入口，重试后空目录显示空态', async () => {
    const load = vi.spyOn(api, 'modelPlaza').mockRejectedValue(new Error('目录失败'))
    const page = render()
    await vi.waitFor(() => expect(page.text()).toContain('目录失败'), { timeout: 4000 })
    load.mockResolvedValue({ updatedAt: '', source: 'test', models: [], platformResults: [] })
    page.findAllComponents(NButton).at(-1)!.vm.$emit('click')
    await vi.waitFor(() => expect(page.find('.model-plaza-empty').exists()).toBe(true))
    expect(page.find('article').exists()).toBe(false)
  })

  it('部分刷新失败不显示旧模型或全部成功，重试只替换失败平台', async () => {
    vi.spyOn(api, 'modelPlaza').mockResolvedValue({ updatedAt: '', source: 'test', models: [models[0]!, models[29]!], platformResults })
    const refresh = vi.spyOn(api, 'refreshModelPlaza').mockResolvedValueOnce({
      updatedAt: '', source: 'test', models: [models[0]!], platformResults: [
        { platform: 'proxy', modelCount: 1, error: null }, { platform: 'other', modelCount: null, error: '查询超时' },
        { platform: 'zero', modelCount: 0, error: null },
      ],
    }).mockResolvedValueOnce({ updatedAt: '', source: 'test', models: [models[29]!], platformResults: [{ platform: 'other', modelCount: 1, error: null }] })
    const page = render()
    await vi.waitFor(() => expect(page.findAll('article')).toHaveLength(2))
    await page.get('[aria-label="刷新模型目录"]').trigger('click')
    await vi.waitFor(() => expect(page.findAll('article')).toHaveLength(1))
    expect(page.text()).toContain('成功 2，失败 1')
    expect(page.text()).toContain('查询超时')
    expect(page.text()).toContain('成功 · 0 个模型')
    expect(message.success).not.toHaveBeenCalled()
    await page.get('[aria-label="重试 other"]').trigger('click')
    await vi.waitFor(() => expect(page.findAll('article')).toHaveLength(2))
    expect(refresh.mock.calls).toEqual([[undefined], ['other']])
    expect(page.text()).toContain('成功 3，失败 0')
    expect(page.find('[aria-label="重试 other"]').exists()).toBe(false)
  })

  it('复制完整卡片 ID 并将同一模型带到测试页，不发推理请求', async () => {
    const example = { ...models[0]!, id: 'proxy/nested/with space' }
    vi.spyOn(api, 'modelPlaza').mockResolvedValue({ updatedAt: '', source: 'test', models: [example], platformResults: [{ platform: 'proxy', modelCount: 1, error: null }] })
    const writeText = vi.fn().mockResolvedValue(undefined)
    vi.stubGlobal('navigator', { ...navigator, clipboard: { writeText } })
    const execute = vi.spyOn(api, 'v1Request')
    const page = render()
    await vi.waitFor(() => expect(page.find('article').exists()).toBe(true))
    const card = page.get('article')
    await card.getComponent(NButton).trigger('click')
    expect(writeText).toHaveBeenCalledWith(example.id)
    expect(card.getComponent(RouterLinkStub).props('to')).toEqual({ name: 'test', query: { model: example.id } })
    expect(execute).not.toHaveBeenCalled()
  })

  it('为提供方声明免费的模型显示免费标记，普通模型不显示', async () => {
    const paid = { ...models[0]!, id: 'proxy/paid', displayName: 'Paid Model' }
    const free = { ...models[0]!, id: 'proxy/free', displayName: 'Free Model', isFree: true }
    vi.spyOn(api, 'modelPlaza').mockResolvedValue({
      updatedAt: '', source: 'test', models: [paid, free],
      platformResults: [{ platform: 'proxy', modelCount: 2, error: null }],
    })
    const page = render()
    await vi.waitFor(() => expect(page.findAll('article')).toHaveLength(2))
    const cards = page.findAll('article')
    expect(cards[0]!.text()).not.toContain('免费')
    expect(cards[1]!.text()).toContain('免费')
  })
})
