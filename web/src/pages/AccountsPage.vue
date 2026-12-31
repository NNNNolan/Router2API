<script setup lang="ts">
import { computed, h, reactive, ref, watch } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { useDialog, useMessage, NAlert, NButton, NCard, NDataTable, NEmpty, NForm, NFormItem, NInput, NIcon, NModal, NPagination, NSelect, NSpace, NSpin, NSwitch, NTag } from 'naive-ui'
import type { DataTableColumns, DataTableRowKey } from 'naive-ui'
import { api, type Account, type MagpieSubscription } from '@/services/api'
import MagpieLogin from './MagpieLogin.vue'
import { RefreshOutline } from '@vicons/ionicons5'
import ResponsiveFilterPanel from '@/components/ResponsiveFilterPanel.vue'
import MagpieUsage from '@/components/MagpieUsage.vue'

const props = defineProps<{ pluginKey?: string; subscription?: MagpieSubscription }>()
const login = ref<{ id: string; platform: string; accountId?: string } | null>(null)
const checking = ref(false)
const accountEnabled = ref(true)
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
const selectedPlatform = computed(() => platforms.value.find(item => item.name === form.platform))
const declaredKinds = computed(() => selectedPlatform.value?.credentialKinds ?? [])
const magpieForm = computed(() => selectedPlatform.value?.magpie || (editingAccount.value && isMagpie(editingAccount.value)))
const credentialOptions = computed(() => !form.platform ? [] : manualKinds.filter(item => !declaredKinds.value.length
  || declaredKinds.value.some(kind => kind.toLowerCase() === item.value.toLowerCase())
  || (editingAccount.value && formCredentialKind(editingAccount.value.credentialKind) === item.value)))
watch(() => props.pluginKey, () => { resetFilters(); checkedRowKeys.value = []; showModal.value = false })
const columns: DataTableColumns<Account> = [
  { type: 'selection', fixed: 'left', width: 48, disabled: () => deleting.value },
  { title: '账号', key: 'label', render: row => row.label || row.id.slice(0, 10) },
  { title: '插件 / 平台', key: 'platform', render: row => `${row.pluginKey || '—'} / ${row.platform}` },
  { title: '凭证', key: 'credentialKind', render: row => h('div', [
    h(NTag, { type: 'info', bordered: false }, { default: () => credentialLabel(row) }),
    isMagpie(row) ? h('small', { class: 'authorization-info' }, authorizationInfo(row)) : null,
    isMagpie(row) ? h(MagpieUsage, { account: row, compact: true }) : null,
  ]) },
  { title: '状态', key: 'enabled', render: row => h(NTag, { type: row.enabled ? 'success' : 'default', round: true }, { default: () => row.state ?? (row.enabled ? '启用' : '停用') }) },
  { title: '操作', key: 'actions', width: 150, render: row => h('div', { class: 'table-actions' }, [h(NButton, { size: 'small', tertiary: true, disabled: deleting.value, onClick: () => openEdit(row) }, { default: () => '编辑' }), h(NButton, { size: 'small', tertiary: true, type: 'error', disabled: deleting.value, onClick: () => confirmDelete([row]) }, { default: () => '删除' })]) },
]

