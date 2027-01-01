<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQueries, useQuery, useQueryClient } from '@tanstack/vue-query'
import { NAlert, NButton, NEmpty, NIcon, NInput, NModal, NPopconfirm, NSelect, NSpace, NSpin, NSwitch, NTag, useMessage } from 'naive-ui'
import {
  ChevronDownOutline, ChevronUpOutline, ExtensionPuzzleOutline, KeyOutline, LayersOutline,
  PeopleOutline, PersonOutline, RefreshOutline, WalletOutline,
} from '@vicons/ionicons5'
import { api, type Account, type MagpieCheckinProvider, type MagpieCheckinRecord, type MagpieUsage, type PluginDescriptor } from '@/services/api'
import {
  magpieAccountUsable, magpieTotalWindow, magpieUsageKey, magpieUsageLabel, magpieUsagePercent, magpieUsageText,
} from '@/services/magpieUsage'
import MagpieLogin from './MagpieLogin.vue'
import MagpieModelFilterModal from '@/components/MagpieModelFilterModal.vue'
import MagpieUsagePanel from '@/components/MagpieUsage.vue'

const props = defineProps<{ initialPlugin?: string }>()
const message = useMessage()
const queryClient = useQueryClient()
const pluginsQuery = useQuery({ queryKey: ['plugins'], queryFn: api.plugins })
const platformsQuery = useQuery({ queryKey: ['platforms'], queryFn: api.platforms })
const pluginOrderQuery = useQuery({ queryKey: ['plugin-order'], queryFn: api.pluginOrder, retry: false })
const checkinsQuery = useQuery({ queryKey: ['magpie-checkins'], queryFn: api.magpieCheckins, staleTime: 30_000, retry: false })
const modelFiltersQuery = useQuery({
  queryKey: ['magpie-model-filters'],
  queryFn: api.magpieModelFilters,
  staleTime: 30_000,
  retry: false,
})
const selectedPlugin = ref(props.initialPlugin ?? '')
const platformFilter = ref('')
const stateFilter = ref('')
const keyword = ref('')
const login = ref<{ id: string; platform?: string; accountId?: string } | null>(null)
const editingAccount = ref<Account | null>(null)
const editLabel = ref('')
const editEnabled = ref(true)
const savingEdit = ref(false)
const checking = ref(false)
const showUsageDetails = ref(false)
const usageOverrides = ref<Record<string, boolean>>({})
const checkinSaving = ref<Record<string, boolean>>({})
const checkinRunning = ref<Record<string, boolean>>({})
const showPublicLogin = ref(false)
const modelFilterPlugin = ref<string | null>(null)

const allPlugins = computed(() => pluginsQuery.data.value ?? [])
const pluginOrder = computed(() => pluginOrderQuery.data.value?.keys ?? [])
const subscriptions = computed(() => {
  const ranks = new Map(pluginOrder.value.map((key, index) => [key, index]))
  return allPlugins.value
    .filter(plugin => plugin.runtime === 'magpie' && plugin.hasProviders)
    .sort((left, right) => {
      const leftRank = ranks.get(left.pluginKey)
      const rightRank = ranks.get(right.pluginKey)
      if (leftRank !== undefined && rightRank !== undefined) return leftRank - rightRank
      if (leftRank !== undefined) return -1
      if (rightRank !== undefined) return 1
      return left.name.localeCompare(right.name, 'zh-CN')
    })
})
const subscriptionKeys = computed(() => subscriptions.value.map(plugin => plugin.pluginKey))
const allPlatforms = computed(() => platformsQuery.data.value ?? [])

async function fetchSubscriptionAccounts(pluginKey: string) {
  const pageSize = 100 as const
  const first = await api.accounts({ pluginKey, page: 1, pageSize })
  const items = [...first.items]
  for (let page = 2; page <= first.totalPages; page++) {
    const next = await api.accounts({ pluginKey, page, pageSize })
    items.push(...next.items)
  }
  return items
}

const accountQueries = useQueries({
  queries: computed(() => subscriptionKeys.value.map(pluginKey => ({
    queryKey: ['accounts', 'magpie-subscriptions', pluginKey],
    queryFn: () => fetchSubscriptionAccounts(pluginKey),
    retry: false,
  }))),
})
const accounts = computed(() => accountQueries.value.flatMap(query => query.data ?? []))
const accountsLoading = computed(() => accountQueries.value.some(query => query.isPending))
const accountsError = computed(() => accountQueries.value.some(query => query.isError))

const activePluginKeys = computed(() => new Set(subscriptions.value
  .filter(plugin => plugin.state === 'Active')
  .map(plugin => plugin.pluginKey)))
const checkinProviders = computed(() => {
  const ranks = new Map(pluginOrder.value.map((key, index) => [key, index]))
  return (checkinsQuery.data.value?.providers ?? [])
    .filter(row => activePluginKeys.value.has(row.pluginKey) && (!selectedPlugin.value || row.pluginKey === selectedPlugin.value))
    .sort((left, right) => {
      const order = (ranks.get(left.pluginKey) ?? 999) - (ranks.get(right.pluginKey) ?? 999)
      return order || left.name.localeCompare(right.name, 'zh-CN')
    })
})
const checkinToday = computed(() => checkinsQuery.data.value?.today ?? '')
const usageAccounts = computed(() => accounts.value
  .filter(account => magpieAccountUsable(account) && activePluginKeys.value.has(account.pluginKey)))
const usageQueries = useQueries({
  queries: computed(() => usageAccounts.value.map(account => ({
    queryKey: magpieUsageKey(account),
    queryFn: ({ signal }: { signal: AbortSignal }) => api.magpieUsage(account.pluginKey, account.platform, account.id, signal),
    staleTime: 60_000,
    retry: false,
  }))),
})
interface UsageView { data?: MagpieUsage; pending: boolean; fetching: boolean; failed: boolean; error: string }
const usageState = computed(() => {
  const state = new Map<string, UsageView>()
  usageAccounts.value.forEach((account, index) => {
    const query = usageQueries.value[index]
    if (!query) return
    const error = query.data?.error ||
      (query.error instanceof Error ? query.error.message : query.error ? '积分读取失败' : '')
    state.set(account.id, { data: query.data, pending: query.isPending, fetching: query.isFetching, failed: query.isError, error })
  })
  return state
})
const usageLoading = computed(() => usageAccounts.value.some(account => usageState.value.get(account.id)?.pending))
const usageFailedCount = computed(() => usageAccounts.value.filter(account => {
  const view = usageState.value.get(account.id)
  return Boolean(view && (view.failed || view.data?.error))
}).length)

