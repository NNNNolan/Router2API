import { flushPromises, mount } from '@vue/test-utils'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, expect, it, vi } from 'vitest'
import { api } from '@/services/api'
import DashboardProxyPage from './DashboardProxyPage.vue'

afterEach(() => vi.restoreAllMocks())

const Button = { emits: ['click'], template: '<button type="button" @click="$emit(\'click\')"><slot /></button>' }
const Alert = { props: ['title'], template: '<div class="alert" role="alert">{{ title }}<slot /></div>' }
const Spin = { template: '<div class="spin" />' }

async function mountPage() {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/dashboards/:pluginKey', name: 'dashboard-proxy', component: DashboardProxyPage, props: true },
      { path: '/settings/dashboards', name: 'dashboard-settings', component: { template: '<div />' } },
      { path: '/plugins/:pluginKey', name: 'plugin-page', component: { template: '<div />' } },
    ],
  })
  await router.push('/dashboards/magpie-workbuddy-tasks')
  return mount(DashboardProxyPage, {
    props: { pluginKey: 'magpie-workbuddy-tasks' },
    global: { plugins: [router], stubs: { NButton: Button, NAlert: Alert, NSpin: Spin } },
  })
}

it('通过同源代理加载看板，失败后重试并保留 sandbox 限制', async () => {
  const proxy = vi.spyOn(api, 'dashboardProxy')
    .mockRejectedValueOnce(new Error('看板配置已更新，请刷新后重试'))
    .mockResolvedValueOnce({ url: '/api/magpie/dashboard/token-a/', title: 'WorkBuddy 任务', revision: 'rev-a' })
    .mockResolvedValueOnce({ url: '/api/magpie/dashboard/token-b/', title: 'WorkBuddy 任务', revision: 'rev-a' })
  const view = await mountPage()
  await flushPromises()
  expect(proxy).toHaveBeenCalledWith('magpie-workbuddy-tasks')
  expect(view.find('iframe').exists()).toBe(false)
  expect(view.text()).toContain('看板配置已更新，请刷新后重试')

  await view.get('button').trigger('click')
  await flushPromises()
  const frame = view.get('iframe')
  expect(frame.attributes('src')).toBe('/api/magpie/dashboard/token-a/')
  expect(frame.attributes('sandbox')).not.toContain('allow-same-origin')
  expect(frame.attributes('sandbox')).toContain('allow-scripts')
  expect(view.text()).toContain('WorkBuddy 任务')

  await view.findAll('button').find(button => button.text().includes('刷新看板'))!.trigger('click')
  await flushPromises()
  expect(view.get('iframe').attributes('src')).toBe('/api/magpie/dashboard/token-b/')
  expect(proxy).toHaveBeenCalledTimes(3)
})
