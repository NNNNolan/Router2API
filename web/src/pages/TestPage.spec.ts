import { flushPromises, shallowMount, type VueWrapper } from '@vue/test-utils'
import { NSelect } from 'naive-ui'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { api } from '@/services/api'
import TestPage from './TestPage.vue'

vi.mock('naive-ui', async importOriginal => ({
  ...await importOriginal<typeof import('naive-ui')>(),
  useMessage: () => ({ success: vi.fn() }),
}))

let wrapper: VueWrapper | undefined
// jsdom 未实现 Object URL；音频面板卸载时会回收 Blob URL，这里补一个可断言的实现。
const revokeObjectURL = vi.fn()
Object.defineProperty(URL, 'revokeObjectURL', { value: revokeObjectURL, configurable: true, writable: true })
afterEach(() => {
  wrapper?.unmount()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  revokeObjectURL.mockClear()
})

function render(requestedModel?: string) {
  wrapper = shallowMount(TestPage, {
    props: { requestedModel },
    global: {
      renderStubDefaultSlot: true,
      stubs: { Button: {
        props: ['disabled'], emits: ['click'],
        template: '<button :disabled="disabled" @click="$emit(\'click\')"><slot /></button>',
      } },
    },
  })
  return wrapper
}

describe('测试窗口', () => {
  it.each([
    [200, '{ "choices": [{"message": {"content": "**不要渲染 Markdown**"}}], "id": 9007199254740993 }\n',
      '{\n  "choices": [\n    {\n      "message": {\n        "content": "**不要渲染 Markdown**"\n      }\n    }\n  ],\n  "id": 9007199254740993\n}'],
    [403, String.raw`{"error":{"type":"RegionError","message":"\u5730\u533a\u9519\u8bef"}}`,
      '{\n  "error": {\n    "type": "RegionError",\n    "message": "地区错误"\n  }\n}'],
    [502, '<script>alert("不执行 HTML")</script>\nBad Gateway', '<script>alert("不执行 HTML")</script>\nBad Gateway'],
    [200, '{"text":"<script>alert(1)</script>"}', '{\n  "text": "<script>alert(1)</script>"\n}'],
    [204, '', ''],
  ])('完整显示 HTTP %i 正文，仅美化 JSON', async (status, body, expected) => {
    vi.spyOn(api, 'models').mockResolvedValue({ data: [{ id: 'test', displayName: 'test' }] })
    vi.spyOn(api, 'rawApiKey').mockResolvedValue({ key: 'test-key' })
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(status === 204 ? null : body, { status })))
    wrapper = render()
    await flushPromises()
    await wrapper.get('button').trigger('click')
    await flushPromises()

    expect(wrapper.get('.response-text').element.textContent).toBe(expected)
    expect(wrapper.get('.response-toolbar').text()).toContain(`HTTP ${status}`)
    expect(wrapper.find('.response-markdown').exists()).toBe(false)
    expect(wrapper.find('script').exists()).toBe(false)
    expect(wrapper.text()).not.toContain('[object Object]')
  })

  it('音频响应显示播放器与下载链接，不再渲染正文', async () => {
    vi.spyOn(api, 'models').mockResolvedValue({ data: [{ id: 'doubaotts/taozi', displayName: 'taozi' }] })
    vi.spyOn(api, 'rawApiKey').mockResolvedValue({ key: 'test-key' })
    vi.spyOn(api, 'v1Request').mockResolvedValue({
      status: 200,
      body: '',
      contentType: 'audio/mpeg',
      audio: { url: 'blob:speech', size: 2048 },
    })
    wrapper = render()
    await flushPromises()
    await wrapper.get('button').trigger('click')
    await flushPromises()

    expect(wrapper.get('audio').attributes('src')).toBe('blob:speech')
    expect(wrapper.get('audio').attributes('controls')).toBeDefined()
    expect(wrapper.get('.download-link').attributes()).toMatchObject({ href: 'blob:speech', download: 'speech.mp3' })
    expect(wrapper.get('.audio-meta').text()).toContain('2.0 KB')
    expect(wrapper.find('.response-text').exists()).toBe(false)

    wrapper.unmount()
    expect(revokeObjectURL).toHaveBeenCalledWith('blob:speech')
    wrapper = undefined
  })

  it('精确预选链接中的模型，只有点击发送时才调用模型', async () => {
    const target = 'proxy/model/b'
    vi.spyOn(api, 'models').mockResolvedValue({ data: [{ id: 'first', displayName: 'first' }, { id: target, displayName: 'B' }] })
    const key = vi.spyOn(api, 'rawApiKey').mockResolvedValue({ key: 'test-key' })
    const send = vi.spyOn(api, 'v1Request').mockResolvedValue({ status: 200, body: '{}', contentType: 'application/json', audio: null })
    const page = render(target)
    await flushPromises()
    expect(page.findAllComponents(NSelect)[1]!.props('value')).toBe(target)
    expect(key).not.toHaveBeenCalled()
    expect(send).not.toHaveBeenCalled()
    await page.get('button').trigger('click')
    await flushPromises()
    expect(send).toHaveBeenCalledWith('/v1/chat/completions', expect.objectContaining({ model: target }), 'test-key')
  })

  it('按模型声明预选端点，从 Messages 模型切回 Chat 时更新请求体', async () => {
    const native = 'workbuddy/native'
    const chat = 'workbuddy-ai/claude'
    vi.spyOn(api, 'models').mockResolvedValue({ data: [
      { id: chat, displayName: 'Chat', preferredEndpoint: '/v1/chat/completions' },
      { id: native, displayName: 'Native', preferredEndpoint: '/v1/messages' },
    ] })
    vi.spyOn(api, 'rawApiKey').mockResolvedValue({ key: 'test-key' })
    const send = vi.spyOn(api, 'v1Request').mockResolvedValue({ status: 200, body: '{}', contentType: 'application/json', audio: null })
    const page = render(native)
    await flushPromises()
    await page.get('button').trigger('click')
    await flushPromises()
    expect(send).toHaveBeenLastCalledWith('/v1/messages', expect.objectContaining({ model: native, max_tokens: 1024, stream: false }), 'test-key')
    page.findAllComponents(NSelect)[1]!.vm.$emit('update:value', chat)
    await flushPromises()
    await page.get('button').trigger('click')
    await flushPromises()
    expect(send).toHaveBeenLastCalledWith('/v1/chat/completions', expect.objectContaining({ model: chat, stream: false }), 'test-key')
    expect(send.mock.calls[1]![1]).not.toHaveProperty('max_tokens')
  })

  it('隐藏或下线的模型不改选首项，能手动改测映射名', async () => {
    vi.spyOn(api, 'models').mockResolvedValue({ data: [{ id: 'some-alias', displayName: 'Alias' }] })
    vi.spyOn(api, 'rawApiKey').mockResolvedValue({ key: 'test-key' })
    const send = vi.spyOn(api, 'v1Request').mockResolvedValue({ status: 200, body: '{}', contentType: 'application/json', audio: null })
    const page = render('hidden/original')
    await flushPromises()
    const select = page.findAllComponents(NSelect)[1]!
    const sendButton = page.findAll('button').find(button => button.text() === '发送测试请求')!
    expect(select.props('value')).toBe('')
    expect(page.text()).toContain('hidden/original')
    expect(page.text()).toContain('未自动替换')
    expect(sendButton.element.disabled).toBe(true)
    expect(send).not.toHaveBeenCalled()
    select.vm.$emit('update:value', 'some-alias')
    await flushPromises()
    await sendButton.trigger('click')
    await flushPromises()
    expect(send).toHaveBeenCalledWith('/v1/chat/completions', expect.objectContaining({ model: 'some-alias' }), 'test-key')
  })
})
