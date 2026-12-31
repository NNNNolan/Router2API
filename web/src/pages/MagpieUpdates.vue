<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { NAlert, NButton, NCard, NCheckbox, NEmpty, NIcon, NSpin, NTag, useMessage } from 'naive-ui'
import { RefreshOutline } from '@vicons/ionicons5'
import { api, type MagpieListing, type MagpieSource, type MagpieSources, type PluginDescriptor } from '@/services/api'
import { useMagpieCatalog } from './useMagpieCatalog'

const props = defineProps<{ plugins: PluginDescriptor[]; catalog: MagpieSources }>()
const emit = defineEmits<{ installed: [] }>()
const message = useMessage()
const { feeds, queries, entries, loading, refresh } = useMagpieCatalog(() => props.catalog, () => props.plugins)

interface MagpieUpdate {
  plugin: PluginDescriptor
  item: MagpieListing
  source: MagpieSource
  origin: { source: string; name: string; spec: string }
}

const updates = computed(() => {
  const list: MagpieUpdate[] = []
  for (const entry of entries.value) {
    const plugin = entry.plugin
    if (!plugin || !entry.sameSource || !entry.item.version || plugin.version === entry.item.version) continue
    const origin = props.catalog.installations[plugin.pluginKey]
    if (origin) list.push({ plugin, item: entry.item, source: entry.source, origin })
  }
  return list.sort((a, b) => a.item.name.localeCompare(b.item.name, 'zh-CN'))
})
const selected = ref<string[]>([])
const updating = ref(false)
const updatingKey = ref<string | null>(null)
watch(updates, list => {
  const keys = new Set(list.map(entry => entry.plugin.pluginKey))
  selected.value = selected.value.filter(key => keys.has(key))
})

function setSelected(key: string, checked: boolean) {
  selected.value = checked ? [...selected.value, key] : selected.value.filter(item => item !== key)
}
function stateLabel(plugin: PluginDescriptor) {
  if (plugin.state === 'Active') return plugin.runtime === 'magpie-page' ? '页面已加载' : '运行中'
  if (plugin.state === 'Disabled') return '已禁用'
  return plugin.state === 'Draining' ? '正在停止' : '加载失败'
}
async function installUpdate(entry: MagpieUpdate) {
  let item = entry.item
  if (!item.revision) {
    item = await api.resolveMagpie({ source: entry.source.id, spec: entry.origin.spec, version: entry.item.version })
  }
  if (item.unsupported) throw new Error(item.unsupported)
  return await api.installMagpie({
    source: entry.source.id,
    spec: entry.origin.spec,
    version: item.version,
    revision: item.revision,
    replace: true,
  })
}
async function updateEntries(list: MagpieUpdate[]) {
  if (!list.length || updating.value) return
  updating.value = true
  const succeeded: string[] = []
  let failure = ''
  try {
    for (const entry of list) {
      updatingKey.value = entry.plugin.pluginKey
      try {
        const plugin = await installUpdate(entry)
        succeeded.push(entry.plugin.pluginKey)
        message.success(`${entry.item.name} 已更新到 v${plugin.version}`)
      } catch (error) {
        failure = error instanceof Error ? error.message : '更新 Magpie 插件失败'
        break
      }
    }
  } finally {
    updatingKey.value = null
    updating.value = false
    if (succeeded.length) {
      selected.value = selected.value.filter(key => !succeeded.includes(key))
      emit('installed')
      refresh()
    }
  }
  if (failure) message.error(failure)
}
function updateOne(entry: MagpieUpdate) {
  return updateEntries([entry])
}
function updateSelected() {
  return updateEntries(updates.value.filter(entry => selected.value.includes(entry.plugin.pluginKey)))
}
</script>

<template>
  <section aria-label="Magpie 插件更新">
    <div class="plugin-update-toolbar">
      <span>已安装的 Magpie 插件如有新版本，会单独列在这里。</span>
      <div>
        <NButton secondary :loading="loading" @click="refresh">
          <template #icon><NIcon :component="RefreshOutline" /></template>
          检查更新
        </NButton>
        <NButton type="primary" :disabled="!selected.length || updating" :loading="updating" @click="updateSelected">
          更新所选 {{ selected.length }} 个
        </NButton>
      </div>
    </div>
    <template v-for="(query, i) in queries" :key="feeds[i]?.id">
      <NAlert v-if="query.isError" type="warning" class="source-error">{{ feeds[i]?.name }} · {{ query.error?.message }} <NButton text @click="query.refetch()">重试</NButton></NAlert>
    </template>
    <NSpin v-if="loading && !updates.length" class="center-spin" />
    <NEmpty v-else-if="!updates.length" description="已安装的 Magpie 插件暂无更新" class="plugin-manager-empty" />
    <div v-else class="plugin-card-grid">
      <NCard v-for="entry in updates" :key="entry.plugin.pluginKey" class="plugin-card plugin-update-card" :bordered="false">
        <div class="plugin-card-head">
          <NCheckbox :checked="selected.includes(entry.plugin.pluginKey)" :disabled="updating" @update:checked="checked => setSelected(entry.plugin.pluginKey, checked)">选择更新</NCheckbox>
          <NTag :type="entry.plugin.state === 'Active' ? 'success' : 'default'" round>{{ stateLabel(entry.plugin) }}</NTag>
        </div>
        <h3>{{ entry.item.name }}</h3>
        <p class="plugin-card-description">{{ entry.item.description || entry.plugin.description || '暂无描述' }}</p>
        <div class="plugin-card-meta"><span>{{ entry.plugin.pluginKey }}</span><span>v{{ entry.plugin.version }} → v{{ entry.item.version }}</span></div>
        <div class="plugin-card-source">{{ entry.origin.name }} · {{ entry.origin.spec }}</div>
        <div class="plugin-card-footer">
          <span class="plugin-card-muted">{{ entry.source.name }}</span>
          <NButton size="small" type="primary" :disabled="updating" :loading="updatingKey === entry.plugin.pluginKey" @click="updateOne(entry)">更新</NButton>
        </div>
      </NCard>
    </div>
  </section>
</template>

<style scoped>
.source-error { margin-bottom: 12px; }
</style>
