<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery } from '@tanstack/vue-query'
import { NAlert, NButton, NCheckbox, NEmpty, NInput, NModal, NSpin, NTag, useMessage } from 'naive-ui'
import {
  api,
  type MagpieModelFilter,
  type MagpieModelFilterConfig,
  type MagpieModelFilterModel,
  type MagpieModelFilterProvider,
} from '@/services/api'

type FilterMode = 'all' | 'selected' | 'none'

interface FilterDraft {
  mode: FilterMode
  models: string[]
}

interface ModelRow extends MagpieModelFilterModel {
  unavailable: boolean
}

const props = withDefaults(defineProps<{
  show: boolean
  pluginKey: string
  pluginName?: string
}>(), {
  pluginName: '',
})

const emit = defineEmits<{
  'update:show': [value: boolean]
  saved: []
}>()

const message = useMessage()
const providerId = ref('')
const keyword = ref('')
const drafts = ref<Record<string, FilterDraft>>({})
const baselines = ref<Record<string, FilterDraft>>({})
const saving = ref(false)

const modeOptions: Array<{ value: FilterMode; label: string; description: string }> = [
  { value: 'all', label: '全部模型', description: '输出提供方当前及以后发现的全部模型' },
  { value: 'selected', label: '仅勾选模型', description: '只输出下方勾选的模型' },
  { value: 'none', label: '不输出模型', description: '保留账号、积分与签到，不输出任何模型' },
]

const configQuery = useQuery({
  queryKey: computed(() => ['magpie-model-filter', props.pluginKey]),
  queryFn: () => api.magpieModelFilter(props.pluginKey),
  enabled: computed(() => props.show && Boolean(props.pluginKey)),
  staleTime: 0,
  retry: false,
})

const providers = computed(() => configQuery.data.value?.providers ?? [])
const activeProviderId = computed(() => providerId.value || providers.value[0]?.id || '')
const currentProvider = computed(() => providers.value.find(provider => provider.id === activeProviderId.value) ?? null)
const currentDraft = computed(() => drafts.value[activeProviderId.value])
const loading = computed(() => configQuery.isPending.value && !configQuery.data.value)
const loadError = computed(() => {
  const error = configQuery.error.value
  return error instanceof Error ? error.message : error ? '读取模型范围失败' : ''
})
const modalTitle = computed(() => props.pluginName || props.pluginKey || 'Magpie 插件')
const modeGroupName = computed(() => `magpie-model-mode-${props.pluginKey}`)

function cloneDraft(draft: FilterDraft): FilterDraft {
  return { mode: draft.mode, models: [...draft.models] }
}

function draftFromFilter(filter?: MagpieModelFilter): FilterDraft {
  if (filter?.noModels) return { mode: 'none', models: [] }
  if (filter?.models?.length) return { mode: 'selected', models: [...filter.models] }
  return { mode: 'all', models: [] }
}

function filterFromDraft(draft: FilterDraft): MagpieModelFilter {
  if (draft.mode === 'none') return { models: [], noModels: true }
  if (draft.mode === 'selected') return { models: [...draft.models], noModels: false }
  return { models: [], noModels: false }
}

function sameFilter(left: FilterDraft, right: FilterDraft): boolean {
  const leftFilter = filterFromDraft(left)
  const rightFilter = filterFromDraft(right)
  return leftFilter.noModels === rightFilter.noModels &&
    leftFilter.models.length === rightFilter.models.length &&
    leftFilter.models.every((model, index) => model === rightFilter.models[index])
}

function resetDrafts(config: MagpieModelFilterConfig) {
  const nextDrafts: Record<string, FilterDraft> = {}
  const nextBaselines: Record<string, FilterDraft> = {}
  for (const provider of config.providers) {
    const draft = draftFromFilter(provider.filter)
    nextDrafts[provider.id] = draft
    nextBaselines[provider.id] = cloneDraft(draft)
  }
  drafts.value = nextDrafts
  baselines.value = nextBaselines
  if (!config.providers.some(provider => provider.id === providerId.value))
    providerId.value = config.providers[0]?.id ?? ''
  keyword.value = ''
}

