<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { NAlert, NButton, NInput, NSpin, useThemeVars } from 'naive-ui'
import { api, ApiError, type MagpieDashboard as DashboardPage, type MagpieSubscription } from '@/services/api'
import AccountsPage from './AccountsPage.vue'
import MagpieDashboard from './MagpieDashboard.vue'
import DashboardStatus from './DashboardStatus.vue'
import { dashboardAddress, magpieRequests, prepareMagpiePage } from '@/services/magpiePage'
import { dashboardKey, useDashboardMappings } from './useDashboardMappings'
import { useAppearance } from '@/composables/useAppearance'
import { pluginAppearanceScript, type PluginAppearance } from '@/services/pluginAppearance'

const route = useRoute(); const pluginKey = computed(() => String(route.params.pluginKey ?? '')); const frame = ref<HTMLIFrameElement | null>(null)
const queryClient = useQueryClient()
const { theme, colorMode } = useAppearance()
const themeVars = useThemeVars()
function syncAppearance() {
  const colors = themeVars.value
  const appearance: PluginAppearance = { theme: theme.value, colorMode: colorMode.value, colors: {
    background: colors.bodyColor, surface: colors.cardColor, text: colors.textColor2, muted: colors.textColor3, border: colors.borderColor,
  } }
  frame.value?.contentWindow?.postMessage({ type: 'router2api-appearance', appearance, width: Math.floor(frame.value.getBoundingClientRect().width) }, '*')
}
watch(frame, (element, _, cleanup) => {
  if (!element || !magpie.value || typeof ResizeObserver === 'undefined') return
  const observer = new ResizeObserver(syncAppearance)
  observer.observe(element)
  cleanup(() => observer.disconnect())
})
watch([theme, colorMode, themeVars], syncAppearance, { flush: 'post' })
type PageContent = string | MagpieSubscription | DashboardPage | ReturnType<typeof prepareMagpiePage>
function isDirect(page?: PageContent) {
  return typeof page === 'object' && 'pageOnly' in page && !!page.pageOnly
}
const query = useQuery<PageContent>({
  queryKey: computed(() => ['plugin-page', pluginKey.value]),
  queryFn: async ({ client, queryKey }) => {
    const previous = client.getQueryData<PageContent>(queryKey)
    const page = await api.pluginPage(pluginKey.value, isDirect(previous))
    if (page === undefined) {
      if (previous && isDirect(previous)) return previous
      throw new Error('插件页面内容为空')
    }
    return typeof page === 'string' || 'kind' in page ? page : prepareMagpiePage(page)
  },
  refetchInterval: current => {
    const page = current.state.data
    return isDirect(page) || (typeof page === 'object' && 'kind' in page && page.kind === 'magpie-dashboard') ? 3000 : false
  },
  refetchIntervalInBackground: true,
  enabled: computed(() => Boolean(pluginKey.value)),
  gcTime: 0,
  refetchOnWindowFocus: false,
  retry: false,
})
const hostPage = computed(() => {
  const page = query.data.value
  return page && typeof page !== 'string' && 'kind' in page ? page : null
})
const showDashboard = computed(() => {
  const page = query.data.value
  return !!page && typeof page === 'object' && 'hasDashboard' in page && !!page.hasDashboard
})
const dashboards = useDashboardMappings(computed(() => showDashboard.value))
const mapping = computed(() => dashboards.data.value?.find(row => row.pluginKey === pluginKey.value))
const addressDraft = ref('')
const addressError = ref('')
const editingAddress = ref(false)
const savingDashboard = ref(false)
const defaultDashboardUrl = computed(() => {
  // srcdoc 中的 location.hostname 为空，由宿主按 Tasks 的规则提供默认地址。
  const page = query.data.value
  if (!showDashboard.value || typeof page !== 'object' || !('defaultPort' in page) || !page.defaultPort) return ''
  const host = window.location.hostname
  const local = !host || host === 'localhost' || host.endsWith('.localhost') || host === '0.0.0.0' || host === '[::]'
  return 'http://' + (local ? '127.0.0.1' : host) + ':' + page.defaultPort + '/'
})
const savedDashboardUrl = computed(() => mapping.value?.address ?? '')
const dashboardUrl = computed(() => savedDashboardUrl.value || defaultDashboardUrl.value)
watch([showDashboard, dashboardUrl], ([visible, url]) => {
  if (!visible) {
    editingAddress.value = false
    addressDraft.value = ''
    return
  }
  if (!url) {
    if (!editingAddress.value) {
      editingAddress.value = true
      addressDraft.value = ''
    }
    return
  }
  if (!editingAddress.value || !addressDraft.value) {
    editingAddress.value = false
    addressDraft.value = url
  }
}, { immediate: true })