interface UsageBucket { name: string; unit: string; used: number; limit: number; balance: number; accounts: number }
function summarizeUsage(usages: Array<MagpieUsage | undefined>): UsageBucket[] {
  const buckets = new Map<string, UsageBucket>()
  for (const usage of usages) {
    if (!usage || usage.error) continue
    const window = magpieTotalWindow(usage.windows)
    if (!window) continue
    const unit = window.unit || 'credits'
    const key = window.name + '|' + unit
    const bucket = buckets.get(key) ?? { name: window.name, unit, used: 0, limit: 0, balance: 0, accounts: 0 }
    if (window.limit > 0) {
      bucket.used += window.amount
      bucket.limit += window.limit
      bucket.accounts += 1
    } else if (window.balance != null) {
      bucket.balance += window.balance
      bucket.accounts += 1
    } else continue
    buckets.set(key, bucket)
  }
  return [...buckets.values()]
}
function formatUsageNumber(value: number) {
  return Number(value.toFixed(4)).toLocaleString('zh-CN', { maximumFractionDigits: 4 })
}
function usageUnit(unit: string) {
  return unit === 'credits' || !unit ? '积分' : unit
}
function bucketSummary(bucket: UsageBucket) {
  const label = bucket.name ? magpieUsageLabel(bucket.name) : ''
  const prefix = label && label !== '积分' ? `${label} · ` : ''
  if (bucket.limit > 0)
    return `${prefix}已用 ${formatUsageNumber(bucket.used)} / ${formatUsageNumber(bucket.limit)} ${usageUnit(bucket.unit)}`
  if (bucket.balance) return `${prefix}余额 ${formatUsageNumber(bucket.balance)} ${usageUnit(bucket.unit)}`
  return ''
}

const usageBuckets = computed(() =>
  summarizeUsage(usageAccounts.value.map(account => usageState.value.get(account.id)?.data)))
const allUsageText = computed(() =>
  usageBuckets.value.map(bucketSummary).filter(Boolean).join(' · ') || (usageLoading.value ? '积分读取中…' : '暂无积分'))
const primaryUsage = computed(() => usageBuckets.value[0] ?? null)
const primaryUsageValue = computed(() => {
  const bucket = primaryUsage.value
  if (!bucket) return ''
  if (bucket.limit > 0) return `${formatUsageNumber(bucket.used)} / ${formatUsageNumber(bucket.limit)}`
  if (bucket.balance) return formatUsageNumber(bucket.balance)
  return ''
})
const primaryUsageNote = computed(() => {
  const bucket = primaryUsage.value
  if (!bucket) return usageFailedCount.value ? `${usageFailedCount.value} 个账号积分不可用` : '暂无积分数据'
  const detail = bucket.limit > 0
    ? `剩余 ${formatUsageNumber(Math.max(0, bucket.limit - bucket.used))} ${usageUnit(bucket.unit)}`
    : `余额 ${formatUsageNumber(bucket.balance)} ${usageUnit(bucket.unit)}`
  const failure = usageFailedCount.value ? ` · ${usageFailedCount.value} 个账号积分不可用` : ''
  return `${detail} · ${bucket.accounts} 个账号${failure}`
})

const platformOptions = computed(() => {
  const names = new Set<string>()
  for (const platform of allPlatforms.value) {
    if (!selectedPlugin.value || platform.pluginKey === selectedPlugin.value) {
      if (subscriptionKeys.value.includes(platform.pluginKey)) names.add(platform.name)
    }
  }
  for (const account of accounts.value) {
    if (!selectedPlugin.value || account.pluginKey === selectedPlugin.value) names.add(account.platform)
  }
  return [{ label: '全部平台', value: '' }, ...[...names].sort().map(name => ({ label: platformDisplay(name), value: name }))]
})
const stateOptions = [
  { label: '全部状态', value: '' },
  { label: '已启用', value: 'enabled' },
  { label: '冷却中', value: 'cooling' },
  { label: '已停用', value: 'disabled' },
]
const enabledAccounts = computed(() => accounts.value.filter(account => accountStatus(account) === 'enabled').length)
const activeSubscriptions = computed(() => subscriptions.value.filter(plugin => plugin.state === 'Active').length)
const platformCount = computed(() => {
  const names = new Set<string>()
  for (const plugin of subscriptions.value)
    for (const name of subscriptionPlatformNames(plugin.pluginKey)) names.add(name)
  return names.size
})

const filteredAccounts = computed(() => {
  const ranks = new Map(subscriptions.value.map((plugin, index) => [plugin.pluginKey, index]))
  const search = keyword.value.trim().toLowerCase()
  return accounts.value
    .filter(account => {
      if (selectedPlugin.value && account.pluginKey !== selectedPlugin.value) return false
      if (platformFilter.value && account.platform !== platformFilter.value) return false
      if (stateFilter.value && accountStatus(account) !== stateFilter.value) return false
      if (!search) return true
      return [account.id, account.label, account.pluginKey, account.platform, platformDisplay(account.platform), pluginName(account.pluginKey)]
        .filter(Boolean).join(' ').toLowerCase().includes(search)
    })
    .sort((left, right) => {
      const order = (ranks.get(left.pluginKey) ?? 999) - (ranks.get(right.pluginKey) ?? 999)
      if (order !== 0) return order
      return left.platform.localeCompare(right.platform) ||
        (left.label ?? left.id).localeCompare(right.label ?? right.id, 'zh-CN')
    })
})
const refreshing = computed(() => pluginsQuery.isFetching.value || platformsQuery.isFetching.value ||
  checkinsQuery.isFetching.value || modelFiltersQuery.isFetching.value ||
  accountQueries.value.some(query => query.isFetching) ||
  usageQueries.value.some(query => query.isFetching))
const editModalOpen = computed({
  get: () => Boolean(editingAccount.value),
  set: value => { if (!value) editingAccount.value = null },
})
const publicLoginUrl = computed(() => new URL('/magpie-login', window.location.origin).toString())

