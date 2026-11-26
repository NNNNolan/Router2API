<script setup lang="ts">
import { computed, h, reactive, ref, watch } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { useDialog, useMessage, NAlert, NButton, NCard, NDataTable, NEmpty, NForm, NFormItem, NInput, NIcon, NModal, NPagination, NSelect, NSpace, NSpin, NTag } from 'naive-ui'
import type { DataTableColumns, DataTableRowKey } from 'naive-ui'
import { api, type Account } from '@/services/api'
import { RefreshOutline } from '@vicons/ionicons5'
import ResponsiveFilterPanel from '@/components/ResponsiveFilterPanel.vue'

const props = defineProps<{ pluginKey?: string }>()
const message = useMessage(); const dialog = useDialog(); const queryClient = useQueryClient()
const page = ref(1); const pageSize = ref<20 | 50 | 100>(20); const filter = reactive({ platform: '', state: '', keyword: '' })
const query = useQuery({ queryKey: computed(() => ['accounts', props.pluginKey, page.value, pageSize.value, { ...filter }]), queryFn: () => api.accounts({ page: page.value, pageSize: pageSize.value, pluginKey: props.pluginKey, ...filter }) })
const platformsQuery = useQuery({ queryKey: ['platforms'], queryFn: api.platforms })
watch(() => [props.pluginKey, filter.platform, filter.state, filter.keyword], () => { page.value = 1 })
const rows = computed(() => query.data.value?.items ?? [])
const checkedRowKeys = ref<DataTableRowKey[]>([])
const deleting = ref(false)
const selectedAccounts = computed(() => rows.value.filter(account => checkedRowKeys.value.includes(account.id)))
watch([page, pageSize, filter], () => { checkedRowKeys.value = [] })
watch(rows, () => { checkedRowKeys.value = selectedAccounts.value.map(account => account.id) })
const platforms = computed(() => (platformsQuery.data.value ?? []).filter(item => !props.pluginKey || item.pluginKey === props.pluginKey))
const platformOptions = computed(() => [{ label: '全部平台', value: '' }, ...platforms.value.map(item => ({ label: item.displayName, value: item.name }))])
const availablePlatforms = computed(() => platforms.value.filter(item => item.enabled))
const formPlatformOptions = computed(() => availablePlatforms.value.map(item => ({ label: item.displayName, value: item.name })))
const stateOptions = [{ label: '全部状态', value: '' }, { label: '启用', value: 'Active' }, { label: '冷却', value: 'Cooling' }, { label: '停用', value: 'Disabled' }]
const showModal = ref(false); const saving = ref(false); const editingAccount = ref<Account | null>(null)
const editingAccountId = computed(() => editingAccount.value?.id)
const emptyCredential = () => ({ apiKey: '', username: '', password: '', accessToken: '', refreshToken: '', idToken: '', accountId: '', token: '', cookie: '', customJson: '{}' })
const form = reactive({ platform: null as string | null, label: '', credentialKind: '', ...emptyCredential() })
const manualKinds = [{ label: 'API Key', value: 'apiKey' }, { label: '账号密码', value: 'basicAuth' }, { label: 'OAuth / Token 组', value: 'oauth' }, { label: 'Bearer Token', value: 'bearerToken' }, { label: 'Cookie', value: 'cookie' }, { label: '自定义 JSON', value: 'custom' }]
const credentialLabels = Object.fromEntries(manualKinds.map(item => [item.value, item.label]))
const declaredKinds = computed(() => platforms.value.find(item => item.name === form.platform)?.credentialKinds ?? [])
const credentialOptions = computed(() => !form.platform ? [] : manualKinds.filter(item => !declaredKinds.value.length
  || declaredKinds.value.some(kind => kind.toLowerCase() === item.value.toLowerCase())
  || (editingAccount.value && formCredentialKind(editingAccount.value.credentialKind) === item.value)))
