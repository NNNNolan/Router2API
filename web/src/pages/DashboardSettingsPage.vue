<script setup lang="ts">
import { ref } from 'vue'
import { useQueryClient } from '@tanstack/vue-query'
import { NAlert, NButton, NEmpty, NIcon, NInput, NPopconfirm, NSpin, useMessage } from 'naive-ui'
import { OpenOutline, RefreshOutline, ShareSocialOutline } from '@vicons/ionicons5'
import PageHeader from '@/components/PageHeader.vue'
import DashboardStatus from './DashboardStatus.vue'
import { api, type DashboardEdit, type DashboardMapping } from '@/services/api'
import { dashboardKey, monitorLogs, useDashboardMappings } from './useDashboardMappings'

const message = useMessage()
const client = useQueryClient()
const query = useDashboardMappings()
const editing = ref<DashboardMapping>()
const draft = ref('')
const saving = ref('')
const error = ref('')

function edit(row?: DashboardMapping) {
  editing.value = row
  draft.value = row?.address ?? ''
  error.value = ''
}

async function save(row: DashboardMapping, change: DashboardEdit) {
  if (saving.value) return
  saving.value = row.pluginKey
  error.value = ''
  try {
    const mappings = await api.saveDashboardMapping(row.pluginKey, change, row.revision)
    await client.cancelQueries({ queryKey: dashboardKey })
    client.setQueryData(dashboardKey, mappings)
    edit()
    if ('monitoring' in change) message.success(change.monitoring ? '已开启后台监测' : '已暂停后台监测')
    else message.success(change.address ? '转发配置已生效' : '已停用转发')
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : '保存看板设置失败'
  } finally { saving.value = '' }
}
</script>

<template>
  <section class="dashboard-settings">
    <PageHeader title="看板转发" description="管理员可通过 Router2API 访问宿主或容器网络内的看板，无需向浏览器暴露内部端口。未填写地址时使用插件的默认端口，开启监测后由宿主每 30 秒检查一次。">
      <template #actions>
        <NButton secondary :loading="query.isFetching.value" :disabled="!!saving" @click="edit(); query.refetch()">
          <template #icon><NIcon :component="RefreshOutline" /></template>刷新
        </NButton>
      </template>
    </PageHeader>
    <NAlert v-if="query.isError.value" type="error">{{ query.error.value?.message }}</NAlert>
    <NAlert v-if="error" type="error">{{ error }}</NAlert>
    <NSpin v-if="query.isPending.value" />
    <NEmpty v-else-if="!query.isError.value && !query.data.value?.length" description="尚未启用带独立看板的插件">
      <template #extra><RouterLink to="/plugins">前往插件管理</RouterLink></template>
    </NEmpty>
    <div v-else-if="query.data.value?.length" class="mapping-list">
      <article v-for="row in query.data.value" :key="row.pluginKey" class="mapping">
        <div class="mapping-main">
          <span class="mapping-icon"><NIcon :component="ShareSocialOutline" :size="21" /></span>
          <div class="identity">
            <strong>{{ row.name || row.pluginKey }}</strong>
            <small v-if="row.name">{{ row.pluginKey }}</small>
          </div>
          <span class="mode">
            {{ !row.name ? '插件未启用' : row.invalid ? '地址无效' : row.address ? '已配置转发' : row.defaultPort ? '默认端口' : '浏览器直连' }}
          </span>
          <div class="actions" v-if="!editing">
            <RouterLink v-if="row.name && (row.address || row.defaultPort) && !row.invalid" :to="{ name: 'dashboard-proxy', params: { pluginKey: row.pluginKey } }">
              查看看板 <NIcon :component="OpenOutline" />
            </RouterLink>
            <NButton v-if="row.name" secondary :disabled="!!saving" @click="edit(row)">{{ row.revision ? '修改地址' : '配置转发' }}</NButton>
            <NPopconfirm v-if="row.revision" @positive-click="save(row, { address: '' })">
              <template #trigger><NButton quaternary type="error" :disabled="!!saving">停用转发</NButton></template>
              停用转发并关闭监测？已打开的看板代理入口将失效。
            </NPopconfirm>
          </div>
        </div>
        <form v-if="editing?.pluginKey === row.pluginKey" @submit.prevent="save(editing, { address: draft.trim() })">
          <label :for="'address-' + row.pluginKey">看板服务地址</label>
          <NInput v-model:value="draft" :input-props="{ id: 'address-' + row.pluginKey }" maxlength="2048" clearable
            placeholder="http://status-panel:8081/" :disabled="!!saving" />
          <small>填写 Router2API 宿主可访问的看板地址；本机 Windows 运行可直接填写 <code>http://127.0.0.1:4390/</code>，由 Router2API 代理浏览器访问。</small>
          <div class="actions">
            <NButton quaternary :disabled="!!saving" @click="edit()">取消</NButton>
            <NButton type="primary" attr-type="submit" :loading="!!saving" :disabled="!draft.trim() || draft.trim() === editing.address">保存并生效</NButton>
          </div>
        </form>
        <div v-else-if="row.address || row.defaultPort || row.monitoring" class="connection">
          <code v-if="row.address">{{ row.address }}</code>
          <code v-else-if="row.defaultPort">http://127.0.0.1:{{ row.defaultPort }}/</code>
          <DashboardStatus v-if="row.name && !row.invalid && (row.address || row.defaultPort)" :plugin-key="row.pluginKey" :mapping="row" />
          <small v-else-if="row.monitoring">监测已挂起，请启用插件并检查地址。</small>
          <div class="actions">
            <NButton v-if="row.monitoring || (row.name && !row.invalid)" size="small" secondary
              :type="row.monitoring ? 'default' : 'primary'" :loading="saving === row.pluginKey" :disabled="!!editing || !!saving"
              @click="save(row, { monitoring: !row.monitoring })">{{ row.monitoring ? '暂停监测' : '开启监测' }}</NButton>
            <RouterLink :to="monitorLogs(row.pluginKey)">监测日志</RouterLink>
          </div>
        </div>
      </article>
    </div>
  </section>
