<script setup lang="ts">
import { onMounted, onBeforeUnmount, ref } from 'vue'
import { NAlert, NButton, NSpin } from 'naive-ui'
import { DashboardConnectionError, loadDashboard, readDashboard } from '@/services/magpieDashboard'

const props = defineProps<{ pluginKey: string; revision: string }>()
const frame = ref<HTMLIFrameElement | null>(null)
const html = ref('')
const error = ref('')
const channel = crypto.getRandomValues(new Uint32Array(4)).join('-')
let controller: AbortController
let timer: number | undefined
const reconnecting = ref(false)
let attempts = 0

function failed(reason: unknown) {
  controller.abort()
  html.value = ''
  error.value = reason instanceof Error ? reason.message : '看板加载失败'
  if (reason instanceof DashboardConnectionError && attempts < 3) {
    attempts++
    reconnecting.value = true
    timer = window.setTimeout(load, 3000)
  }
}

async function load() {
  window.clearTimeout(timer)
  reconnecting.value = false
  error.value = ''
  controller = new AbortController()
  const { signal } = controller
  try {
    const page = await loadDashboard(props.pluginKey, channel, signal, props.revision)
    if (!signal.aborted) html.value = page
  } catch (reason) { if (!signal.aborted) failed(reason) }
}

async function onRead(event: MessageEvent) {
  if (!frame.value || event.source !== frame.value.contentWindow || event.data?.channel !== channel) return
  const port = event.ports[0]
  if (!port || typeof event.data.path !== 'string') return
  const { signal } = controller
  if (signal.aborted) return port.close()
  try {
    const result = await readDashboard(props.pluginKey, event.data.path, signal, props.revision)
    if (signal.aborted) return
    port.postMessage(result, [result.body])
  } catch (reason) {
    if (signal.aborted) return
    failed(reason)
    port.postMessage({ error: error.value })
  } finally { port.close() }
}

onMounted(() => {
  window.addEventListener('message', onRead)
  void load()
})
onBeforeUnmount(() => {
  window.removeEventListener('message', onRead)
  window.clearTimeout(timer)
  controller.abort()
})
</script>

<template>
  <section class="plugin-page-card">
    <small>独立看板 · 管理员只读访问 <RouterLink to="/settings/dashboards">转发设置</RouterLink></small>
    <div v-if="error" class="plugin-page-state">
      <NAlert :type="reconnecting ? 'warning' : 'error'" :title="reconnecting ? '看板连接中断' : '无法显示看板'">
        {{ error }}
        <p v-if="reconnecting" role="status">3 秒后自动重试（{{ attempts }}/3）</p>
        <div><NButton size="small" secondary @click="attempts = 0; load()">立即重试</NButton></div>
      </NAlert>
    </div>
    <div v-else-if="!html" class="plugin-page-state"><NSpin /></div>
    <iframe v-else ref="frame" class="plugin-frame" sandbox="allow-scripts" :srcdoc="html" title="独立看板" />
  </section>
</template>

<style scoped>
small { display: flex; justify-content: space-between; padding: 10px 16px; color: var(--muted); border-bottom: 1px solid var(--border); }
</style>