watch(() => props.pluginKey, () => { resetFilters(); checkedRowKeys.value = []; showModal.value = false })
const columns: DataTableColumns<Account> = [
  { type: 'selection', fixed: 'left', width: 48, disabled: () => deleting.value },
  { title: '账号', key: 'label', render: row => row.label || row.id.slice(0, 10) },
  { title: '插件 / 平台', key: 'platform', render: row => `${row.pluginKey || '—'} / ${row.platform}` },
  { title: '凭证', key: 'credentialKind', render: row => h(NTag, { type: 'info', bordered: false }, { default: () => credentialLabels[formCredentialKind(row.credentialKind)] ?? row.credentialKind }) },
  { title: '状态', key: 'enabled', render: row => h(NTag, { type: row.enabled ? 'success' : 'default', round: true }, { default: () => row.state ?? (row.enabled ? '启用' : '停用') }) },
  { title: '操作', key: 'actions', width: 150, render: row => h('div', { class: 'table-actions' }, [h(NButton, { size: 'small', tertiary: true, disabled: deleting.value, onClick: () => openEdit(row) }, { default: () => '编辑' }), h(NButton, { size: 'small', tertiary: true, type: 'error', disabled: deleting.value, onClick: () => confirmDelete([row]) }, { default: () => '删除' })]) },
]

function selectPlatform(platform: string | null) {
  Object.assign(form, emptyCredential(), { platform })
  form.credentialKind = credentialOptions.value[0]?.value ?? ''
}
function formCredentialKind(value: string) { const normalized = value.replace(/[_-]/g, '').toLowerCase(); return normalized === 'apikey' ? 'apiKey' : normalized === 'basicauth' ? 'basicAuth' : normalized === 'bearertoken' ? 'bearerToken' : normalized === 'cookie' ? 'cookie' : normalized === 'oauth' ? 'oauth' : 'custom' }
function openCreate() {
  if (!availablePlatforms.value.length) return
  editingAccount.value = null
  form.label = ''
  const selected = availablePlatforms.value.find(item => item.name === filter.platform)
  selectPlatform(selected?.name ?? (availablePlatforms.value.length === 1 ? availablePlatforms.value[0]!.name : null))
  showModal.value = true
}
function credentialString(account: Account, key: string) { const value = account.credential?.[key]; return value == null ? '' : String(value) }
function openEdit(account: Account) {
  editingAccount.value = account
  selectPlatform(account.platform)
  form.label = account.label ?? ''
  form.credentialKind = formCredentialKind(account.credentialKind)
  form.apiKey = credentialString(account, 'apiKey')
  form.username = credentialString(account, 'username')
  form.password = credentialString(account, 'password')
  form.accessToken = credentialString(account, 'accessToken')
  form.refreshToken = credentialString(account, 'refreshToken')
  form.idToken = credentialString(account, 'idToken')
  form.accountId = credentialString(account, 'accountId')
  form.token = credentialString(account, 'token')
  form.cookie = credentialString(account, 'cookie')
  form.customJson = JSON.stringify(account.credential ?? {}, null, 2)
  showModal.value = true
}
function resetFilters() { Object.assign(filter, { platform: '', state: '', keyword: '' }); page.value = 1 }
async function save() {
  if (!form.platform || (!editingAccountId.value && !availablePlatforms.value.some(item => item.name === form.platform))) { message.warning('请选择已启用的平台'); return }
  if (!credentialOptions.value.some(option => option.value === form.credentialKind)) { message.warning('请选择此平台支持的凭证类型'); return }
  let credential: Record<string, unknown> = {}
  if (form.credentialKind === 'apiKey' && form.apiKey.trim()) credential.apiKey = form.apiKey.trim()
  if (form.credentialKind === 'basicAuth' && (form.username.trim() || form.password)) Object.assign(credential, { username: form.username.trim(), password: form.password })
  if (form.credentialKind === 'oauth' && (form.accessToken.trim() || form.refreshToken.trim() || form.idToken.trim() || form.accountId.trim())) Object.assign(credential, { access_token: form.accessToken.trim(), refresh_token: form.refreshToken.trim() || undefined, id_token: form.idToken.trim() || undefined, account_id: form.accountId.trim() || undefined })
  if (form.credentialKind === 'bearerToken' && form.token.trim()) credential.token = form.token.trim()
  if (form.credentialKind === 'cookie' && form.cookie.trim()) credential.cookie = form.cookie.trim()
  if (form.credentialKind === 'custom') {
    try {
      const fields: unknown = JSON.parse(form.customJson)
      if (!fields || typeof fields !== 'object' || Array.isArray(fields) || Object.values(fields).some(value => !['string', 'number', 'boolean'].includes(typeof value))) {
        message.warning('凭证必须是 JSON 对象，字段值支持字符串、数字或布尔值'); return
      }
      credential = fields as Record<string, unknown>
    } catch { message.warning('凭证 JSON 格式不正确'); return }
  }
  if (!Object.keys(credential).length) { message.warning('请填写凭证信息'); return }
  saving.value = true
  try { await api.saveAccount(form.platform, { id: editingAccountId.value, label: form.label.trim(), credentialKind: form.credentialKind, credential }); await queryClient.invalidateQueries({ queryKey: ['accounts'] }); showModal.value = false; message.success(editingAccountId.value ? '账号已更新' : '账号已保存') } catch (error) { message.error(error instanceof Error ? error.message : '保存失败') } finally { saving.value = false }
}
function confirmDelete(accounts: Account[]) {
  if (deleting.value || !accounts.length) return
  const targets = [...accounts]
  const confirmation = dialog.warning({
    title: targets.length === 1 ? '删除账号' : '批量删除账号',
    content: targets.length === 1
      ? `确定删除“${targets[0].label || targets[0].id}”吗？删除后无法恢复。`
      : `确定删除所选的 ${targets.length} 个账号吗？删除后无法恢复。`,
    positiveText: '删除',
    negativeText: '取消',
    onPositiveClick: async () => {
      if (deleting.value) return false
      deleting.value = true
      confirmation.loading = true
      confirmation.closable = false
      confirmation.maskClosable = false
      confirmation.closeOnEsc = false
      confirmation.negativeButtonProps = { disabled: true }
      try {
        const results = await Promise.allSettled(targets.map(account => api.deleteAccount(account.id, account.pluginKey)))
        const deletedIds = new Set<DataTableRowKey>(targets.filter((_, index) => results[index].status === 'fulfilled').map(account => account.id))
        checkedRowKeys.value = checkedRowKeys.value.filter(key => !deletedIds.has(key))
        const failures = results.filter(result => result.status === 'rejected')
        if (failures.length) {
          const reason = failures[0].reason
          message.error(`已删除 ${deletedIds.size} 个账号，${failures.length} 个删除失败：${reason instanceof Error ? reason.message : '请求失败，请重试'}`)
        } else {
          message.success(targets.length === 1 ? '账号已删除' : `已删除 ${targets.length} 个账号`)
        }
        await queryClient.invalidateQueries({ queryKey: ['accounts'] })
        const totalPages = query.data.value?.totalPages
        if (totalPages !== undefined) page.value = Math.min(page.value, Math.max(1, totalPages))
      } finally {
        deleting.value = false
        confirmation.loading = false
      }
    },
  })
}
</script>

