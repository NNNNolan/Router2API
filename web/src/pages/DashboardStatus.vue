<script setup lang="ts">
import { computed } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { NButton, useMessage } from 'naive-ui'
import { api, type DashboardMapping } from '@/services/api'
import { dashboardKey, healthLabel, monitorLabel } from './useDashboardMappings'

const props = defineProps<{ pluginKey: string; mapping?: DashboardMapping }>()
const client = useQueryClient()
const message = useMessage()
const revision = computed(() => props.mapping?.revision ?? '')
const check = useQuery({
  queryKey: computed(() => ['dashboard-status', props.pluginKey, revision.value, !!props.mapping?.monitoring]),
  queryFn: ({ signal }) => api.dashboardStatus(props.pluginKey, revision.value, signal),
  enabled: computed(() => !revision.value && !props.mapping?.monitoring),
  retry: false,
  gcTime: 0,
})
const observation = computed(() => props.mapping?.observation)
const health = computed(() => props.mapping?.monitoring ? observation.value?.health : check.data.value)

async function checkNow() {
  const result = await check.refetch()
  if (!props.mapping?.monitoring) return
  if (result.error) message.error(result.error.message)
  await client.invalidateQueries({ queryKey: dashboardKey })
}
</script>

<template>
  <div class="check">
    <span v-if="check.isFetching.value" role="status">检查中…</span>
    <span v-else-if="check.isError.value && !mapping?.monitoring" role="alert">{{ check.error.value?.message }}</span>
    <span v-else-if="health" role="status" :class="{ online: health.state === 'online' }">{{ healthLabel(health) }}</span>
    <span v-else-if="mapping?.monitoring" role="status">{{ monitorLabel(mapping) }}</span>
    <span v-if="observation">{{ new Date(observation.checkedAt).toLocaleString() }} · {{ observation.durationMs }} ms</span>
    <NButton size="tiny" text type="primary" :disabled="check.isFetching.value" @click="checkNow">
      {{ mapping?.monitoring ? '立即检查' : revision ? '检查连接' : '刷新端口状态' }}
    </NButton>
  </div>
</template>

<style scoped>
.check { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; color: var(--muted); font-size: 13px; }
.online { color: var(--success); }
</style>