</template>

<style scoped>
.dashboard-settings { display: grid; gap: 16px; max-width: 1040px; margin: auto; }
.mapping-list { border: 1px solid var(--border); border-radius: 16px; background: var(--surface); }
.mapping { padding: 22px 24px; }
.mapping + .mapping { border-top: 1px solid var(--border); }
.mapping-main, .actions, .actions a, .mode { display: flex; align-items: center; gap: 12px; }
.mapping-main { flex-wrap: wrap; }
.mapping-icon { display: grid; place-items: center; width: 40px; height: 40px; border-radius: 12px; background: var(--primary-soft); color: var(--accent-text); }
.identity { display: grid; flex: 1 1 180px; min-width: 0; gap: 3px; overflow-wrap: anywhere; }
.identity strong { font-size: 16px; }
small, .mode { font-size: 13px; color: var(--muted); }
.mode { gap: 6px; min-width: 96px; }
.mode::before { content: ''; width: 7px; height: 7px; background: currentColor; border-radius: 50%; }
.connection { display: flex; flex-wrap: wrap; align-items: center; gap: 10px 16px; font-size: 13px; }
.connection .actions { margin-left: auto; }
.actions { justify-content: flex-end; flex-wrap: wrap; gap: 8px; }
.actions a { gap: 4px; margin-right: 8px; color: var(--accent-text); }
.connection, form { margin: 14px 0 0 52px; }
code { flex-basis: 100%; color: var(--muted); overflow-wrap: anywhere; }
form { display: grid; gap: 8px; padding: 16px; border-radius: 12px; background: var(--surface-subtle); }
@media (max-width: 720px) {
  .mapping { padding: 16px; }
  .mapping-main .actions { width: 100%; justify-content: flex-start; }
  .identity { flex-basis: 110px; }
  .mode { min-width: 0; }
  .connection, form { margin-left: 0; }
  .connection .actions { margin-left: 0; }
}
</style>