function pluginOf(pluginKey: string) { return allPlugins.value.find(plugin => plugin.pluginKey === pluginKey) }
function pluginName(pluginKey: string) { return pluginOf(pluginKey)?.name ?? pluginKey }
function pluginVersion(pluginKey: string) { return pluginOf(pluginKey)?.version ?? '' }
function isPluginActive(pluginKey: string) { return pluginOf(pluginKey)?.state === 'Active' }
function pluginStateLabel(plugin: PluginDescriptor) {
  if (plugin.state === 'Active') return '运行中'
  if (plugin.state === 'Disabled') return '已禁用'
  return plugin.state === 'Draining' ? '正在停止' : '加载失败'
}
function pluginTagType(plugin: PluginDescriptor): 'success' | 'error' | 'default' {
  return plugin.state === 'Active' ? 'success' : plugin.state === 'Failed' ? 'error' : 'default'
}
function platformDisplay(name: string) {
  return allPlatforms.value.find(platform => platform.name === name)?.displayName ?? name
}
function subscriptionPlatformNames(pluginKey: string) {
  const configured = allPlatforms.value
    .filter(platform => platform.pluginKey === pluginKey)
    .map(platform => platform.name)
  if (configured.length) return [...new Set(configured)]
  return [...new Set(accounts.value.filter(account => account.pluginKey === pluginKey).map(account => account.platform))]
}
function accountsFor(pluginKey: string) { return accounts.value.filter(account => account.pluginKey === pluginKey) }
function subscriptionUsageText(pluginKey: string) {
  if (!isPluginActive(pluginKey)) return '插件未启用'
  const usages = accountsFor(pluginKey)
    .filter(magpieAccountUsable)
    .map(account => usageState.value.get(account.id)?.data)
  const text = summarizeUsage(usages).map(bucketSummary).filter(Boolean).join(' · ')
  return text || '暂无积分'
}
function modelFilterSummary(pluginKey: string) {
  const filters = Object.values(modelFiltersQuery.data.value?.[pluginKey] ?? {})
  if (!filters.length || filters.every(filter => filter.models.length === 0 && !filter.noModels)) return '全部模型'
  if (filters.every(filter => filter.noModels)) return '不输出模型'
  return `已选 ${filters.reduce((total, filter) => total + filter.models.length, 0)} 项`
}
function usageView(account: Account) { return usageState.value.get(account.id) }
function accountUsageText(account: Account) {
  if (!isPluginActive(account.pluginKey)) return '插件未启用'
  if (!magpieAccountUsable(account)) return '需要重新授权'
  const view = usageView(account)
  if (!view || view.pending) return '积分读取中…'
  if (view.error || view.data?.error) return view.error || view.data?.error || '积分不可用'
  const windows = view.data?.windows ?? []
  if (!windows.length) return '暂无积分'
  return windows.map(item => `${magpieUsageLabel(item.name)} ${magpieUsageText(item)}`).join(' · ')
}
function accountUsageError(account: Account) {
  const view = usageView(account)
  return Boolean(view && (view.failed || view.data?.error))
}
function accountUsageFetching(account: Account) { return Boolean(usageView(account)?.fetching) }
function accountUsageTotal(account: Account) {
  const view = usageView(account)
  if (!view || view.failed || view.data?.error || view.pending) return null
  return magpieTotalWindow(view.data?.windows ?? [])
}
function accountUsagePercent(account: Account) {
  const total = accountUsageTotal(account)
  return total && total.limit > 0 ? magpieUsagePercent(total) : null
}
function usageExpanded(accountId: string) {
  return usageOverrides.value[accountId] ?? showUsageDetails.value
}
function toggleUsageDetail(accountId: string) {
  usageOverrides.value = { ...usageOverrides.value, [accountId]: !usageExpanded(accountId) }
}
async function refreshUsage(account: Account) {
  await queryClient.refetchQueries({ queryKey: magpieUsageKey(account), exact: true })
}
function accountStatus(account: Account): 'enabled' | 'cooling' | 'disabled' {
  if (account.state === 'Cooling') return 'cooling'
  if (account.state === 'Disabled' || !account.enabled) return 'disabled'
  return 'enabled'
}
function checkinKey(row: MagpieCheckinProvider) { return row.pluginKey + ':' + row.provider }
function checkinOutcomeLabel(outcome: string) {
  const labels: Record<string, string> = {
    claimed: '已领取', done: '今日已签', ineligible: '不符合', inactive: '未开启', captcha: '需验证码', failed: '失败',
  }
  return labels[outcome] ?? (outcome || '未签到')
}
function checkinRecordFor(account: Account) {
  const row = (checkinsQuery.data.value?.providers ?? [])
    .find(item => item.pluginKey === account.pluginKey && item.provider === account.platform)
  return row?.accounts.find(item => item.accountId === account.id)?.record ?? null
}
function checkinSummaryText(row: MagpieCheckinProvider) {
  if (!row.accounts.length) return '无可用账号'
  const records = row.accounts
    .map(item => item.record)
    .filter((record): record is MagpieCheckinRecord => Boolean(record && record.day === checkinToday.value))
  if (!records.length) {
    const latest = row.accounts
      .map(item => item.record)
      .filter((record): record is MagpieCheckinRecord => Boolean(record && record.day))
      .sort((left, right) => (right.at || right.day).localeCompare(left.at || left.day))[0]
    return latest ? `上次：${latest.day} ${checkinOutcomeLabel(latest.outcome)}` : '今日未签到'
  }
  const claimed = records.filter(record => record.outcome === 'claimed').length
  const done = records.filter(record => record.outcome === 'done').length
  const failed = records.filter(record => record.outcome === 'failed').length
  const other = records.length - claimed - done - failed
  const credit = records
    .filter(record => record.outcome === 'claimed' || record.outcome === 'done')
    .reduce((sum, record) => sum + record.credit, 0)
  const parts = [
    claimed ? `已领取 ${claimed}` : '', done ? `已签 ${done}` : '',
    failed ? `失败 ${failed}` : '', other ? `其他 ${other}` : '',
  ].filter(Boolean)
  return `${parts.join(' · ') || '今日未签到'}${credit > 0 ? ` · +${formatUsageNumber(credit)} 积分` : ''}`
}
function checkinDetailText(row: MagpieCheckinProvider) {
  return row.accounts.map(account => {
    const record = account.record
    const state = account.enabled === false ? '（自动签到已关闭）' : ''
    if (!record || !record.day) return `${account.label}${state}：未签到`
    const credit = record.credit > 0 ? ` +${formatUsageNumber(record.credit)} 积分` : ''
    return `${account.label}${state}：${record.day} ${checkinOutcomeLabel(record.outcome)}${credit}`
  }).join('\n')
}
function accountCheckinText(account: Account) {
  const record = checkinRecordFor(account)
  if (!record || !record.day || record.day !== checkinToday.value) return ''
  const credit = record.credit > 0 ? ` +${formatUsageNumber(record.credit)}` : ''
  return `今日签到：${checkinOutcomeLabel(record.outcome)}${credit}`
}
function checkinBusy(map: Record<string, boolean>, key: string) { return Boolean(map[key]) }
async function toggleCheckin(row: MagpieCheckinProvider, value: boolean) {
  const key = checkinKey(row)
  if (checkinBusy(checkinSaving.value, key)) return
  checkinSaving.value = { ...checkinSaving.value, [key]: true }
  try {
    const enabled = await api.setMagpieCheckin(row.pluginKey, row.provider, value)
    message.success(enabled ? '已开启每日自动签到' : '已关闭每日自动签到')
    await queryClient.invalidateQueries({ queryKey: ['magpie-checkins'] })
  } catch (error) {
    message.error(error instanceof Error ? error.message : '保存签到设置失败')
  } finally {
    const next = { ...checkinSaving.value }
    delete next[key]
    checkinSaving.value = next
  }
}
async function runCheckin(row: MagpieCheckinProvider) {
  const key = checkinKey(row)
  if (checkinBusy(checkinRunning.value, key)) return
  checkinRunning.value = { ...checkinRunning.value, [key]: true }
  try {
    const result = await api.runMagpieCheckin(row.pluginKey, row.provider)
    const records = result.results.map(item => item.record)
    const claimed = records.filter(record => record.outcome === 'claimed').length
    const done = records.filter(record => record.outcome === 'done').length
    const failed = records.filter(record => record.outcome === 'failed').length
    if (!records.length) message.warning('没有可签到账号')
    else if (failed) message.warning(`签到完成：${claimed} 个已领取，${done} 个今日已签，${failed} 个失败`)
    else message.success(`签到完成：${claimed} 个已领取，${done} 个今日已签`)
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ['magpie-checkins'] }),
      queryClient.invalidateQueries({ queryKey: ['magpie-usage'] }),
    ])
  } catch (error) {
    message.error(error instanceof Error ? error.message : '签到失败')
  } finally {
    const next = { ...checkinRunning.value }
    delete next[key]
    checkinRunning.value = next
  }
}
function accountStateLabel(account: Account) {
  return { enabled: '已启用', cooling: '冷却', disabled: '已停用' }[accountStatus(account)]
}
function accountTagType(account: Account): 'success' | 'default' {
  return accountStatus(account) === 'enabled' ? 'success' : 'default'
}
function accountIcon(account: Account) {
  return account.credential?.authType === 'oauth' ? PersonOutline : KeyOutline
}
function credentialLabel(account: Account) {
  if (account.credential?.missing === 'true') return 'Magpie · 请重新登录'
  const type = account.credential?.authType
  if (type === 'oauth') return 'Magpie · OAuth'
  if (type === 'api') return 'Magpie · API Key'
  return 'Magpie · 待关联'
}
function authorizationInfo(account: Account) {
  if (account.credential.authType === 'signedOut' || account.credential.missing === 'true') return '需要重新授权'
  if (!account.expiresAt) return '已关联'
  const expires = new Date(account.expiresAt)
  const state = expires.getTime() > Date.now() ? '到期' : account.credential.refreshSupported ? '待刷新' : '已到期'
  return state + ' · ' + expires.toLocaleString()
}
function selectPlugin(pluginKey: string) {
  selectedPlugin.value = pluginKey
  platformFilter.value = ''
}
function openLogin(pluginKey: string, platform?: string, accountId?: string) {
  if (!pluginKey) return
  if (!isPluginActive(pluginKey)) { message.warning('请先启用该 Magpie 插件'); return }
  login.value = { id: pluginKey, platform, accountId }
}
async function copyPublicLoginUrl() {
  try {
    await navigator.clipboard.writeText(publicLoginUrl.value)
    message.success('已复制公开登录地址')
  } catch {
    const input = document.createElement('textarea')
    input.value = publicLoginUrl.value
    input.style.position = 'fixed'
    input.style.opacity = '0'
    document.body.appendChild(input)
    input.select()
    const copied = document.execCommand('copy')
    input.remove()
    if (copied) message.success('已复制公开登录地址')
    else message.warning('复制失败，请手动选择链接复制')
  }
}
function openPublicLogin() {
  window.open(publicLoginUrl.value, '_blank', 'noopener,noreferrer')
}
function openModelFilter(pluginKey: string) {
  if (!isPluginActive(pluginKey)) { message.warning('请先启用该 Magpie 插件'); return }
  modelFilterPlugin.value = pluginKey
}
async function onModelFilterSaved(pluginKey: string) {
  await Promise.all([
    queryClient.invalidateQueries({ queryKey: ['magpie-model-filters'] }),
    queryClient.invalidateQueries({ queryKey: ['magpie-model-filter', pluginKey] }),
    queryClient.invalidateQueries({ queryKey: ['model-plaza'] }),
  ])
}
function reauthorize(account: Account) {
  editingAccount.value = null
  openLogin(account.pluginKey, account.platform, account.id)
}
function onLinked(provider: string) {
  if (login.value?.id) selectedPlugin.value = login.value.id
  platformFilter.value = provider
  void queryClient.invalidateQueries({ queryKey: ['magpie-usage'] })
}
function openEdit(account: Account) {
  editingAccount.value = account
  editLabel.value = account.label ?? ''
  editEnabled.value = account.enabled
}
async function saveEdit() {
  const account = editingAccount.value
  if (!account) return
  if (!editLabel.value.trim()) { message.warning('请填写显示名称'); return }
  savingEdit.value = true
  try {
    await api.saveAccount(account.platform, {
      id: account.id,
      label: editLabel.value.trim(),
      ...(editEnabled.value === account.enabled ? {} : { enabled: editEnabled.value }),
    })
    await queryClient.invalidateQueries({ queryKey: ['accounts'] })
    editingAccount.value = null
    message.success('账号已更新')
  } catch (error) { message.error(error instanceof Error ? error.message : '保存失败') }
  finally { savingEdit.value = false }
}
async function checkAccount(account: Account) {
  checking.value = true
  try {
    const result = await api.checkAccount(account.id)
    if (result.valid) message.success('账号检测通过')
    else message.error('账号检测失败')
  } catch (error) { message.error(error instanceof Error ? error.message : '账号检测失败') }
  finally {
    checking.value = false
    await queryClient.invalidateQueries({ queryKey: ['accounts'] })
    if (editingAccount.value?.id === account.id) {
      const updated = accounts.value.find(row => row.id === account.id)
      if (updated) { editingAccount.value = updated; editEnabled.value = updated.enabled }
    }
  }
}
async function deleteAccount(account: Account) {
  try {
    await api.deleteAccount(account.id, account.pluginKey)
    await queryClient.invalidateQueries({ queryKey: ['accounts'] })
    message.success('账号已删除')
  } catch (error) { message.error(error instanceof Error ? error.message : '删除账号失败') }
}
function retryAccounts() { void queryClient.invalidateQueries({ queryKey: ['accounts'] }) }
async function refreshAll() {
  await Promise.all([
    pluginsQuery.refetch(), platformsQuery.refetch(), pluginOrderQuery.refetch(),
    checkinsQuery.refetch(), modelFiltersQuery.refetch(),
  ])
  await queryClient.invalidateQueries({ queryKey: ['accounts'] })
  await queryClient.invalidateQueries({ queryKey: ['magpie-usage'] })
}

