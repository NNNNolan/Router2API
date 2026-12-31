import { init, parse } from 'es-module-lexer'

// 站内相对路径在这个虚拟根目录下解析。实际目标仅由宿主配置决定。
const root = 'https://panel.invalid/'

export class DashboardConnectionError extends Error {}

function resourceUrl(value: string, base = root) {
  const url = new URL(value, base)
  if (url.origin !== new URL(root).origin || url.protocol !== 'https:' || url.username || url.password)
    throw new Error('只允许读取看板自身的资源')
  return url
}

export async function readDashboard(key: string, path: string, signal: AbortSignal, revision: string) {
  const url = resourceUrl(path)
  const endpoint = '/api/admin/plugins/' + encodeURIComponent(key) + '/dashboard'
  const response = await fetch(endpoint + url.pathname + url.search, {
    signal, redirect: 'error', cache: 'no-store', headers: { 'X-Panel-Revision': revision },
  })
  const type = response.headers.get('X-Panel-Media-Type')
  if (!type) {
    if (response.status === 401 || response.status === 403) throw new Error('请重新登录管理员账号')
    if (response.status === 404) throw new Error('插件已停用或看板转发已取消')
    const error = response.headers.get('content-type')?.includes('application/json') ? await response.json() : null
    if (error?.retryable) throw new DashboardConnectionError(error.error)
    throw new Error(error?.error || '读取看板失败（' + response.status + '）')
  }
  return { status: response.status, type, body: await response.arrayBuffer() }
}

// 沙箱没有管理站点的 Cookie。仅把 GET 请求交给父页，不传递请求头和身份信息。
function installReadBridge(channel: string) {
  window.fetch = async (input, options) => {
    const request = input instanceof Request ? input : null
    if ((options?.method ?? request?.method ?? 'GET').toUpperCase() !== 'GET')
      throw new Error('此看板仅支持只读访问')
    const path = request?.url ?? String(input)
    return new Promise<Response>((resolve, reject) => {
      const { port1, port2 } = new MessageChannel()
      port1.onmessage = ({ data }) => {
        port1.close()
        if (data.error) return reject(new Error(data.error))
        const body = data.body.byteLength ? data.body : null
        resolve(new Response(body, { status: data.status, headers: { 'Content-Type': data.type } }))
      }
      parent.postMessage({ channel, path }, '*', [port2])
    })
  }
}

export async function loadDashboard(key: string, channel: string, signal: AbortSignal, revision: string) {
  let budget = 16 * 1024 * 1024
  let count = 0
  const decoder = new TextDecoder()
  async function asset(url: URL) {
    if (++count > 96) throw new Error('看板引用的资源过多')
    const result = await readDashboard(key, url.href, signal, revision)
    if (result.status !== 200) throw new Error('看板资源加载失败（' + result.status + '）' + url.pathname)
    budget -= result.body.byteLength
    if (budget < 0) throw new Error('看板资源超过 16 MiB')
    return result
  }

  const index = await asset(new URL(root))
  if (index.type !== 'text/html') throw new Error('看板入口需要返回 HTML 页面')
  const doc = document.implementation.createHTMLDocument()
  doc.documentElement.innerHTML = decoder.decode(index.body)
  doc.querySelectorAll('base,meta[http-equiv],iframe,object,embed,link:not([rel="stylesheet"]),script[type="importmap"]').forEach(el => el.remove())

  // 用 import map 连接从同一服务获取的模块，避免 data: 脚本无法解析相对 import。
  const modules = new Map<string, string>()
  async function moduleSource(source: string, base: string) {
    await init
    const [imports] = parse(source)
    for (const spec of [...imports].reverse()) {
      if (!spec.n) continue
      const url = resourceUrl(spec.n, base)
      if (!modules.has(url.href)) {
        modules.set(url.href, '')
        const file = await asset(url)
        const linked = await moduleSource(decoder.decode(file.body), url.href)
        modules.set(url.href, 'data:text/javascript;charset=utf-8,' + encodeURIComponent(linked))
      }
      const name = spec.d === -1 ? url.href : JSON.stringify(url.href)
      source = source.slice(0, spec.s) + name + source.slice(spec.e)
    }
    return source
  }

  for (const element of doc.querySelectorAll('script[src],script[type="module"],link[href],img[src]')) {
    const attr = element.localName === 'link' ? 'href' : 'src'
    const value = element.getAttribute(attr)
    if (value?.startsWith('data:')) continue
    const url = resourceUrl(value || '/')
    const file = value ? await asset(url) : null
    if (element.localName === 'img') {
      if (!file?.type.startsWith('image/')) throw new Error('看板图片类型无效')
      const bytes = new Uint8Array(file.body)
      let binary = ''
      for (let i = 0; i < bytes.length; i += 8192) binary += String.fromCharCode(...bytes.subarray(i, i + 8192))
      element.setAttribute(attr, 'data:' + file.type + ';base64,' + btoa(binary))
      continue
    }
    const type = attr === 'href' ? 'text/css' : 'text/javascript'
    let source = file ? decoder.decode(file.body) : element.textContent ?? ''
    if (element.getAttribute('type') === 'module') source = await moduleSource(source, url.href)
    element.textContent = ''
    element.setAttribute(attr, 'data:' + type + ';charset=utf-8,' + encodeURIComponent(source))
  }
  const csp = doc.createElement('meta')
  csp.httpEquiv = 'Content-Security-Policy'
  csp.content = "default-src 'none'; script-src data: 'unsafe-inline'; style-src data: 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'"
  const map = doc.createElement('script')
  map.type = 'importmap'
  map.textContent = JSON.stringify({ imports: Object.fromEntries(modules) }).replaceAll('<', '\\u003c')
  const bridge = doc.createElement('script')
  bridge.textContent = '(' + installReadBridge.toString() + ')(' + JSON.stringify(channel) + ')'
  doc.head.prepend(csp, map, bridge)
  return '<!doctype html>' + doc.documentElement.outerHTML
}