watch(
  () => [props.show, props.pluginKey, configQuery.data.value] as const,
  ([show, pluginKey, config]) => {
    if (show && config && config.pluginKey === pluginKey) resetDrafts(config)
  },
  { immediate: true },
)

watch(() => props.show, show => {
  if (!show) {
    providerId.value = ''
    keyword.value = ''
  }
})

const dirtyProviders = computed(() => providers.value.filter(provider => {
  const draft = drafts.value[provider.id]
  const baseline = baselines.value[provider.id]
  return Boolean(draft && baseline && !sameFilter(draft, baseline))
}))

const invalidProviders = computed(() => providers.value.filter(provider => {
  const draft = drafts.value[provider.id]
  return draft?.mode === 'selected' && draft.models.length === 0
}))

const invalidMessage = computed(() => {
  if (!invalidProviders.value.length) return ''
  const names = invalidProviders.value.map(provider => provider.name || provider.id).join('、')
  return `「${names}」选择“仅勾选模型”时至少需要勾选一个模型。`
})

const saveDisabled = computed(() => saving.value || !dirtyProviders.value.length || invalidProviders.value.length > 0)

function switchProvider(id: string) {
  providerId.value = id
  keyword.value = ''
}

function setMode(mode: FilterMode) {
  if (currentDraft.value) currentDraft.value.mode = mode
}

function providerSummary(provider: MagpieModelFilterProvider) {
  const draft = drafts.value[provider.id] ?? draftFromFilter(provider.filter)
  if (draft.mode === 'none') return '不输出'
  if (draft.mode === 'selected') return `已选 ${draft.models.length} 项`
  return '全部'
}

const rows = computed<ModelRow[]>(() => {
  const provider = currentProvider.value
  const draft = currentDraft.value
  if (!provider || !draft) return []
  const available = provider.models.map(model => ({
    ...model,
    name: model.name || model.id,
    unavailable: false,
  }))
  const known = new Set(provider.models.map(model => model.id))
  const missing = draft.models
    .filter(id => !known.has(id))
    .map(id => ({
      id,
      name: id,
      context: 0,
      reasoning: false,
      free: false,
      unavailable: true,
    }))
  return [...missing, ...available]
})

const filteredRows = computed(() => {
  const term = keyword.value.trim().toLowerCase()
  if (!term) return rows.value
  return rows.value.filter(row =>
    row.id.toLowerCase().includes(term) || row.name.toLowerCase().includes(term))
})

const selectedIds = computed(() => new Set(currentDraft.value?.models ?? []))
const unavailableCount = computed(() => rows.value.filter(row => row.unavailable).length)
const selectedAvailableCount = computed(() =>
  rows.value.filter(row => !row.unavailable && selectedIds.value.has(row.id)).length)
const canSelectVisible = computed(() => filteredRows.value.some(row => !row.unavailable && !selectedIds.value.has(row.id)))
const canClear = computed(() => Boolean(currentDraft.value?.models.length))

function toggleModel(id: string, checked: boolean) {
  const draft = currentDraft.value
  if (!draft) return
  if (checked) {
    if (!draft.models.includes(id)) draft.models = [...draft.models, id]
  } else {
    draft.models = draft.models.filter(model => model !== id)
  }
}

function selectVisible() {
  const draft = currentDraft.value
  if (!draft) return
  const additions = filteredRows.value
    .filter(row => !row.unavailable && !draft.models.includes(row.id))
    .map(row => row.id)
  if (additions.length) draft.models = [...draft.models, ...additions]
}

function clearModels() {
  if (currentDraft.value) currentDraft.value.models = []
}

function formatContext(context: number) {
  if (!Number.isFinite(context) || context <= 0) return ''
  if (context >= 1_000_000) return `${Number((context / 1_000_000).toFixed(1))}M`
  if (context >= 1_000) return `${Math.round(context / 1_000)}K`
  return String(context)
}

function close() {
  if (!saving.value) emit('update:show', false)
}

function onShowChange(show: boolean) {
  if (!saving.value) emit('update:show', show)
}

async function retryLoad() {
  await configQuery.refetch()
}

