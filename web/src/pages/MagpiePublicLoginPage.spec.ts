import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { api } from '@/services/api'
import MagpieLogin from './MagpieLogin.vue'
import MagpiePublicLoginPage from './MagpiePublicLoginPage.vue'

const message = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn(), warning: vi.fn() }))
vi.mock('naive-ui', async importOriginal => ({
  ...await importOriginal<typeof import('naive-ui')>(),
  useMessage: () => message,
}))

let view: VueWrapper | undefined
let client: QueryClient | undefined
afterEach(() => {
  view?.unmount()
  client?.clear()
  vi.restoreAllMocks()
  vi.clearAllMocks()
})

function mountPage() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  view = mount(MagpiePublicLoginPage, {
    global: { plugins: [[VueQueryPlugin, { queryClient: client }]] },
  })
  return view
}

describe('Magpie 公开登录页', () => {
  it('无需管理员登录即可选择平台并只展示账号名称', async () => {
    vi.spyOn(api, 'magpiePublicLoginProviders').mockResolvedValue([{
      pluginKey: 'magpie-demo', provider: 'demo', providerName: 'Demo 平台',
    }])
    const publicLogin = vi.spyOn(api, 'magpiePublicLogin')
      .mockResolvedValueOnce([{ id: 'demo', name: 'Demo 平台', methods: [{ type: 'api', label: 'API Key' }], options: [] }])
      .mockResolvedValueOnce({ prompt: null })
      .mockResolvedValueOnce({ linked: true, provider: 'demo', label: 'demo@example.com' })
    const adminLogin = vi.spyOn(api, 'magpieLogin')

    mountPage()
    await vi.waitFor(() => expect(view!.findComponent(MagpieLogin).exists()).toBe(true))
    expect(api.magpiePublicLoginProviders).toHaveBeenCalled()
    expect(adminLogin).not.toHaveBeenCalled()

    await view!.get('input[type="password"]').setValue('demo-key')
    const submit = view!.findAll('button').find(item => item.text() === '登录')!
    await submit.trigger('click')
    await flushPromises()
    await vi.waitFor(() => expect(view!.find('.public-login-success').exists()).toBe(true))
    expect(view!.find('.public-login-success strong').text()).toBe('demo@example.com 账号登录成功')
    expect(view!.text()).not.toContain('积分')
    expect(publicLogin).toHaveBeenCalledWith(
      'magpie-demo',
      expect.objectContaining({ action: 'apiKey', provider: 'demo', method: 0, key: 'demo-key' }),
      expect.any(AbortSignal),
    )
  })

  it('没有可用 Magpie 插件时显示空状态', async () => {
    vi.spyOn(api, 'magpiePublicLoginProviders').mockResolvedValue([])
    mountPage()
    await vi.waitFor(() => expect(view!.text()).toContain('暂无可登录的 Magpie 订阅插件'))
    expect(view!.findComponent(MagpieLogin).exists()).toBe(false)
  })
})