<template>
  <div class="table-page">
  <NCard title="账号列表" :bordered="false" class="table-card">
    <template #header-extra><NButton type="primary" :disabled="!availablePlatforms.length || platformsQuery.isError.value" @click="openCreate">新增账号</NButton></template>
    <p v-if="pluginKey">当前插件：{{ pluginKey }} · <RouterLink :to="{ name: 'accounts' }" class="dashboard-link">查看全部账号</RouterLink></p>
    <NAlert v-if="platformsQuery.isError.value" type="error" title="平台列表读取失败"><NButton text @click="platformsQuery.refetch()">重新读取平台</NButton></NAlert>
    <NAlert v-else-if="platformsQuery.isSuccess.value && !availablePlatforms.length" type="info">{{ pluginKey ? '该插件' : '当前' }}没有可用平台，无法新增账号。<RouterLink to="/plugins" class="dashboard-link">前往插件管理</RouterLink></NAlert>
    <ResponsiveFilterPanel title="筛选账号"><div class="table-filter-heading"><div><strong>筛选账号</strong><span>按平台、状态或关键词快速定位账户</span></div><NButton quaternary size="small" @click="resetFilters">清空筛选</NButton></div><div class="filter-row"><NSelect v-model:value="filter.platform" :options="platformOptions" placeholder="平台" /><NSelect v-model:value="filter.state" :options="stateOptions" placeholder="状态" /><NInput v-model:value="filter.keyword" clearable placeholder="搜索账号或备注" @keyup.enter="page = 1" /></div></ResponsiveFilterPanel>
    <NSpace align="center" class="account-batch-actions">
      <NButton type="error" secondary :disabled="!selectedAccounts.length || deleting || query.isError.value" :loading="deleting" @click="confirmDelete(selectedAccounts)">批量删除</NButton>
      <span aria-live="polite">已选 {{ selectedAccounts.length }} 个账号（表头可全选当前页）</span>
    </NSpace>
    <NSpin v-if="query.isPending.value" /><NAlert v-else-if="query.isError.value" type="error" title="账号加载失败">请刷新后重试。</NAlert><div v-else class="table-data-wrap"><NDataTable v-model:checked-row-keys="checkedRowKeys" class="table-data-grid" :columns="columns" :data="rows" :row-key="(row: Account) => row.id" :scroll-x="768" :flex-height="true" :bordered="false"><template #empty><NEmpty description="还没有账号，先添加一个平台凭证吧" /></template></NDataTable></div>
    <div class="table-footer"><span>共 {{ query.data.value?.total ?? 0 }} 个账号</span><div class="table-pagination"><NButton secondary circle :loading="query.isFetching.value" aria-label="刷新账号列表" title="刷新" @click="query.refetch()"><template #icon><NIcon :component="RefreshOutline" /></template></NButton><NPagination v-model:page="page" v-model:page-size="pageSize" :page-count="query.data.value?.totalPages ?? 1" :page-sizes="[20, 50, 100]" show-size-picker /></div></div>
  </NCard>
  </div>
  <NModal v-model:show="showModal" preset="card" :title="editingAccountId ? '编辑账号' : '新增账号'" style="width: min(560px, calc(100vw - 32px))"><NForm label-placement="top">
    <NFormItem label="平台"><span v-if="editingAccountId">{{ form.platform }}</span><NSelect v-else :value="form.platform" :options="formPlatformOptions" placeholder="请选择实际平台" @update:value="selectPlatform" /></NFormItem>
    <NFormItem label="显示名称"><NInput v-model:value="form.label" /></NFormItem>
    <NFormItem label="凭证类型"><NSelect v-model:value="form.credentialKind" :options="credentialOptions" :disabled="!form.platform" placeholder="先选择平台" /></NFormItem>
    <p v-if="form.platform && !declaredKinds.length" class="field-help">平台未声明凭证类型，请按插件说明手动选择。</p>
    <NAlert v-if="editingAccountId" type="info" :bordered="false" class="account-edit-hint">当前凭证已回显，可直接修改后保存。</NAlert>
    <NFormItem v-if="form.credentialKind === 'apiKey'" label="API Key"><NInput v-model:value="form.apiKey" placeholder="请输入 API Key" /></NFormItem>
    <div v-else-if="form.credentialKind === 'basicAuth'" class="form-row"><NFormItem label="账号" class="grow"><NInput v-model:value="form.username" /></NFormItem><NFormItem label="密码" class="grow"><NInput v-model:value="form.password" /></NFormItem></div>
    <div v-else-if="form.credentialKind === 'oauth'" class="account-credential-grid"><NFormItem label="Access Token"><NInput v-model:value="form.accessToken" /></NFormItem><NFormItem label="Refresh Token"><NInput v-model:value="form.refreshToken" /></NFormItem><NFormItem label="ID Token"><NInput v-model:value="form.idToken" /></NFormItem><NFormItem label="Account ID"><NInput v-model:value="form.accountId" /></NFormItem></div>
    <NFormItem v-else-if="form.credentialKind === 'bearerToken'" label="Bearer Token"><NInput v-model:value="form.token" /></NFormItem>
    <NFormItem v-else-if="form.credentialKind === 'cookie'" label="Cookie"><NInput v-model:value="form.cookie" /></NFormItem>
    <NFormItem v-else-if="form.credentialKind === 'custom'" label="凭证 JSON"><NInput v-model:value="form.customJson" type="textarea" :autosize="{ minRows: 5, maxRows: 10 }" placeholder='{"token":"..."}' /></NFormItem>
    <div class="modal-actions"><NButton @click="showModal = false">取消</NButton><NButton type="primary" :loading="saving" :disabled="!form.platform || !credentialOptions.length" @click="save">{{ editingAccountId ? '保存修改' : '保存账号' }}</NButton></div>
  </NForm></NModal>
</template>

<style scoped>
.account-batch-actions { flex: none; margin-bottom: 16px; }
</style>