async function save() {
  if (saving.value) return
  if (invalidProviders.value.length) {
    message.warning(invalidMessage.value)
    return
  }
  const pending = dirtyProviders.value
  if (!pending.length) return
  saving.value = true
  let savedAny = false
  try {
    for (const provider of pending) {
      const draft = drafts.value[provider.id]
      if (!draft) continue
      const payload = filterFromDraft(draft)
      const result = await api.setMagpieModelFilter(
        props.pluginKey,
        provider.id,
        payload.models,
        payload.noModels,
      )
      const next = draftFromFilter(result)
      drafts.value = { ...drafts.value, [provider.id]: next }
      baselines.value = { ...baselines.value, [provider.id]: cloneDraft(next) }
      savedAny = true
    }
    message.success('模型输出范围已保存')
    emit('saved')
    emit('update:show', false)
  } catch (error) {
    if (savedAny) emit('saved')
    message.error(error instanceof Error ? error.message : '保存模型输出范围失败')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <NModal
    :show="props.show"
    preset="card"
    :bordered="false"
    :closable="!saving"
    :mask-closable="!saving"
    :close-on-esc="!saving"
    style="width: min(760px, calc(100vw - 16px)); max-width: calc(100vw - 16px);"
    @update:show="onShowChange"
  >
    <template #header>
      <div class="magpie-model-modal-title">
        <strong>输出模型</strong>
        <span>{{ modalTitle }}</span>
      </div>
    </template>

    <div class="magpie-model-filter-shell">
      <div v-if="loading" class="magpie-model-state">
        <NSpin size="small" />
        <span>正在读取模型范围…</span>
      </div>

      <NAlert v-else-if="loadError" type="error">
        模型范围读取失败：{{ loadError }}
        <NButton text type="primary" @click="retryLoad">重试</NButton>
      </NAlert>

      <NEmpty v-else-if="!providers.length" description="该插件当前没有可配置的 Magpie 提供方" />

      <template v-else-if="currentProvider && currentDraft">
        <div class="magpie-model-provider-tabs" role="tablist" aria-label="选择提供方">
          <button
            v-for="provider in providers"
            :key="provider.id"
            type="button"
            role="tab"
            class="magpie-model-provider-tab"
            :class="{ active: provider.id === currentProvider.id }"
            :aria-selected="provider.id === currentProvider.id"
            @click="switchProvider(provider.id)"
          >
            <strong :title="provider.name || provider.id">{{ provider.name || provider.id }}</strong>
            <span>{{ providerSummary(provider) }}</span>
          </button>
        </div>

        <div class="magpie-model-modes" role="radiogroup" aria-label="模型输出模式">
          <label
            v-for="option in modeOptions"
            :key="option.value"
            class="magpie-model-mode"
            :class="{ active: currentDraft.mode === option.value }"
          >
            <input
              type="radio"
              :name="modeGroupName"
              :value="option.value"
              :checked="currentDraft.mode === option.value"
              @change="setMode(option.value)"
            >
            <span class="magpie-model-mode-title">{{ option.label }}</span>
            <span class="magpie-model-mode-description">{{ option.description }}</span>
          </label>
        </div>

        <div v-if="currentDraft.mode !== 'selected'" class="magpie-model-mode-note">
          <template v-if="currentDraft.mode === 'all'">
            当前使用提供方的全部模型，包括以后新发现的模型。
          </template>
          <template v-else>
            将隐藏现有模型并拒绝该平台调用，但账号、余额、积分和签到仍可正常使用。
          </template>
        </div>

        <template v-else>
          <div class="magpie-model-toolbar">
            <NInput
              v-model:value="keyword"
              clearable
              placeholder="搜索模型名称或 ID"
              aria-label="搜索模型名称或 ID"
            />
            <div class="magpie-model-toolbar-actions">
              <NButton size="small" secondary :disabled="!canSelectVisible" @click="selectVisible">全选</NButton>
              <NButton size="small" secondary :disabled="!canClear" @click="clearModels">清空</NButton>
            </div>
          </div>

          <div class="magpie-model-selection-meta">
            <span>可用 {{ currentProvider.models.length }} 个 · 已选 {{ currentDraft.models.length }} 项</span>
            <span v-if="unavailableCount" class="is-warning">保留 {{ unavailableCount }} 个当前不可用</span>
          </div>

          <div v-if="filteredRows.length" class="magpie-model-list" role="group" aria-label="可选模型">
            <div
              v-for="row in filteredRows"
              :key="row.id"
              class="magpie-model-row"
              :class="{ 'is-selected': selectedIds.has(row.id), 'is-unavailable': row.unavailable }"
            >
              <NCheckbox
                :checked="selectedIds.has(row.id)"
                :aria-label="`选择模型 ${row.name || row.id}`"
                @update:checked="checked => toggleModel(row.id, checked)"
              >
                <span class="magpie-model-copy">
                  <strong>{{ row.name || row.id }}</strong>
                  <small v-if="row.name && row.name !== row.id">{{ row.id }}</small>
                </span>
              </NCheckbox>
              <div class="magpie-model-tags">
                <NTag v-if="row.unavailable" size="tiny" type="warning">当前不可用</NTag>
                <NTag v-if="row.free" size="tiny" type="success">免费</NTag>
                <NTag v-if="row.reasoning" size="tiny" :bordered="false">推理</NTag>
                <span v-if="formatContext(row.context)" class="magpie-model-context">
                  上下文 {{ formatContext(row.context) }}
                </span>
              </div>
            </div>
          </div>
          <NEmpty
            v-else
            size="small"
            :description="keyword.trim() ? '没有匹配的模型' : '该提供方当前没有可用模型'"
          />
        </template>
      </template>

      <footer class="magpie-model-filter-footer">
        <div class="magpie-model-footer-copy">
          <span v-if="invalidMessage" class="is-error">{{ invalidMessage }}</span>
          <span v-else>保存后立即影响模型列表、模型映射与调用。</span>
        </div>
        <div class="magpie-model-footer-actions">
          <NButton :disabled="saving" @click="close">取消</NButton>
          <NButton
            v-if="providers.length && !loadError"
            type="primary"
            :loading="saving"
            :disabled="saveDisabled"
            @click="save"
          >
            保存
          </NButton>
        </div>
      </footer>
    </div>
  </NModal>
</template>

<style scoped>
.magpie-model-modal-title { display: grid; gap: 2px; min-width: 0; }
.magpie-model-modal-title strong { font-size: 16px; }
.magpie-model-modal-title span { overflow: hidden; color: var(--muted); font-size: 12px; text-overflow: ellipsis; white-space: nowrap; }
.magpie-model-filter-shell { display: flex; flex-direction: column; gap: 10px; min-width: 0; max-height: min(72dvh, 680px); overflow: hidden; }
.magpie-model-state { display: flex; align-items: center; justify-content: center; gap: 8px; min-height: 180px; color: var(--muted); font-size: 13px; }
.magpie-model-provider-tabs { display: flex; flex-wrap: wrap; gap: 6px; min-width: 0; }
.magpie-model-provider-tab { display: flex; align-items: center; gap: 7px; min-width: 0; max-width: 100%; padding: 6px 10px; border: 1px solid var(--border); border-radius: 8px; background: var(--surface); color: var(--text-secondary); cursor: pointer; }
.magpie-model-provider-tab strong { overflow: hidden; font-size: 12px; text-overflow: ellipsis; white-space: nowrap; }
.magpie-model-provider-tab span { flex: none; color: var(--muted); font-size: 11px; }
.magpie-model-provider-tab.active { border-color: var(--primary); background: var(--primary-soft); color: var(--primary-strong); }
.magpie-model-modes { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 6px; }
.magpie-model-mode { position: relative; display: grid; gap: 3px; min-width: 0; padding: 8px 10px; border: 1px solid var(--border); border-radius: 9px; background: var(--surface); cursor: pointer; transition: border-color 140ms ease, background-color 140ms ease; }
.magpie-model-mode:hover { border-color: var(--card-hover-border); }
.magpie-model-mode:focus-within { outline: 2px solid var(--focus-border); outline-offset: 1px; }
.magpie-model-mode input { position: absolute; inset: 0; width: 100%; height: 100%; margin: 0; opacity: 0; cursor: pointer; }
.magpie-model-mode.active { border-color: var(--primary); background: var(--primary-soft); }
.magpie-model-mode-title { color: var(--text); font-size: 12.5px; font-weight: 650; }
.magpie-model-mode-description { color: var(--muted); font-size: 11px; line-height: 1.45; }
.magpie-model-mode-note { padding: 11px 12px; border: 1px solid var(--border-subtle); border-radius: 9px; background: var(--surface-subtle); color: var(--text-secondary); font-size: 12px; line-height: 1.6; }
.magpie-model-toolbar { display: flex; align-items: center; gap: 8px; min-width: 0; }
.magpie-model-toolbar .n-input { flex: 1; min-width: 0; }
.magpie-model-toolbar-actions { display: flex; flex: none; align-items: center; gap: 4px; }
.magpie-model-selection-meta { display: flex; align-items: center; justify-content: space-between; gap: 8px; color: var(--muted); font-size: 11.5px; }
.magpie-model-selection-meta .is-warning { color: var(--warning); }
.magpie-model-list { display: grid; flex: 1; gap: 4px; min-height: 96px; max-height: 350px; overflow-y: auto; padding: 2px; overscroll-behavior: contain; }
.magpie-model-row { display: grid; grid-template-columns: minmax(0, 1fr) auto; align-items: center; gap: 10px; min-width: 0; padding: 7px 9px; border: 1px solid var(--border-subtle); border-radius: 8px; background: var(--surface); }
.magpie-model-row.is-selected { border-color: var(--border); background: var(--surface-subtle); }
.magpie-model-row.is-unavailable { border-style: dashed; }
.magpie-model-row :deep(.n-checkbox) { width: 100%; min-width: 0; }
.magpie-model-row :deep(.n-checkbox__label) { min-width: 0; }
.magpie-model-copy { display: grid; gap: 1px; min-width: 0; }
.magpie-model-copy strong { overflow: hidden; color: var(--text); font-size: 12.5px; font-weight: 600; text-overflow: ellipsis; white-space: nowrap; }
.magpie-model-copy small { overflow: hidden; color: var(--muted); font: 10.5px ui-monospace, SFMono-Regular, Consolas, monospace; text-overflow: ellipsis; white-space: nowrap; }
.magpie-model-tags { display: flex; flex-wrap: wrap; align-items: center; justify-content: flex-end; gap: 4px; min-width: 0; }
.magpie-model-context { color: var(--muted); font-size: 10.5px; white-space: nowrap; }
.magpie-model-filter-footer { display: flex; flex: none; align-items: center; justify-content: space-between; gap: 12px; padding-top: 10px; border-top: 1px solid var(--border-subtle); background: var(--surface); }
.magpie-model-footer-copy { min-width: 0; color: var(--muted); font-size: 11.5px; line-height: 1.5; }
.magpie-model-footer-copy .is-error { color: var(--danger); }
.magpie-model-footer-actions { display: flex; flex: none; align-items: center; gap: 8px; }

@media (max-width: 640px) {
  .magpie-model-filter-shell { max-height: calc(100dvh - 132px); overflow-x: hidden; overflow-y: auto; overscroll-behavior: contain; }
  .magpie-model-provider-tabs { flex-wrap: nowrap; overflow-x: auto; padding-bottom: 2px; scrollbar-width: none; }
  .magpie-model-provider-tabs::-webkit-scrollbar { display: none; }
  .magpie-model-provider-tab { flex: none; }
  .magpie-model-mode { padding: 8px 9px; }
  .magpie-model-mode-description { display: none; }
  .magpie-model-toolbar { align-items: stretch; flex-direction: column; }
  .magpie-model-toolbar-actions { justify-content: flex-end; }
  .magpie-model-list { flex: none; min-height: 120px; max-height: none; overflow: visible; }
  .magpie-model-row { grid-template-columns: minmax(0, 1fr); gap: 4px; }
  .magpie-model-tags { justify-content: flex-start; padding-left: 24px; }
  .magpie-model-filter-footer { position: sticky; z-index: 2; bottom: 0; align-items: stretch; flex-direction: column; gap: 8px; }
  .magpie-model-footer-actions { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1.4fr); }
  .magpie-model-footer-actions .n-button { min-height: 40px; }
}
</style>