function isMagpie(account: Account) {
  return account.credentialKind === 'Magpie' || (account.pluginKey.startsWith('magpie-') && typeof account.credential?.magpieAccount === 'string')
}
function authorizationInfo(account: Account) {
  if (account.credentialKind !== 'Magpie' || account.credential.authType === 'signedOut') return '需要重新授权'
  if (!account.expiresAt) return '已关联'
  const expires = new Date(account.expiresAt)
  const state = expires.getTime() > Date.now() ? '到期' : account.credential.refreshSupported ? '待刷新' : '已到期'
  return state + ' · ' + expires.toLocaleString()
}
async function checkAccount(account: Account) {
  checking.value = true
  try {
    const result = await api.checkAccount(account.id)
    if (result.valid) message.success('账号检测通过')
    else message.error('账号检测失败')
  } catch (error) {
    message.error(error instanceof Error ? error.message : '账号检测失败')
  } finally {
    checking.value = false
    await queryClient.invalidateQueries({ queryKey: ['accounts'] })
    if (editingAccount.value?.id === account.id) editingAccount.value = rows.value.find(row => row.id === account.id) ?? account
  }
}
function credentialLabel(account: Account) {
  if (!isMagpie(account)) return credentialLabels[formCredentialKind(account.credentialKind)] ?? account.credentialKind
  if (account.credential?.missing === 'true') return 'Magpie · 请重新登录'
  const type = account.credential?.authType
  if (type === 'oauth') return 'Magpie · OAuth'
  if (type === 'api') return 'Magpie · API Key'
  return 'Magpie · 待关联'
}
function startLogin(id: string, platform: string, accountId?: string) {
  showModal.value = false
  login.value = { id, platform, accountId }
}
function onLinked(provider: string) {
  resetFilters()
  filter.platform = provider
}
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
  accountEnabled.value = account.enabled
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
  if (!magpieForm.value) form.customJson = JSON.stringify(account.credential ?? {}, null, 2)
  showModal.value = true
}
function resetFilters() { Object.assign(filter, { platform: '', state: '', keyword: '' }); page.value = 1 }
async function saveAccount(platform: string, payload: Record<string, unknown>) {
  saving.value = true
  try {
    await api.saveAccount(platform, { id: editingAccountId.value, label: form.label.trim(), ...payload })
    await queryClient.invalidateQueries({ queryKey: ['accounts'] })
    showModal.value = false
    message.success(editingAccountId.value ? '账号已更新' : '账号已保存')
  } catch (error) {
    message.error(error instanceof Error ? error.message : '保存失败')
  } finally { saving.value = false }
}
async function save() {
  if (!form.platform || (!editingAccountId.value && !availablePlatforms.value.some(item => item.name === form.platform))) { message.warning('请选择已启用的平台'); return }
  if (magpieForm.value) {
    if (!editingAccountId.value) return startLogin(selectedPlatform.value!.pluginKey, form.platform)
    if (!form.label.trim()) { message.warning('请填写显示名称'); return }
    return saveAccount(form.platform, accountEnabled.value === editingAccount.value?.enabled ? {} : { enabled: accountEnabled.value })
  }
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
  return saveAccount(form.platform, { credentialKind: form.credentialKind, credential })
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
  <NCard :title="subscription?.name ?? '账号列表'" :bordered="false" class="table-card">
    <template #header-extra>
      <NButton v-if="subscription && pluginKey" type="primary" round :disabled="!platforms.length || platformsQuery.isError.value" @click="startLogin(pluginKey, filter.platform)">账号与设置</NButton>
      <NButton v-else type="primary" :disabled="!availablePlatforms.length || platformsQuery.isError.value" @click="openCreate">新增账号</NButton>
    </template>
    <template v-if="subscription && pluginKey">
      <div class="subscription-meta">Magpie 订阅 · v{{ subscription.version }} · {{ pluginKey }}</div>
      <div class="subscription-platforms" role="group" aria-label="订阅平台">
        <NButton v-for="option in platformOptions" :key="option.value" round size="small" :aria-pressed="filter.platform === option.value"
          :type="filter.platform === option.value ? 'primary' : 'default'" @click="filter.platform = option.value">{{ option.label }}</NButton>
      </div>
    </template>
    <p v-else-if="pluginKey">当前插件：{{ pluginKey }} · <RouterLink :to="{ name: 'accounts' }" class="dashboard-link">查看全部账号</RouterLink></p>
    <NAlert v-if="platformsQuery.isError.value" type="error" title="平台列表读取失败"><NButton text @click="platformsQuery.refetch()">重新读取平台</NButton></NAlert>
    <NAlert v-else-if="platformsQuery.isSuccess.value && !availablePlatforms.length" type="info">{{ pluginKey ? '该插件' : '当前' }}没有可用平台，无法新增账号。<RouterLink to="/plugins" class="dashboard-link">前往插件管理</RouterLink></NAlert>
    <ResponsiveFilterPanel title="筛选账号"><div class="table-filter-heading"><div><strong>筛选账号</strong><span>按平台、状态或关键词快速定位账户</span></div><NButton quaternary size="small" @click="resetFilters">清空筛选</NButton></div><div class="filter-row"><NSelect v-if="!subscription" v-model:value="filter.platform" :options="platformOptions" placeholder="平台" /><NSelect v-model:value="filter.state" :options="stateOptions" placeholder="状态" /><NInput v-model:value="filter.keyword" clearable placeholder="搜索账号或备注" @keyup.enter="page = 1" /></div></ResponsiveFilterPanel>
    <NSpace align="center" class="account-batch-actions">
      <NButton type="error" secondary :disabled="!selectedAccounts.length || deleting || query.isError.value" :loading="deleting" @click="confirmDelete(selectedAccounts)">批量删除</NButton>
      <span aria-live="polite">已选 {{ selectedAccounts.length }} 个账号（表头可全选当前页）</span>
    </NSpace>
    <NSpin v-if="query.isPending.value" /><NAlert v-else-if="query.isError.value" type="error" title="账号加载失败">请刷新后重试。</NAlert><div v-else class="table-data-wrap"><NDataTable v-model:checked-row-keys="checkedRowKeys" class="table-data-grid" :columns="columns" :data="rows" :row-key="(row: Account) => row.id" :scroll-x="768" :flex-height="true" :bordered="false"><template #empty><NEmpty :description="subscription ? '暂无匹配的订阅账号，可通过「账号与设置」登录' : '还没有账号，先添加一个平台凭证吧'" /></template></NDataTable></div>
    <div class="table-footer"><span>共 {{ query.data.value?.total ?? 0 }} 个账号</span><div class="table-pagination"><NButton secondary circle :loading="query.isFetching.value" aria-label="刷新账号列表" title="刷新" @click="query.refetch()"><template #icon><NIcon :component="RefreshOutline" /></template></NButton><NPagination v-model:page="page" v-model:page-size="pageSize" :page-count="query.data.value?.totalPages ?? 1" :page-sizes="[20, 50, 100]" show-size-picker /></div></div>
  </NCard>
  </div>
  <MagpieLogin v-if="login" :id="login.id" :initial-platform="login.platform" :account-id="login.accountId" @linked="onLinked" @close="login = null" />
  <NModal v-model:show="showModal" preset="card" :title="editingAccountId ? '编辑账号' : '新增账号'" style="width: min(560px, calc(100vw - 32px))"><NForm label-placement="top">
    <NFormItem label="平台"><span v-if="editingAccountId">{{ form.platform }}</span><NSelect v-else :value="form.platform" :options="formPlatformOptions" placeholder="请选择实际平台" @update:value="selectPlatform" /></NFormItem>
    <NFormItem v-if="!magpieForm || editingAccount" label="显示名称"><NInput v-model:value="form.label" :maxlength="magpieForm ? 128 : undefined" /></NFormItem>
    <template v-if="magpieForm">
      <div v-if="editingAccount" class="magpie-identity">
        <NTag type="info" :bordered="false">{{ credentialLabel(editingAccount) }}</NTag>
        <strong v-if="editingAccount.credential.accountId">{{ editingAccount.credential.accountId }}</strong>
        <span v-if="editingAccount.credential?.uid">UID {{ editingAccount.credential.uid }}</span>
        <span v-if="editingAccount.credential?.hint">····{{ editingAccount.credential.hint }}</span>
        <span>{{ authorizationInfo(editingAccount) }}</span>
        <span v-if="editingAccount.credential.refreshSupported">已保存刷新凭据</span>
        <NSpace v-if="selectedPlatform" align="center">
          <NButton size="small" round secondary :disabled="!editingAccount.enabled" :loading="checking" @click="checkAccount(editingAccount)">检测账号</NButton>
          <NButton size="small" round secondary type="primary" :disabled="checking" @click="startLogin(editingAccount.pluginKey, editingAccount.platform, editingAccount.id)">重新授权</NButton>
          <NSwitch v-model:value="accountEnabled" aria-label="启用账号" />启用账号
        </NSpace>
        <MagpieUsage :account="editingAccount" />
      </div>
    </template>
    <template v-else>
    <NFormItem label="凭证类型"><NSelect v-model:value="form.credentialKind" :options="credentialOptions" :disabled="!form.platform" placeholder="先选择平台" /></NFormItem>
    <p v-if="form.platform && !declaredKinds.length" class="field-help">平台未声明凭证类型，请按插件说明手动选择。</p>
    <NAlert v-if="editingAccountId" type="info" :bordered="false" class="account-edit-hint">当前凭证已回显，可直接修改后保存。</NAlert>
    <NFormItem v-if="form.credentialKind === 'apiKey'" label="API Key"><NInput v-model:value="form.apiKey" placeholder="请输入 API Key" /></NFormItem>
    <div v-else-if="form.credentialKind === 'basicAuth'" class="form-row"><NFormItem label="账号" class="grow"><NInput v-model:value="form.username" /></NFormItem><NFormItem label="密码" class="grow"><NInput v-model:value="form.password" /></NFormItem></div>
    <div v-else-if="form.credentialKind === 'oauth'" class="account-credential-grid"><NFormItem label="Access Token"><NInput v-model:value="form.accessToken" /></NFormItem><NFormItem label="Refresh Token"><NInput v-model:value="form.refreshToken" /></NFormItem><NFormItem label="ID Token"><NInput v-model:value="form.idToken" /></NFormItem><NFormItem label="Account ID"><NInput v-model:value="form.accountId" /></NFormItem></div>
    <NFormItem v-else-if="form.credentialKind === 'bearerToken'" label="Bearer Token"><NInput v-model:value="form.token" /></NFormItem>
    <NFormItem v-else-if="form.credentialKind === 'cookie'" label="Cookie"><NInput v-model:value="form.cookie" /></NFormItem>
    <NFormItem v-else-if="form.credentialKind === 'custom'" label="凭证 JSON"><NInput v-model:value="form.customJson" type="textarea" :autosize="{ minRows: 5, maxRows: 10 }" placeholder='{"token":"..."}' /></NFormItem>
    </template>
    <div class="modal-actions"><NButton @click="showModal = false">取消</NButton><NButton type="primary" :loading="saving" :disabled="!form.platform || (!magpieForm && !credentialOptions.length)" @click="save">{{ editingAccountId ? '保存修改' : magpieForm ? '前往登录' : '保存账号' }}</NButton></div>
  </NForm></NModal>
</template>

<style scoped>
:deep(.authorization-info) { display: block; margin-top: 5px; color: var(--muted); }
.magpie-identity { display: grid; justify-items: start; gap: 8px; padding: 16px; background: var(--surface-subtle); border-radius: 12px; overflow-wrap: anywhere; }
.magpie-identity span { color: var(--muted); font-size: 13px; }
.subscription-meta { margin-bottom: 14px; color: var(--muted); overflow-wrap: anywhere; font-size: 13px; }
.subscription-platforms { display: flex; flex-wrap: wrap; gap: 8px; margin-bottom: 18px; }
.account-batch-actions { flex: none; margin-bottom: 16px; }
</style>