function editDashboard() {
  addressDraft.value = dashboardUrl.value
  editingAddress.value = true
  addressError.value = ''
}

function cancelDashboard() {
  editingAddress.value = false
  addressDraft.value = dashboardUrl.value
  addressError.value = ''
}

async function saveDashboard() {
  if (savingDashboard.value) return
  let url = ''
  try { url = dashboardAddress(addressDraft.value) }
  catch (e) {
    addressError.value = e instanceof Error ? e.message : '保存看板地址失败'
    return
  }
  const current = mapping.value
  if (!url && !current?.revision && !current?.monitoring) {
    editingAddress.value = false
    addressDraft.value = ''
    addressError.value = ''
    return
  }
  savingDashboard.value = true
  addressError.value = ''
  try {
    const rows = await api.saveDashboardMapping(pluginKey.value, { address: url }, current?.revision ?? '')
    queryClient.setQueryData(dashboardKey, rows)
    editingAddress.value = false
    addressDraft.value = url
  } catch (e) {
    addressError.value = e instanceof Error ? e.message : '保存看板地址失败'
    if (e instanceof ApiError && e.status === 409) void dashboards.refetch()
  } finally {
    savingDashboard.value = false
  }
}

const magpie = computed(() => {
  const page = query.data.value
  if (!page || typeof page === 'string' || 'kind' in page) return null
  if ('externalTitle' in page && page.externalTitle) return null
  return { channel: page.channel, usage: page.permissions.some(permission => permission.startsWith('usage:')), request: magpieRequests(pluginKey.value, page, dashboardUrl.value) }
})
const externalTitle = computed(() => {
  const page = query.data.value
  return page && typeof page !== 'string' && 'externalTitle' in page ? page.externalTitle : null
})
const srcdoc = computed(() => {
  const bridge = `<script>(function(){let n=0;const pending=new Map();window.addEventListener('message',e=>{if(e.data&&e.data.type==='router2api-response'){const p=pending.get(e.data.id);if(!p)return;pending.delete(e.data.id);e.data.ok?p.resolve(e.data.body):p.reject(new Error(e.data.error||'请求失败'))}});function call(type,payload){return new Promise(function(resolve,reject){const id=String(++n);pending.set(id,{resolve,reject});parent.postMessage(Object.assign({type:type,id:id},payload),'*')})}window.Router2API={request:function(method,route,body){return call('router2api-request',{method:method,route:route,body:body})},runTask:function(task){return call('router2api-task',{task:task})}}})();<\/script>`
  const html = query.data.value
  if (!html) return ''
  if (typeof html !== 'string') return 'srcdoc' in html ? html.srcdoc : ''
  const viewport = /<meta\s+[^>]*name=["']viewport["']/i.test(html)
    ? ''
    : '<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">'
  if (/<head\b[^>]*>/i.test(html))
    return html.replace(/<head\b[^>]*>/i, match => `${match}${viewport}${bridge}${pluginAppearanceScript}`)

  if (/<html\b[^>]*>/i.test(html))
    return html.replace(/<html\b[^>]*>/i, match => `${match}<head>${viewport}${bridge}${pluginAppearanceScript}</head>`)

  return `<!doctype html><html><head>${viewport}${bridge}${pluginAppearanceScript}</head><body>${html}</body></html>`
})
async function onMessage(event: MessageEvent) {
  if (!frame.value || event.source !== frame.value.contentWindow || !query.data.value) return
  if (event.data?.type === 'router2api-appearance-ready') return syncAppearance()
  if (magpie.value) {
    const port = event.ports[0]
    if (!port || event.data?.type !== 'magpie-request' || event.data.channel !== magpie.value.channel) return
    const opening = event.data.action === 'open'
    if (opening) addressError.value = ''
    try {
      const body = await magpie.value.request(event.data)
      port.postMessage({ body })
    } catch (error) {
      const message = error instanceof Error ? error.message : '页面请求失败'
      if (opening) addressError.value = message
      port.postMessage({ error: message })
    } finally { port.close() }
    return
  }
  if (event.data?.type === 'router2api-task') return runTask(event)
  if (event.data?.type !== 'router2api-request') return
  const route = String(event.data.route ?? '').replace(/^\/+/, '')
  if (!route || route.includes('..') || route.startsWith('api/admin') || route.includes('://')) return respond(event, event.data.id, false, null, '不允许访问该地址')
  const method = String(event.data.method ?? 'GET').toUpperCase()
  if (!['GET', 'POST', 'PUT', 'PATCH', 'DELETE'].includes(method)) return respond(event, event.data.id, false, null, '不允许的请求方法')
  try {
    const headers = new Headers()
    if (event.data.body !== undefined && event.data.body !== null) headers.set('Content-Type', 'application/json')
    const csrf = document.cookie.split('; ').find(item => item.startsWith('router_admin_csrf='))?.split('=').slice(1).join('=')
    if (csrf && method !== 'GET') headers.set('X-CSRF-Token', decodeURIComponent(csrf))
    const body = await fetch(`/api/plugins/${encodeURIComponent(pluginKey.value)}/${route}`, {
      method,
      credentials: 'include',
      headers,
      body: event.data.body === undefined || event.data.body === null ? undefined : JSON.stringify(event.data.body)
    })
    const text = await body.text(); let payload: unknown = text
    try { payload = text ? JSON.parse(text) : null } catch { /* 响应为 HTML 或纯文本。 */ }
    if (!body.ok) throw new Error((payload as { error?: string } | null)?.error || `请求失败（${body.status}）`)
    respond(event, event.data.id, true, payload)
  } catch (error) { respond(event, event.data.id, false, null, error instanceof Error ? error.message : '请求失败') }
}
async function runTask(event: MessageEvent) {
  const task = String(event.data.task ?? '')
  if (!task || task.includes('..') || task.includes('/') || task.includes('\\')) return respond(event, event.data.id, false, null, '不允许的任务名称')
  try {
    const csrf = document.cookie.split('; ').find(item => item.startsWith('router_admin_csrf='))?.split('=').slice(1).join('=')
    const headers = new Headers()
    if (csrf) headers.set('X-CSRF-Token', decodeURIComponent(csrf))
    const body = await fetch(`/api/admin/plugins/${encodeURIComponent(pluginKey.value)}/tasks/${encodeURIComponent(task)}/run`, { method: 'POST', credentials: 'include', headers })
    const text = await body.text(); let payload: unknown = text
    try { payload = text ? JSON.parse(text) : null } catch { /* 响应为空或为 HTML。 */ }
    if (!body.ok) throw new Error((payload as { error?: string } | null)?.error || `任务执行失败（${body.status}）`)
    respond(event, event.data.id, true, payload)
  } catch (error) { respond(event, event.data.id, false, null, error instanceof Error ? error.message : '任务执行失败') }
}
function respond(event: MessageEvent, id: string, ok: boolean, body: unknown, error?: string) { (event.source as WindowProxy | null)?.postMessage({ type: 'router2api-response', id, ok, body, error }, '*') }
onMounted(() => window.addEventListener('message', onMessage)); onBeforeUnmount(() => window.removeEventListener('message', onMessage))
</script>
<template>
  <AccountsPage v-if="hostPage?.kind === 'magpie-subscription'" :key="pluginKey" :plugin-key="pluginKey" :subscription="hostPage" />
  <MagpieDashboard v-else-if="hostPage?.kind === 'magpie-dashboard' && !query.isError.value" :key="pluginKey + hostPage.revision"
    :plugin-key="pluginKey" :revision="hostPage.revision" />
  <section v-else class="plugin-page-card">
    <div v-if="showDashboard" class="dashboard-bar" :class="{ 'external-dashboard': externalTitle }">
      <strong>{{ externalTitle || '看板' }}</strong>
      <span v-if="externalTitle">{{ dashboardUrl ? '独立看板已就绪，可通过 Router2API 在当前页面打开。' : '此插件的数据由独立服务提供。请填写已运行的看板地址后查看。' }}</span>
      <span v-else>独立看板由插件后台提供，可在当前页面查看。</span>
      <form v-if="editingAddress" @submit.prevent="saveDashboard">
        <NInput v-model:value="addressDraft" clearable placeholder="输入已运行的看板地址，如 https://dashboard.example.com" :input-props="{ 'aria-label': '独立看板地址' }" :disabled="savingDashboard" />
        <NButton type="primary" attr-type="submit" :loading="savingDashboard" :disabled="!addressDraft.trim() && !savedDashboardUrl">
          {{ savedDashboardUrl && !addressDraft.trim() ? (defaultDashboardUrl ? '恢复默认' : '清除地址') : '保存地址' }}
        </NButton>
        <NButton quaternary :disabled="savingDashboard" @click="cancelDashboard">取消</NButton>
      </form>
      <template v-else>
        <RouterLink v-if="dashboardUrl && !mapping?.invalid" class="dashboard-proxy-link" :to="{ name: 'dashboard-proxy', params: { pluginKey } }">通过 Router2API 查看看板</RouterLink>
        <a v-if="dashboardUrl" class="dashboard-link" :href="dashboardUrl" target="_blank" rel="noopener noreferrer">打开看板 ↗ {{ dashboardUrl }}</a>
        <NButton size="small" secondary @click="editDashboard">{{ dashboardUrl ? '修改地址' : '配置地址' }}</NButton>
      </template>
      <DashboardStatus v-if="defaultDashboardUrl && !savedDashboardUrl && !editingAddress" :plugin-key="pluginKey" />
      <small v-if="addressError" role="alert">{{ addressError }}</small>
      <small v-else-if="!externalTitle">看板地址保存在服务端。 <RouterLink to="/settings/dashboards">看板转发</RouterLink></small>
      <small v-else-if="editingAddress">地址保存在服务端看板配置中，服务由外部管理。</small>
    </div>
    <small v-if="magpie?.usage" class="usage-note">用量来自 Router2API，宿主未统计费用，页面中的金额仅为占位。</small>
    <div v-if="!externalTitle" class="plugin-page-content">
      <div v-if="query.isPending.value" class="plugin-page-state"><NSpin /></div>
      <div v-else-if="query.isError.value" class="plugin-page-state plugin-page-error"><NAlert type="error" title="插件页面加载失败">{{ query.error.value?.message }}</NAlert></div>
      <iframe v-else :key="magpie ? magpie.channel : pluginKey" ref="frame" class="plugin-frame"
        :sandbox="magpie ? 'allow-scripts' : 'allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads'"
        :srcdoc="srcdoc" :title="pluginKey + ' 插件页面'" @load="syncAppearance" />
    </div>
  </section>
</template>

<style scoped>
.dashboard-bar, .dashboard-bar form { display: flex; align-items: center; gap: 10px; }
.dashboard-bar { flex-wrap: wrap; padding: 12px 16px; border-bottom: 1px solid var(--border); }
.dashboard-bar form { flex: 1 1 320px; min-width: 0; }
.dashboard-bar a { overflow-wrap: anywhere; }
.dashboard-bar small { width: 100%; color: var(--muted); }
.dashboard-bar [role=alert] { color: var(--error-color, #c24140); }
.external-dashboard { margin: 32px auto; width: min(600px, 100%); border: 1px solid var(--border); border-radius: 16px; padding: 24px; background: var(--surface); gap: 16px; }
.external-dashboard strong { width: 100%; font-size: 20px; }
.external-dashboard span { width: 100%; color: var(--text-secondary); }
.external-dashboard form { flex-wrap: wrap; }
.external-dashboard form :deep(.n-input) { flex: 1 1 230px; }
.usage-note { padding: 8px 16px; color: var(--muted); }
</style>
