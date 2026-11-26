// @vitest-environment node
import { afterEach, describe, expect, it, vi } from 'vitest'
import { api } from './api'

afterEach(() => vi.unstubAllGlobals())

it('总览读取持久化指标接口并传递本地时区，保留真实的累计值与实时进行中数', async () => {
  const metrics = { totalRequests: 100, successfulRequests: 80, failedRequests: 20, averageLatencyMs: 1250,
    requestsToday: 12, requestsPerMinute: 4, activeRequests: 2,
    platforms: [{ platform: 'test', requests: 100, errors: 20, averageLatencyMs: 1250 }] }
  const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify(metrics)))
  vi.stubGlobal('fetch', fetchMock)
  expect(await api.metrics({ timezone: 'Asia/Shanghai' })).toEqual(metrics)
  expect(fetchMock.mock.calls[0]![0]).toBe('/api/admin/dashboard?timezone=Asia%2FShanghai')
})

it('定向刷新只提交指定平台，缺少逐平台结果不能报告成功', async () => {
  const platformResults = [{ platform: 'demo wifi', modelCount: 0, error: null }]
  const fetchMock = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ models: [], platformResults })))
    .mockResolvedValueOnce(new Response(JSON.stringify({ models: [] })))
  vi.stubGlobal('fetch', fetchMock)
  expect((await api.refreshModelPlaza('demo wifi')).platformResults).toEqual(platformResults)
  expect(fetchMock.mock.calls[0]![0]).toBe('/api/admin/model-plaza/refresh?platform=demo+wifi')
  expect(fetchMock.mock.calls[0]![1].method).toBe('POST')
  await expect(api.refreshModelPlaza()).rejects.toThrow('逐平台模型查询结果')
})

describe('测试窗口原始响应', () => {
  it.each([
    [200, '{ "id": 9007199254740993, "content": "**原始内容**" }\n'],
    [403, '{"error":{"type":"RegionError","message":"not available","details":{"region":"x"}}}'],
    [500, 'upstream failed\ntry later\n'],
    [502, '<html><body>Bad Gateway</body></html>'],
    [200, '"JSON 字符串"'],
    [200, 'null'],
    [204, ''],
  ])('HTTP %i 的正文不解析、不格式化', async (status, body) => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(status === 204 ? null : body, { status }))
    vi.stubGlobal('fetch', fetchMock)
    const payload = { model: 'test', stream: false }
    const result = await api.v1Request('/v1/chat/completions', payload, 'test-key')
    expect(result).toMatchObject({ status, body, audio: null })
    // 字符串正文由 Response 构造器补 text/plain；204 没有正文，也就没有 Content-Type。
    expect(result.contentType.startsWith('text/plain')).toBe(status !== 204)
    const [path, init] = fetchMock.mock.calls[0]!
    expect(path).toBe('/v1/chat/completions')
    expect(init.credentials).toBe('include')
    expect(init.headers.get('Authorization')).toBe('Bearer test-key')
    expect(init.headers.get('Content-Type')).toBe('application/json')
    expect(init.body).toBe(JSON.stringify(payload))
  })

  it('音频响应换成 Blob URL，正文留空交给试听面板', async () => {
    const audio = new Uint8Array([0x49, 0x44, 0x33, 0x04])
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(audio, { status: 200, headers: { 'content-type': 'audio/mpeg' } })))
    const result = await api.v1Request('/v1/audio/speech', { model: 'doubaotts/taozi', input: 'hi' }, 'test-key')
    expect(result.status).toBe(200)
    expect(result.body).toBe('')
    expect(result.contentType).toBe('audio/mpeg')
    expect(result.audio?.size).toBe(audio.byteLength)
    expect(result.audio?.url).toMatch(/^blob:/)
    if (result.audio) URL.revokeObjectURL(result.audio.url)
  })

  it('保留网络异常，不伪造接口响应', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))
    await expect(api.v1Request('/v1/messages', {}, 'test-key')).rejects.toThrow('Failed to fetch')
  })
})

describe('订阅周期兼容', () => {
  it.each([
    [{ refreshIntervalMinutes: 30 }, 1800],
    [{ refreshIntervalMinutes: 1, refreshIntervalSeconds: 30 }, 30],
    [{}, 3600],
  ])('优先秒字段，兼容旧分钟响应 %j', async (body, seconds) => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify([body]))))
    expect((await api.subscriptions())[0]!.refreshIntervalSeconds).toBe(seconds)
  })
})

it('插件上传发送 multipart 文件并保留 CSRF，不手动设置 multipart Content-Type', async () => {
  vi.stubGlobal('document', { cookie: 'router_admin_csrf=upload-token' })
  const fetchMock = vi.fn().mockResolvedValue(new Response('{"pluginKey":"test","state":"Active"}'))
  vi.stubGlobal('fetch', fetchMock)
  const file = new File(['zip'], 'test.zip', { type: 'application/zip' })
  await api.uploadPlugin(file)
  const [path, init] = fetchMock.mock.calls[0]!
  expect(path).toBe('/api/admin/plugins/upload')
  expect(init.body).toBeInstanceOf(FormData)
  expect(init.body.get('file').name).toBe('test.zip')
  expect(init.headers.get('X-CSRF-Token')).toBe('upload-token')
  expect(init.headers.has('Content-Type')).toBe(false)
})
