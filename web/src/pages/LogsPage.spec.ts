import { flushPromises, mount, RouterLinkStub, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { NModal, NPagination, NSelect } from 'naive-ui'
import { afterEach, expect, it, vi } from 'vitest'
import { api, type RequestLog } from '@/services/api'
import LogsPage from './LogsPage.vue'

let view: VueWrapper | undefined
let client: QueryClient | undefined
afterEach(() => { view?.unmount(); client?.clear(); vi.restoreAllMocks() })

it('按服务器结果筛选并重置页码，紧凑行打开同一请求详情和链路', async () => {
  const row: RequestLog = { id: 'row-id', traceId: 'trace-id', model: 'fixture/model', platform: 'fixture',
    statusCode: 200, cancelled: true, success: false, durationMs: 37, createdAt: '2026-11-10T12:00:00Z', ttfbMs: null, usage: null }
  const logs = vi.spyOn(api, 'logs').mockImplementation(async (params = {}) => ({ items: [row], page: params.page ?? 1, pageSize: 20, total: 40, totalPages: 2 }))
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const modal = { name: 'Modal', props: ['show'], template: '<section v-if="show"><slot /></section>' }
  view = mount(LogsPage, { global: { plugins: [[VueQueryPlugin, { queryClient: client }]], renderStubDefaultSlot: true,
    stubs: { ...Object.fromEntries(['NCard', 'NDataTable', 'NDatePicker', 'NInput', 'NPagination', 'NSelect', 'ResponsiveFilterPanel'].map(name => [name, true])), NModal: modal, Modal: modal, RouterLink: RouterLinkStub } } })
  await flushPromises()
  view.getComponent(NPagination).vm.$emit('update:page', 2)
  await flushPromises()
  expect(logs).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2, outcome: null }))
  for (const outcome of ['Failed', 'Cancelled']) {
    view.getComponent(NSelect).vm.$emit('update:value', outcome)
    await flushPromises()
    expect(logs).toHaveBeenLastCalledWith(expect.objectContaining({ page: 1, outcome }))
  }
  const compact = view.get('.request-mobile-row')
  expect(compact.text()).toContain('fixture/model')
  expect(compact.text()).toContain('已取消')
  expect(compact.text()).toContain('37 ms')
  await compact.trigger('click')
  expect(view.getComponent(NModal).props('show')).toBe(true)
  expect(view.getComponent(NModal).text()).toContain('trace-id')
  expect(view.getComponent(NModal).getComponent(RouterLinkStub).props('to')).toEqual({ name: 'trace-request', params: { id: 'row-id' } })
})