watch(() => props.initialPlugin, value => {
  selectedPlugin.value = value ?? ''
})
watch([subscriptions, () => pluginsQuery.isSuccess.value], ([list, ready]) => {
  if (ready && selectedPlugin.value && !list.some(plugin => plugin.pluginKey === selectedPlugin.value))
    selectedPlugin.value = ''
})
watch(selectedPlugin, () => { platformFilter.value = '' })
watch(showUsageDetails, () => { usageOverrides.value = {} })
</script>

<template>
  <div class="magpie-subscriptions-page">
    <div class="plugin-manager-head">
      <div class="plugin-manager-headline">
        <div>
          <h2>Magpie 订阅管理</h2>
          <p>统一管理已安装 Magpie 订阅插件的平台、账号与积分。</p>
        </div>
        <div class="plugin-manager-actions">
          <NButton secondary @click="showPublicLogin = true">
            <template #icon><NIcon :component="KeyOutline" /></template>
            公开登录
          </NButton>
          <NButton secondary :loading="refreshing" @click="refreshAll">
            <template #icon><NIcon :component="RefreshOutline" /></template>
            刷新全部
          </NButton>
        </div>
      </div>
    </div>

    <div class="magpie-summary-grid">
      <div class="metric-card magpie-metric">
        <span class="magpie-metric-icon"><NIcon :component="ExtensionPuzzleOutline" /></span>
        <div class="magpie-metric-body">
          <span class="metric-label">订阅插件</span>
          <div class="metric-value">{{ subscriptions.length }}</div>
          <p class="metric-note">{{ activeSubscriptions }} 个运行中</p>
        </div>
      </div>
      <div class="metric-card magpie-metric">
        <span class="magpie-metric-icon"><NIcon :component="LayersOutline" /></span>
        <div class="magpie-metric-body">
          <span class="metric-label">平台</span>
          <div class="metric-value">{{ platformCount }}</div>
          <p class="metric-note">来自 {{ subscriptions.length }} 个订阅插件</p>
        </div>
      </div>
      <div class="metric-card magpie-metric">
        <span class="magpie-metric-icon"><NIcon :component="PeopleOutline" /></span>
        <div class="magpie-metric-body">
          <span class="metric-label">账号</span>
          <div class="metric-value">{{ accounts.length }}</div>
          <p class="metric-note">{{ enabledAccounts }} 个已启用</p>
        </div>
      </div>
      <div class="metric-card magpie-metric">
        <span class="magpie-metric-icon"><NIcon :component="WalletOutline" /></span>
        <div class="magpie-metric-body">
          <span class="metric-label">积分总览</span>
          <div v-if="usageLoading && !primaryUsage" class="metric-value is-loading">读取中…</div>
          <template v-else-if="primaryUsage">
            <div class="metric-value">
              {{ primaryUsageValue }}<small>{{ usageUnit(primaryUsage.unit) }}</small>
            </div>
            <p class="metric-note">{{ primaryUsageNote }}</p>
            <p v-if="usageBuckets.length > 1" class="metric-note">
              {{ usageBuckets.slice(1).map(bucket => bucketSummary(bucket)).join(' · ') }}
            </p>
          </template>
          <template v-else>
            <div class="metric-value">—</div>
            <p class="metric-note">{{ primaryUsageNote }}</p>
          </template>
        </div>
      </div>
    </div>

    <section class="magpie-subscriptions-section">
      <NSpin v-if="pluginsQuery.isPending.value" class="center-spin" />
      <NAlert v-else-if="pluginsQuery.isError.value" type="error">
        订阅插件读取失败 <NButton text @click="pluginsQuery.refetch()">重试</NButton>
      </NAlert>
      <NEmpty v-else-if="!subscriptions.length" description="尚未安装 Magpie 订阅插件" class="plugin-manager-empty">
        <template #extra><RouterLink to="/plugins" class="dashboard-link">前往插件管理</RouterLink></template>
      </NEmpty>
      <template v-else>
        <div class="magpie-section-heading">
          <div><h3>订阅插件</h3><p>点击订阅卡片筛选账号，账号与设置沿用统一的 Magpie 登录流程。</p></div>
        </div>
        <div class="magpie-subscription-grid">
          <div class="magpie-subscription-card" :class="{ active: !selectedPlugin }" role="button" tabindex="0" @click="selectPlugin('')" @keydown.enter="selectPlugin('')">
            <div class="magpie-subscription-top">
              <div class="magpie-subscription-title"><strong>全部订阅</strong><span>{{ subscriptionKeys.length }} 个插件</span></div>
              <NTag size="small" round>全部</NTag>
            </div>
            <div class="magpie-subscription-platforms"><NTag size="small" :bordered="false">统一视图</NTag></div>
            <div class="magpie-subscription-foot">
              <div class="magpie-subscription-count"><strong>{{ accounts.length }}</strong><span>个账号</span></div>
              <div class="magpie-subscription-credit" :title="allUsageText">{{ allUsageText }}</div>
            </div>
          </div>
          <div v-for="plugin in subscriptions" :key="plugin.pluginKey" class="magpie-subscription-card" :class="{ active: selectedPlugin === plugin.pluginKey }" role="button" tabindex="0" @click="selectPlugin(plugin.pluginKey)" @keydown.enter="selectPlugin(plugin.pluginKey)">
            <div class="magpie-subscription-top">
              <div class="magpie-subscription-title"><strong>{{ plugin.name }}</strong><span>{{ plugin.pluginKey }} · v{{ plugin.version }}</span></div>
              <NTag :type="pluginTagType(plugin)" size="small" round>{{ pluginStateLabel(plugin) }}</NTag>
            </div>
            <div class="magpie-subscription-platforms">
              <NTag v-for="name in subscriptionPlatformNames(plugin.pluginKey)" :key="name" size="small" :bordered="false">{{ platformDisplay(name) }}</NTag>
              <span v-if="!subscriptionPlatformNames(plugin.pluginKey).length" class="magpie-subscription-muted">暂无平台</span>
            </div>
            <div class="magpie-subscription-model-row">
              <span class="magpie-subscription-model-summary" :title="`输出模型：${modelFilterSummary(plugin.pluginKey)}`">
                输出模型：<strong>{{ modelFilterSummary(plugin.pluginKey) }}</strong>
              </span>
              <NButton
                size="small"
                secondary
                :disabled="plugin.state !== 'Active'"
                @click.stop="openModelFilter(plugin.pluginKey)"
              >
                输出模型
              </NButton>
            </div>
            <div class="magpie-subscription-foot">
              <div class="magpie-subscription-count"><strong>{{ accountsFor(plugin.pluginKey).length }}</strong><span>个账号</span></div>
              <div class="magpie-subscription-credit" :title="subscriptionUsageText(plugin.pluginKey)">{{ subscriptionUsageText(plugin.pluginKey) }}</div>
              <div class="magpie-subscription-actions">
                <NButton size="small" type="primary" secondary :disabled="plugin.state !== 'Active'" @click.stop="openLogin(plugin.pluginKey)">账号与设置</NButton>
              </div>
            </div>
          </div>
        </div>
      </template>
    </section>

    <section v-if="checkinProviders.length" class="magpie-checkin-section">
      <div class="magpie-section-heading">
        <div>
          <h3>每日签到</h3>
          <p>宿主每天按设置中的北京时间开始时间（默认 10:00）自动调用插件的 auth.checkin（手动签到不受限）；开关写入 settings.json 的 pluginCheckins（WorkBuddy 同步 workbuddyCheckin），账本写入 plugin-checkin.json。</p>
        </div>
      </div>
      <div class="magpie-checkin-list">
        <article v-for="row in checkinProviders" :key="checkinKey(row)" class="magpie-checkin-row">
          <div class="magpie-checkin-main">
            <strong :title="row.name || platformDisplay(row.provider)">{{ row.name || platformDisplay(row.provider) }}</strong>
            <span class="magpie-checkin-meta" :title="`${pluginName(row.pluginKey)} · ${row.accounts.length} 个账号`">{{ pluginName(row.pluginKey) }} · {{ row.accounts.length }} 个账号</span>
          </div>
          <div class="magpie-checkin-summary" :title="checkinDetailText(row)">{{ checkinSummaryText(row) }}</div>
          <div class="magpie-checkin-actions">
            <span class="magpie-checkin-label" title="每日自动签到">自动</span>
            <NSwitch size="small" :value="row.enabled" :loading="checkinBusy(checkinSaving, checkinKey(row))"
              :disabled="checkinBusy(checkinSaving, checkinKey(row))"
              :aria-label="`${row.name || platformDisplay(row.provider)} 每日自动签到`"
              @update:value="value => toggleCheckin(row, value)" />
            <NButton size="small" secondary :loading="checkinBusy(checkinRunning, checkinKey(row))"
              :disabled="!row.accounts.length || checkinBusy(checkinRunning, checkinKey(row))"
              @click="runCheckin(row)">立即签到</NButton>
          </div>
        </article>
      </div>
    </section>

    <section v-if="subscriptions.length" class="magpie-accounts-section">
      <div class="magpie-accounts-head">
        <div>
          <h3>{{ selectedPlugin ? pluginName(selectedPlugin) + ' 账号' : '全部订阅账号' }}</h3>
          <p>显示 {{ filteredAccounts.length }} / {{ accounts.length }} 个账号</p>
        </div>
        <div class="magpie-accounts-tools">
          <div class="magpie-accounts-filters">
            <NInput v-model:value="keyword" clearable placeholder="搜索账号、备注或平台" />
            <NSelect v-model:value="platformFilter" :options="platformOptions" />
            <NSelect v-model:value="stateFilter" :options="stateOptions" />
          </div>
          <NButton size="small" secondary class="magpie-usage-toggle" :class="{ 'is-active': showUsageDetails }" :aria-pressed="showUsageDetails" @click="showUsageDetails = !showUsageDetails">
            <template #icon><NIcon :component="showUsageDetails ? ChevronUpOutline : ChevronDownOutline" /></template>
            积分明细
          </NButton>
        </div>
      </div>
      <NAlert v-if="accountsError" type="error" class="magpie-accounts-alert">
        部分订阅账号读取失败 <NButton text @click="retryAccounts">重试</NButton>
      </NAlert>
      <NSpin v-if="accountsLoading && !accounts.length" class="center-spin" />
      <NEmpty v-else-if="!filteredAccounts.length" :description="accounts.length ? '没有匹配的账号，请调整筛选条件' : '暂无 Magpie 订阅账号，可通过订阅卡片的「账号与设置」登录'">
        <template #extra>
          <NButton v-if="selectedPlugin && isPluginActive(selectedPlugin)" type="primary" @click="openLogin(selectedPlugin)">账号与设置</NButton>
        </template>
      </NEmpty>
      <div v-else class="magpie-account-list">
        <div v-for="account in filteredAccounts" :key="account.pluginKey + ':' + account.id" class="magpie-account-row" :class="{ 'is-expanded': usageExpanded(account.id) }">
          <div class="magpie-account-main">
            <div class="magpie-account-identity">
              <span class="magpie-account-icon"><NIcon :component="accountIcon(account)" /></span>
              <div class="magpie-account-text">
                <div class="magpie-account-title">
                  <strong>{{ account.label || account.id.slice(0, 12) }}</strong>
                  <NTag size="small" round :type="accountTagType(account)">{{ accountStateLabel(account) }}</NTag>
                  <NTag size="small" :bordered="false">{{ platformDisplay(account.platform) }}</NTag>
                </div>
                <div class="magpie-account-meta">
                  {{ pluginName(account.pluginKey) }} · v{{ pluginVersion(account.pluginKey) }} · {{ credentialLabel(account) }} · {{ authorizationInfo(account) }}
                  <span v-if="account.credential.uid"> · UID {{ account.credential.uid }}</span>
                  <span v-if="account.credential.hint"> · ····{{ account.credential.hint }}</span>
                  <span v-if="accountCheckinText(account)"> · {{ accountCheckinText(account) }}</span>
                </div>
              </div>
            </div>
            <div class="magpie-account-usage" :title="accountUsageText(account)">
              <span class="magpie-account-usage-text" :class="{ 'is-error': accountUsageError(account) }">{{ accountUsageText(account) }}</span>
              <div v-if="accountUsagePercent(account) !== null" class="magpie-row-usage-bar" role="progressbar" aria-label="总积分" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="Math.round(accountUsagePercent(account) ?? 0)">
                <span :style="{ width: `${accountUsagePercent(account)}%` }" />
              </div>
            </div>
            <div class="magpie-account-actions">
              <NButton size="small" quaternary :loading="accountUsageFetching(account)" :disabled="!isPluginActive(account.pluginKey) || !magpieAccountUsable(account)" @click="refreshUsage(account)">
                <template #icon><NIcon :component="RefreshOutline" /></template>刷新
              </NButton>
              <NButton size="small" quaternary :disabled="!isPluginActive(account.pluginKey)" @click="reauthorize(account)">重新授权</NButton>
              <NButton size="small" quaternary @click="openEdit(account)">编辑</NButton>
              <NPopconfirm @positive-click="deleteAccount(account)">
                <template #trigger><NButton size="small" quaternary type="error">删除</NButton></template>
                确定删除“{{ account.label || account.id }}”吗？删除后无法恢复。
              </NPopconfirm>
              <NButton size="small" quaternary circle :aria-label="usageExpanded(account.id) ? '收起积分明细' : '展开积分明细'" :title="usageExpanded(account.id) ? '收起积分明细' : '展开积分明细'" @click="toggleUsageDetail(account.id)">
                <template #icon><NIcon :component="usageExpanded(account.id) ? ChevronUpOutline : ChevronDownOutline" /></template>
              </NButton>
            </div>
          </div>
          <div v-if="usageExpanded(account.id)" class="magpie-account-detail">
            <p v-if="!isPluginActive(account.pluginKey)" class="magpie-account-disabled">插件未启用，启用后才能重新授权或刷新积分。</p>
            <MagpieUsagePanel v-else :account="account" />
          </div>
        </div>
      </div>
    </section>

    <MagpieLogin v-if="login" :id="login.id" :initial-platform="login.platform" :account-id="login.accountId" @linked="onLinked" @close="login = null" />
    <MagpieModelFilterModal
      v-if="modelFilterPlugin"
      :show="Boolean(modelFilterPlugin)"
      :plugin-key="modelFilterPlugin ?? ''"
      :plugin-name="pluginName(modelFilterPlugin ?? '')"
      @update:show="show => { if (!show) modelFilterPlugin = null }"
      @saved="onModelFilterSaved(modelFilterPlugin ?? '')"
    />
    <NModal v-model:show="showPublicLogin" preset="card" title="公开登录页" style="width: min(520px, calc(100vw - 32px))">
      <div class="plugin-subscribe-form">
        <p class="magpie-public-description">任何能访问 Router2API 的人都可以打开此页面，选择已启用的 Magpie 平台完成登录。登录成功后会显示账号名称并保存到订阅管理，公开页面不展示其他账号、凭据或积分信息。</p>
        <label>公开登录地址</label>
        <div class="magpie-public-link-row">
          <NInput :value="publicLoginUrl" readonly />
          <NButton type="primary" @click="copyPublicLoginUrl">复制</NButton>
        </div>
        <p class="magpie-public-note">固定地址，无令牌、不过期。请使用其他人可以访问的 Router2API 地址打开。</p>
        <div class="modal-actions">
          <NButton @click="showPublicLogin = false">关闭</NButton>
          <NButton type="primary" @click="openPublicLogin">打开页面</NButton>
        </div>
      </div>
    </NModal>
    <NModal v-model:show="editModalOpen" preset="card" title="编辑 Magpie 账号" style="width: min(520px, calc(100vw - 32px))">
      <div v-if="editingAccount" class="plugin-subscribe-form">
        <div class="magpie-identity">
          <NTag type="info" :bordered="false">{{ credentialLabel(editingAccount) }}</NTag>
          <strong v-if="editingAccount.credential.accountId">{{ editingAccount.credential.accountId }}</strong>
          <span v-if="editingAccount.credential.uid">UID {{ editingAccount.credential.uid }}</span>
          <span v-if="editingAccount.credential.hint">····{{ editingAccount.credential.hint }}</span>
          <span>{{ authorizationInfo(editingAccount) }}</span>
          <NSpace align="center">
            <NButton size="small" round secondary :disabled="!editingAccount.enabled" :loading="checking" @click="checkAccount(editingAccount)">检测账号</NButton>
            <NButton size="small" round secondary type="primary" :disabled="checking || !isPluginActive(editingAccount.pluginKey)" @click="reauthorize(editingAccount)">重新授权</NButton>
            <NSwitch v-model:value="editEnabled" aria-label="启用账号" />启用账号
          </NSpace>
        </div>
        <label for="magpie-account-label">显示名称</label>
        <NInput id="magpie-account-label" v-model:value="editLabel" :maxlength="128" :input-props="{ 'aria-label': '显示名称' }" />
        <MagpieUsagePanel v-if="isPluginActive(editingAccount.pluginKey)" :account="editingAccount" />
        <div class="modal-actions">
          <NButton @click="editingAccount = null">取消</NButton>
          <NButton type="primary" :loading="savingEdit" @click="saveEdit">保存修改</NButton>
        </div>
      </div>
    </NModal>
  </div>
