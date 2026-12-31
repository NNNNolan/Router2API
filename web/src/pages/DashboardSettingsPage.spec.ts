import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, expect, it, vi } from 'vitest'
import { api, type DashboardMapping } from '@/services/api'
import DashboardSettingsPage from './DashboardSettingsPage.vue'

vi.mock('naive-ui', async importOriginal => ({
  ...await importOriginal<typeof import('naive-ui')>(),
  useMessage: () => ({ success: vi.fn(), error: vi.fn() }),
}))

afterEach(() => vi.restoreAllMocks())

const Button = { emits: ['click'], template: '<button type="button" @click="$emit(\'click\')"><slot /></button>' }
const Passthrough = { template: '<div><slot /><slot name="trigger" /></div>' }

it('已配置转发时在列表提供 Router2API 看板入口', async () => {
  const mapping: DashboardMapping = {
    pluginKey: 'magpie-workbuddy-tasks', name: 'WorkBuddy 任务', address: 'http://127.0.0.1:4390/',
    invalid: false, revision: 'rev', monitoring: false, observation: null,
  }
  vi.spyOn(api, 'dashboardMappings').mockResolvedValue([mapping])
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/settings/dashboards', name: 'dashboard-settings', component: DashboardSettingsPage },
      { path: '/dashboards/:pluginKey', name: 'dashboard-proxy', component: { template: '<div />' } },
      { path: '/plugins', name: 'plugins', component: { template: '<div />' } },
      { path: '/logs', name: 'plugin-logs', component: { template: '<div />' } },
    ],
  })
  await router.push('/settings/dashboards')
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const view = mount(DashboardSettingsPage, {
    global: {
      plugins: [router, [VueQueryPlugin, { queryClient: client }]],
      stubs: {
        NAlert: Passthrough, NButton: Button, NEmpty: Passthrough, NIcon: true,
        NInput: { props: ['value'], template: '<input :value="value" />' }, NPopconfirm: Passthrough, NSpin: true,
      },
    },
  })
  await flushPromises()
  expect(view.text()).toContain('http://127.0.0.1:4390/')
  const link = view.get('a[href="/dashboards/magpie-workbuddy-tasks"]')
  expect(link.text()).toContain('查看看板')
  expect(link.attributes('target')).toBeUndefined()
})
