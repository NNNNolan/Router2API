<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { NAlert, NButton, NSpin } from 'naive-ui'
import { api } from '@/services/api'

const props = defineProps<{ pluginKey: string }>()
const url = ref('')
const title = ref('')
const error = ref('')
const loading = ref(false)
let generation = 0

async function load() {
  const current = ++generation
  loading.value = true
  error.value = ''
  url.value = ''
  try {
    const proxy = await api.dashboardProxy(props.pluginKey)
    if (current !== generation) return
    title.value = proxy.title
    url.value = proxy.url
  } catch (reason) {
    if (current !== generation) return
    error.value = reason instanceof Error ? reason.message : '看板加载失败'
  } finally {
    if (current === generation) loading.value = false
  }
}

onMounted(load)
</script>

<template>
  <section class="plugin-page-card dashboard-proxy-page">
    <div class="dashboard-proxy-bar">
      <div class="dashboard-proxy-title">
        <strong>{{ title || pluginKey }}</strong>
        <small>通过 Router2API 访问内部看板，浏览器无需直连看板端口。</small>
      </div>
      <div class="dashboard-proxy-actions">
        <NButton size="small" secondary :loading="loading" @click="load">刷新看板</NButton>
        <RouterLink :to="{ name: 'dashboard-settings' }">看板转发</RouterLink>
        <RouterLink :to="{ name: 'plugin-page', params: { pluginKey } }">插件入口</RouterLink>
      </div>
    </div>
    <div v-if="error" class="plugin-page-state">
      <NAlert type="error" title="无法打开看板">
        {{ error }}
        <div><NButton size="small" secondary @click="load">重试</NButton></div>
      </NAlert>
    </div>
    <div v-else-if="!url" class="plugin-page-state"><NSpin /></div>
    <div v-else class="plugin-page-content">
      <iframe :key="url" :src="url" class="plugin-frame"
        sandbox="allow-scripts allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads allow-modals"
        :title="(title || pluginKey) + ' 看板'" />
    </div>
  </section>
</template>

<style scoped>
.dashboard-proxy-bar { display: flex; align-items: center; justify-content: space-between; gap: 12px; flex-wrap: wrap; padding: 12px 16px; border-bottom: 1px solid var(--border); }
.dashboard-proxy-title { display: grid; gap: 3px; min-width: 0; }
.dashboard-proxy-title strong { font-size: 15px; }
.dashboard-proxy-title small { color: var(--muted); font-size: 12px; }
.dashboard-proxy-actions { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
.dashboard-proxy-actions a { color: var(--accent-text); font-size: 13px; }
</style>
