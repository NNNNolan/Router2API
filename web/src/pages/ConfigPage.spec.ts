import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { NButton, NInput, NSelect } from 'naive-ui'
import { afterEach, expect, it, vi } from 'vitest'
import { api, type ConfigSnapshot } from '@/services/api'
import ConfigPage from './ConfigPage.vue'

const message = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }))
vi.mock('naive-ui', async importOriginal => ({ ...await importOriginal<typeof import('naive-ui')>(), useMessage: () => message }))
const initial: ConfigSnapshot = {
  magpie: { bunPath: '', resolvedPath: '/usr/local/bin/bun', downloadVersion: null, error: null, checkinStartTime: '10:00' },
  configPath: 'test/config.json', fileExists: true, source: 'test', appearance: { theme: 'default', colorMode: 'light' },
  auth: { adminEnabled: true, sessionLifetimeHours: 12, administratorCount: 1, apiKeyEnabled: true, apiKeyPreview: '********', apiKeyConfigured: true },
  database: { path: 'test.db', logPath: 'test.logs.db' }, redis: { connectionString: '', instanceName: 'test:' },
  logging: { dataRetentionDays: 30, cleanupCron: '0 0 3 * * *', minimumPluginLogLevel: 'Information' },
}
let view: VueWrapper | undefined
let client: QueryClient | undefined
afterEach(() => { view?.unmount(); client?.clear(); vi.restoreAllMocks(); vi.clearAllMocks() })

async function render() {
  vi.spyOn(api, 'config').mockResolvedValue(initial)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['appearance'], initial.appearance)
  view = mount(ConfigPage, { global: { plugins: [[VueQueryPlugin, { queryClient: client }]] } })
  await flushPromises()
  await vi.waitFor(() => expect(view!.findAllComponents(NSelect)).toHaveLength(2))
  view.findAllComponents(NSelect)[0]!.vm.$emit('update:value', 'minimal')
  view.findAllComponents(NInput).find(input => input.props('value') === 'test.logs.db')!.vm.$emit('update:value', 'custom-logs.db')
  await flushPromises()
  return view
}

async function save() {
  view!.findAllComponents(NButton).find(button => button.text() === '保存配置')!.vm.$emit('click')
  await flushPromises()
}

it('选择主题后保存到服务器，成功后才更新全局主题', async () => {
  const write = vi.spyOn(api, 'saveConfig').mockResolvedValue({ ...initial, appearance: { theme: 'minimal', colorMode: 'light' } })
  await render()
  expect(client!.getQueryData(['appearance'])).toEqual({ theme: 'default', colorMode: 'light' })
  await save()
  expect(write).toHaveBeenCalledWith(expect.objectContaining({ appearance: { theme: 'minimal' } }))
  expect(write).toHaveBeenCalledWith(expect.objectContaining({ database: { path: 'test.db', logPath: 'custom-logs.db' } }))
  expect(client!.getQueryData(['appearance'])).toEqual({ theme: 'minimal', colorMode: 'light' })
  expect(message.success).toHaveBeenCalled()
})

it('自动检测到的 Bun 路径只用于提示，手动指定才保存覆盖路径', async () => {
  const write = vi.spyOn(api, 'saveConfig').mockResolvedValue(initial)
  const page = await render()
  const path = page.get<HTMLInputElement>('input[aria-label="Bun 可执行文件路径"]')
  expect(path.element.value).toBe('')
  expect(page.text()).toContain('/usr/local/bin/bun')
  await path.setValue('D:\\Apps\\bun.exe')
  await save()
  expect(write).toHaveBeenCalledWith(expect.objectContaining({ magpie: { bunPath: 'D:\\Apps\\bun.exe' } }))
})

it('保存 Magpie 每日签到开始时间（北京时间）', async () => {
  const write = vi.spyOn(api, 'saveConfig').mockResolvedValue({
    ...initial,
    magpie: { ...initial.magpie!, checkinStartTime: '08:30' },
  })
  const page = await render()
  const input = page.get<HTMLInputElement>('input[aria-label="Magpie 每日签到开始时间（北京时间）"]')
  expect(input.element.value).toBe('10:00')
  await input.setValue('08:30')
  await save()
  expect(write).toHaveBeenCalledWith(expect.objectContaining({ magpie: { checkinStartTime: '08:30' } }))
})

it('保存失败保留编辑选择和已生效的主题，并显示错误', async () => {
  vi.spyOn(api, 'saveConfig').mockRejectedValue(new Error('写入失败'))
  const page = await render()
  await save()
  expect(client!.getQueryData(['appearance'])).toEqual({ theme: 'default', colorMode: 'light' })
  expect(page.findAllComponents(NSelect)[0]!.props('value')).toBe('minimal')
  expect(message.error).toHaveBeenCalledWith('写入失败')
  expect(message.success).not.toHaveBeenCalled()
})
