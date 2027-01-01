import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { api } from '@/services/api'
import MagpieLogin from './MagpieLogin.vue'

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

const methods = [{
  id: 'demo', name: 'Demo 平台', methods: [{ type: 'oauth', label: '浏览器登录' }], options: [],
}]

async function mountLogin() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  view = mount(MagpieLogin, {
    props: { id: 'magpie-demo', initialPlatform: 'demo', embedded: true },
    global: { plugins: [[VueQueryPlugin, { queryClient: client }]] },
  })
  await flushPromises()
  await vi.waitFor(() => expect(findButton('登录')).toBeTruthy())
  return view
}

function findButton(label: string) {
  return view!.findAll('button').find(item => item.text() === label)
}

describe('Magpie 登录流程', () => {
  it('auto 授权自动回调且不重复打开已由插件打开的浏览器', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null)
    const login = vi.spyOn(api, 'magpieLogin')
      .mockResolvedValueOnce(methods)
      .mockResolvedValueOnce({ prompt: null })
      .mockResolvedValueOnce({
        session: 'session-1', generation: 'generation-1', method: 'auto',
        url: 'https://login.example.test/', instructions: '在浏览器中登录后自动完成', opened: true,
      })
      .mockResolvedValueOnce({ linked: true, provider: 'demo', label: '用户 A' })

    await mountLogin()
    await findButton('登录')!.trigger('click')
    await vi.waitFor(() => expect(message.success).toHaveBeenCalledWith('已关联账号 用户 A'))

    expect(login.mock.calls.map(call => (call[1] as { action: string }).action))
      .toEqual(['methods', 'prompt', 'authorize', 'callback'])
    expect(login.mock.calls[3]![1]).toMatchObject({
      action: 'callback', session: 'session-1', generation: 'generation-1', code: '',
    })
    expect(open).not.toHaveBeenCalled()
  })

  it('auto 授权在 opened=false 时打开一次浏览器链接', async () => {
    const open = vi.spyOn(window, 'open').mockImplementation(() => null)
    vi.spyOn(api, 'magpieLogin')
      .mockResolvedValueOnce(methods)
      .mockResolvedValueOnce({ prompt: null })
      .mockResolvedValueOnce({
        session: 'session-2', generation: 'generation-2', method: 'auto',
        url: 'https://login.example.test/start', instructions: '在浏览器中登录', opened: false,
      })
      .mockResolvedValueOnce({ linked: true, provider: 'demo', label: '用户 B' })

    await mountLogin()
    await findButton('登录')!.trigger('click')
    await vi.waitFor(() => expect(message.success).toHaveBeenCalledWith('已关联账号 用户 B'))

    expect(open).toHaveBeenCalledTimes(1)
    expect(open).toHaveBeenCalledWith('https://login.example.test/start', '_blank', 'noopener,noreferrer')
  })

  it('code 授权仍等待用户提交授权码', async () => {
    const login = vi.spyOn(api, 'magpieLogin')
      .mockResolvedValueOnce(methods)
      .mockResolvedValueOnce({ prompt: null })
      .mockResolvedValueOnce({
        session: 'session-code', generation: 'generation-code', method: 'code',
        url: '', instructions: '输入授权码', opened: true,
      })
      .mockResolvedValueOnce({ linked: true, provider: 'demo', label: '用户 C' })

    await mountLogin()
    await findButton('登录')!.trigger('click')
    await vi.waitFor(() => expect(findButton('完成授权')).toBeTruthy())
    expect(login.mock.calls.map(call => (call[1] as { action: string }).action))
      .toEqual(['methods', 'prompt', 'authorize'])

    await view!.get('input[placeholder="输入授权码"]').setValue('code-123')
    await findButton('完成授权')!.trigger('click')
    await vi.waitFor(() => expect(message.success).toHaveBeenCalledWith('已关联账号 用户 C'))
    expect(login.mock.calls[3]![1]).toMatchObject({
      action: 'callback', session: 'session-code', generation: 'generation-code', code: 'code-123',
    })
  })

  it('自动登录失败时保留插件错误并允许重新开始', async () => {
    vi.spyOn(api, 'magpieLogin')
      .mockResolvedValueOnce(methods)
      .mockResolvedValueOnce({ prompt: null })
      .mockResolvedValueOnce({
        session: 'session-error', generation: 'generation-error', method: 'auto',
        url: '', instructions: '在浏览器中登录', opened: true,
      })
      .mockRejectedValueOnce(new Error('未检测到本机 Chrome 或 Edge'))

    await mountLogin()
    await findButton('登录')!.trigger('click')
    await vi.waitFor(() => expect(view!.text()).toContain('未检测到本机 Chrome 或 Edge'))
    expect(findButton('登录')).toBeTruthy()
    expect(findButton('等待授权中')).toBeUndefined()
  })
})
