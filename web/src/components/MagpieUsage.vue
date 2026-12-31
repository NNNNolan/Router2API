<script setup lang="ts">
import { computed } from 'vue'
import { useQuery } from '@tanstack/vue-query'
import { NButton, NIcon } from 'naive-ui'
import { RefreshOutline } from '@vicons/ionicons5'
import { api, type Account } from '@/services/api'
import {
  magpieAccountUsable, magpieTotalWindow, magpieUsageKey, magpieUsageLabel,
  magpieUsagePercent, magpieUsageResetText, magpieUsageText,
} from '@/services/magpieUsage'

const props = defineProps<{ account: Account; compact?: boolean }>()

const usable = computed(() => magpieAccountUsable(props.account))

const query = useQuery({
  queryKey: computed(() => magpieUsageKey(props.account)),
  queryFn: ({ signal }) => api.magpieUsage(
    props.account.pluginKey,
    props.account.platform,
    props.account.id,
    signal,
  ),
  enabled: usable,
  staleTime: 60_000,
  retry: false,
})

const usage = computed(() => query.data.value)
const windows = computed(() => usage.value?.windows ?? [])
const total = computed(() => magpieTotalWindow(windows.value))
const errorText = computed(() => {
  const pluginError = usage.value?.error?.trim()
  if (pluginError) return pluginError
  const requestError = query.error.value
  return requestError instanceof Error ? requestError.message : requestError ? '积分读取失败' : ''
})

const resetText = magpieUsageResetText
const resetTitle = (value: string) => {
  const timestamp = Date.parse(value)
  return Number.isFinite(timestamp) ? new Date(timestamp).toLocaleString('zh-CN', { hour12: false }) : ''
}
</script>

<template>
  <span v-if="compact && !usable" class="magpie-usage-compact is-muted">需要重新授权</span>
  <span v-else-if="compact && query.isPending.value" class="magpie-usage-compact is-muted">积分读取中…</span>
  <span v-else-if="compact && errorText" class="magpie-usage-compact is-error" :title="errorText">积分不可用</span>
  <span v-else-if="compact && total" class="magpie-usage-compact" :title="usage?.plan">
    <span v-if="usage?.plan" class="magpie-usage-plan">{{ usage.plan }}</span>
    <span>{{ magpieUsageLabel(total.name) }} {{ magpieUsageText(total) }}</span>
  </span>
  <div v-else-if="!usable" class="magpie-usage-panel is-muted">请先完成账号授权后查看积分。</div>
  <div v-else class="magpie-usage-panel">
    <div class="magpie-usage-head">
      <div class="magpie-usage-title">
        <strong>账户积分</strong>
        <span v-if="usage?.plan" class="magpie-usage-plan">{{ usage.plan }}</span>
        <span v-if="usage?.balance" class="magpie-usage-muted">{{ usage.balance }}</span>
      </div>
      <NButton size="tiny" secondary round :loading="query.isFetching.value" aria-label="刷新账户积分" @click="query.refetch()">
        <template #icon><NIcon :component="RefreshOutline" /></template>
        刷新
      </NButton>
    </div>
    <div v-if="query.isPending.value" class="magpie-usage-muted">积分读取中…</div>
    <div v-else-if="errorText" class="magpie-usage-error">{{ errorText }}</div>
    <template v-else>
      <div v-if="!windows.length" class="magpie-usage-muted">该账号暂未返回积分信息。</div>
      <div v-for="item in windows" :key="item.name" class="magpie-usage-window" :class="{ aside: item.aside }">
        <div class="magpie-usage-window-head">
          <span class="magpie-usage-window-name">{{ magpieUsageLabel(item.name) }}</span>
          <strong>{{ magpieUsageText(item) }}</strong>
        </div>
        <div class="magpie-usage-bar" role="progressbar" :aria-label="magpieUsageLabel(item.name)" aria-valuemin="0"
          aria-valuemax="100" :aria-valuenow="Math.round(magpieUsagePercent(item))">
          <span :style="{ width: `${magpieUsagePercent(item)}%` }" />
        </div>
        <div class="magpie-usage-window-foot">
          <span>已用 {{ magpieUsagePercent(item).toFixed(1) }}%</span>
          <span v-if="resetText(item.resetsAt)" :title="resetTitle(item.resetsAt)">{{ resetText(item.resetsAt) }}</span>
        </div>
      </div>
    </template>
  </div>
</template>

<style scoped>
.magpie-usage-compact { display: block; max-width: 100%; margin-top: 5px; overflow: hidden; color: var(--text); font-size: 12px; text-overflow: ellipsis; white-space: nowrap; }
.magpie-usage-compact.is-muted, .magpie-usage-panel.is-muted, .magpie-usage-muted { color: var(--muted); }
.magpie-usage-compact.is-error, .magpie-usage-error { color: var(--danger); }
.magpie-usage-plan { color: var(--primary); font-weight: 600; }
.magpie-usage-compact .magpie-usage-plan { margin-right: 6px; }
.magpie-usage-panel { display: grid; gap: 10px; width: 100%; min-width: 0; }
.magpie-usage-panel.is-muted { font-size: 13px; }
.magpie-usage-head, .magpie-usage-window-head, .magpie-usage-window-foot { display: flex; align-items: center; justify-content: space-between; gap: 10px; }
.magpie-usage-title { display: flex; align-items: baseline; flex-wrap: wrap; gap: 6px 10px; min-width: 0; }
.magpie-usage-title strong { font-size: 13px; }
.magpie-usage-window { display: grid; gap: 6px; min-width: 0; padding: 10px 12px; border: 1px solid var(--border-subtle); border-radius: 10px; background: var(--surface); }
.magpie-usage-window.aside { opacity: .82; }
.magpie-usage-window-name { color: var(--muted); font-size: 12px; }
.magpie-usage-window-head strong { font-size: 13px; font-variant-numeric: tabular-nums; overflow-wrap: anywhere; }
.magpie-usage-bar { height: 5px; overflow: hidden; border-radius: 999px; background: var(--border-subtle); }
.magpie-usage-bar span { display: block; height: 100%; border-radius: inherit; background: var(--primary); transition: width 180ms ease; }
.magpie-usage-window-foot { color: var(--muted); font-size: 11px; }
.magpie-usage-error { font-size: 13px; line-height: 1.6; overflow-wrap: anywhere; }
</style>