</template>

<style scoped>
.magpie-subscriptions-page { display: grid; gap: 16px; min-width: 0; }
.magpie-summary-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; }
.magpie-metric.metric-card { display: flex; align-items: flex-start; gap: 12px; min-width: 0; min-height: 0; padding: 12px 14px; border: 1px solid var(--border); border-radius: 12px; background: var(--surface); }
.magpie-metric-icon { display: grid; place-items: center; flex: none; width: 32px; height: 32px; border: 1px solid var(--border); border-radius: 10px; background: var(--surface-subtle); color: var(--text-secondary); font-size: 16px; }
.magpie-metric-body { display: grid; gap: 3px; min-width: 0; }
.magpie-metric .metric-label { color: var(--muted); font-size: 12px; }
.magpie-metric .metric-value { display: flex; align-items: baseline; gap: 5px; margin: 0; font-size: 22px; font-weight: 650; letter-spacing: -.03em; font-variant-numeric: tabular-nums; overflow-wrap: anywhere; }
.magpie-metric .metric-value small { color: var(--muted); font-size: 12px; font-weight: 500; }
.magpie-metric .metric-value.is-loading { color: var(--muted); font-size: 15px; font-weight: 500; }
.magpie-metric .metric-note { margin: 0; color: var(--muted); font-size: 11px; line-height: 1.5; overflow-wrap: anywhere; }
.magpie-section-heading, .magpie-accounts-head { display: flex; align-items: flex-end; justify-content: space-between; gap: 16px; margin-bottom: 10px; }
.magpie-section-heading h3, .magpie-accounts-head h3 { margin: 0 0 3px; color: var(--text); font-size: 16px; }
.magpie-section-heading p, .magpie-accounts-head p { margin: 0; color: var(--muted); font-size: 12px; }
.magpie-subscription-grid { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 10px; }
.magpie-subscription-card { display: grid; gap: 8px; min-width: 0; padding: 12px 14px; border: 1px solid var(--border); border-radius: 12px; background: var(--surface); cursor: pointer; transition: border-color 160ms ease, box-shadow 160ms ease, background-color 160ms ease; }
.magpie-subscription-card:hover { border-color: var(--card-hover-border); box-shadow: 0 3px 12px rgba(16, 24, 40, .04); }
.magpie-subscription-card:focus-visible { outline: 2px solid var(--focus-border); outline-offset: 2px; }
.magpie-subscription-card.active { border-color: var(--primary); background: var(--primary-soft); }
.magpie-subscription-top { display: flex; align-items: flex-start; justify-content: space-between; gap: 10px; }
.magpie-subscription-title { display: grid; gap: 2px; min-width: 0; }
.magpie-subscription-title strong { font-size: 14px; overflow-wrap: anywhere; }
.magpie-subscription-title span { color: var(--muted); font: 11px ui-monospace, SFMono-Regular, Consolas, monospace; overflow-wrap: anywhere; }
.magpie-subscription-platforms { display: flex; flex-wrap: wrap; gap: 4px; min-height: 0; }
.magpie-subscription-muted { color: var(--muted); font-size: 12px; }
.magpie-subscription-model-row { display: flex; align-items: center; justify-content: space-between; gap: 8px; min-width: 0; padding: 6px 8px; border: 1px solid var(--border-subtle); border-radius: 8px; background: var(--surface-subtle); }
.magpie-subscription-model-summary { min-width: 0; overflow: hidden; color: var(--muted); font-size: 11.5px; text-overflow: ellipsis; white-space: nowrap; }
.magpie-subscription-model-summary strong { margin-left: 2px; color: var(--text); font-weight: 600; }
.magpie-subscription-model-row .n-button { flex: none; }
.magpie-subscription-foot { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; min-width: 0; padding-top: 8px; border-top: 1px solid var(--border-subtle); }
.magpie-subscription-count { display: flex; align-items: baseline; gap: 4px; flex: none; color: var(--muted); font-size: 12px; }
.magpie-subscription-count strong { color: var(--text); font-size: 14px; font-variant-numeric: tabular-nums; }
.magpie-subscription-credit { flex: 1; min-width: 64px; overflow: hidden; color: var(--text-secondary); font-size: 12px; text-align: right; text-overflow: ellipsis; white-space: nowrap; font-variant-numeric: tabular-nums; }
.magpie-subscription-actions { display: flex; flex: none; align-items: center; gap: 4px; margin-left: auto; }
.magpie-subscription-foot .n-button { flex: none; }
.magpie-accounts-tools { display: flex; flex-wrap: wrap; align-items: center; justify-content: flex-end; gap: 8px; }
.magpie-accounts-filters { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.magpie-accounts-filters .n-input { width: 220px; }
.magpie-accounts-filters .n-select { width: 160px; }
.magpie-usage-toggle.is-active { box-shadow: inset 0 0 0 1px var(--border); background: var(--surface-subtle); }
.magpie-accounts-alert { margin-bottom: 10px; }
.magpie-account-list { overflow: hidden; border: 1px solid var(--border); border-radius: 12px; background: var(--surface); }
.magpie-account-row { min-width: 0; }
.magpie-account-row + .magpie-account-row { border-top: 1px solid var(--border-subtle); }
.magpie-account-row.is-expanded { background: var(--surface-subtle); }
.magpie-account-main { display: grid; grid-template-columns: minmax(0, 1.3fr) minmax(200px, .9fr) auto; grid-template-areas: "identity usage actions"; align-items: center; gap: 14px; padding: 11px 14px; }
.magpie-account-identity { display: flex; align-items: center; gap: 10px; min-width: 0; grid-area: identity; }
.magpie-account-icon { display: grid; place-items: center; flex: none; width: 32px; height: 32px; border: 1px solid var(--border); border-radius: 9px; background: var(--surface-subtle); color: var(--text-secondary); font-size: 16px; }
.magpie-account-text { display: grid; gap: 2px; min-width: 0; }
.magpie-account-title { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; min-width: 0; }
.magpie-account-title strong { font-size: 14px; overflow-wrap: anywhere; }
.magpie-account-meta { color: var(--muted); font-size: 11px; line-height: 1.5; overflow-wrap: anywhere; }
.magpie-account-usage { display: grid; gap: 5px; min-width: 0; grid-area: usage; }
.magpie-account-usage-text { overflow: hidden; color: var(--text-secondary); font-size: 12px; font-variant-numeric: tabular-nums; text-overflow: ellipsis; white-space: nowrap; }
.magpie-account-usage-text.is-error { color: var(--danger); }
.magpie-row-usage-bar { height: 4px; overflow: hidden; border-radius: 999px; background: var(--border-subtle); }
.magpie-row-usage-bar span { display: block; height: 100%; border-radius: inherit; background: var(--text-secondary); transition: width 180ms ease; }
.magpie-account-actions { display: flex; align-items: center; gap: 2px; grid-area: actions; white-space: nowrap; }
.magpie-account-detail { padding: 0 14px 12px 56px; }
.magpie-account-disabled { margin: 0; padding: 8px 10px; border-radius: 8px; background: var(--surface); color: var(--muted); font-size: 12px; }
.magpie-identity { display: grid; justify-items: start; gap: 8px; padding: 16px; background: var(--surface-subtle); border-radius: 12px; overflow-wrap: anywhere; }
.magpie-identity span { color: var(--muted); font-size: 13px; }
.magpie-public-description { margin: 0; color: var(--text-secondary); font-size: 13px; line-height: 1.65; }
.magpie-public-link-row { display: flex; align-items: center; gap: 8px; min-width: 0; }
.magpie-public-link-row .n-input { flex: 1; min-width: 0; }
.magpie-public-note { margin: 0; color: var(--muted); font-size: 12px; line-height: 1.6; overflow-wrap: anywhere; }
.magpie-checkin-section { display: grid; gap: 8px; min-width: 0; }
.magpie-checkin-list { display: grid; grid-template-columns: repeat(auto-fill, minmax(min(100%, 380px), 1fr)); gap: 8px; min-width: 0; }
.magpie-checkin-row { display: grid; grid-template-columns: minmax(0, 1fr) auto auto; grid-template-areas: "main summary actions"; align-items: center; gap: 10px; min-width: 0; padding: 7px 10px; border: 1px solid var(--border); border-radius: 10px; background: var(--surface); }
.magpie-checkin-main { display: grid; grid-area: main; gap: 1px; min-width: 0; }
.magpie-checkin-main strong { overflow: hidden; font-size: 12.5px; text-overflow: ellipsis; white-space: nowrap; }
.magpie-checkin-meta { overflow: hidden; color: var(--muted); font-size: 11px; text-overflow: ellipsis; white-space: nowrap; }
.magpie-checkin-summary { grid-area: summary; min-width: 0; overflow: hidden; color: var(--text-secondary); font-size: 11.5px; text-align: right; text-overflow: ellipsis; white-space: nowrap; font-variant-numeric: tabular-nums; }
.magpie-checkin-actions { display: flex; grid-area: actions; align-items: center; gap: 6px; white-space: nowrap; }
.magpie-checkin-label { color: var(--muted); font-size: 11px; }
@media (max-width: 1180px) {
  .magpie-summary-grid, .magpie-subscription-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .magpie-account-main { grid-template-columns: minmax(0, 1fr) auto; grid-template-areas: "identity actions" "usage usage"; row-gap: 8px; }
}
@media (max-width: 980px) {
  .magpie-section-heading, .magpie-accounts-head { align-items: flex-start; flex-direction: column; }
  .magpie-accounts-tools { justify-content: flex-start; }
}
@media (max-width: 700px) {
  .magpie-checkin-row { grid-template-columns: minmax(0, 1fr) auto; grid-template-areas: "main actions" "summary summary"; gap: 4px 10px; }
  .magpie-checkin-summary { text-align: left; }
  .magpie-summary-grid, .magpie-subscription-grid { grid-template-columns: 1fr; }
  .magpie-account-main { grid-template-columns: 1fr; grid-template-areas: "identity" "usage" "actions"; }
  .magpie-account-actions { flex-wrap: wrap; }
  .magpie-account-detail { padding: 0 12px 12px; }
  .magpie-accounts-tools, .magpie-accounts-filters { width: 100%; }
  .magpie-accounts-filters .n-input, .magpie-accounts-filters .n-select { width: 100%; }
}
</style>
