<script setup lang="ts">
import { ref } from 'vue'
import { useQueryClient } from '@tanstack/vue-query'
import { NAlert, NButton, NInput, NModal, NPopconfirm } from 'naive-ui'
import { api, type MagpieSource } from '@/services/api'

defineProps<{ sources: MagpieSource[] }>()
const emit = defineEmits<{ close: []; select: [id: string] }>()
const client = useQueryClient()
const name = ref('')
const registry = ref('')
const index = ref('')
const busy = ref(false)
const error = ref('')

async function save(remove?: string) {
  busy.value = true
  error.value = ''
  try {
    let selected = 'all'
    if (remove) await api.removeMagpieSource(remove)
    else selected = (await api.addMagpieSource({ name: name.value, registry: registry.value, index: index.value })).id
    await client.invalidateQueries({ queryKey: ['magpie-sources'] })
    emit('select', selected)
    if (!remove) emit('close')
  } catch (e) { error.value = e instanceof Error ? e.message : '更新来源失败' }
  finally { busy.value = false }
}
</script>

<template>
  <NModal show preset="card" title="管理市场来源" :closable="!busy" :mask-closable="!busy" :close-on-esc="!busy"
    style="width:min(560px, calc(100vw - 32px))" @update:show="emit('close')">
    <div class="plugin-subscribe-form">
      <div v-for="source in sources" :key="source.id" class="source">
        <div><strong>{{ source.name }}</strong><small>{{ source.registry }}</small><small>{{ source.index }}</small></div>
        <NPopconfirm v-if="source.registry && source.id !== 'community'" @positive-click="save(source.id)">
          <template #trigger><NButton text type="error" :disabled="busy">移除</NButton></template>
          移除「{{ source.name }}」？已安装的插件将保留。
        </NPopconfirm>
        <small v-else>内置</small>
      </div>
      <label>来源名称</label>
      <NInput v-model:value="name" maxlength="60" placeholder="例如 团队插件库" />
      <label>GitHub 仓库或 registry.json 地址</label>
      <NInput v-model:value="registry" placeholder="owner/repo 或 https://example.org/registry.json" />
      <label>发行索引地址（可选）</label>
      <NInput v-model:value="index" placeholder="https://example.org/dist/index.json" />
      <small>填写仓库时自动读取 main 分支的 registry.json 和 dist 分支的 index.json。只填 registry.json 地址时从 npm 下载。</small>
      <NAlert v-if="error" type="error">{{ error }}</NAlert>
      <div class="modal-actions">
        <NButton :disabled="busy" @click="emit('close')">关闭</NButton>
        <NButton type="primary" :loading="busy" :disabled="!name.trim() || !registry.trim()" @click="save()">验证并添加</NButton>
      </div>
    </div>
  </NModal>
</template>

<style scoped>
.source { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding-bottom: 10px; border-bottom: 1px solid var(--border); }
.source > div { min-width: 0; }
.source > small { flex-shrink: 0; }
small { display: block; color: var(--muted); overflow-wrap: anywhere; }
</style>
