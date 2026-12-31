<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { NAlert, NButton, NCard, NCheckbox, NEmpty, NIcon, NInput, NModal, NPagination, NSelect, NSpin, NTag, useMessage } from 'naive-ui'
import { AddOutline, OptionsOutline, RefreshOutline, SearchOutline } from '@vicons/ionicons5'
import { api, type MagpieListing, type MagpieSources, type PluginDescriptor } from '@/services/api'
import MagpieSourceManager from './MagpieSources.vue'
import { pluginEntryLink } from '@/services/magpiePlugins'
import { useMagpieCatalog } from './useMagpieCatalog'

const props = defineProps<{ plugins: PluginDescriptor[]; catalog: MagpieSources }>()
const emit = defineEmits<{ installed: []; login: [id: string] }>()
const message = useMessage()
const search = ref('')
const category = ref('all')
const selected = ref('all')
const onlyNew = ref(false)
const managing = ref(false)
const categories = { all: '全部', provider: '订阅', middleware: '中间件', privacy: '隐私', agent: 'Agent', tools: '工具', page: '页面' }
const sorts = [{ label: '最热', value: 'hot' }, { label: '最多喜欢', value: 'liked' }, { label: '名称', value: 'name' }]
const sort = ref('hot')
const sourceOptions = computed(() => [{ label: '全部来源', value: 'all' }, ...props.catalog.sources.map(s => ({ label: s.name, value: s.id }))])
const { feeds, queries, stats, loading, entries: catalogEntries, refresh } = useMagpieCatalog(() => props.catalog, () => props.plugins)
const installed = computed(() => new Map(props.plugins.map(p => [p.pluginKey, p])))
const matches = computed(() => {
  const term = search.value.trim().toLowerCase()
  return catalogEntries.value.filter(({ item, source, plugin }) =>
    (selected.value === 'all' || selected.value === source.id) && (!onlyNew.value || !plugin) &&
    (!term || [item.name, item.package, item.repository ?? '', item.description, ...item.providers].some(value => value.toLowerCase().includes(term))))
})
const counts = computed(() => {
  const totals: Record<string, number> = { all: matches.value.length }
  for (const { item } of matches.value) totals[item.kind] = (totals[item.kind] ?? 0) + 1
  return totals
})
const collator = new Intl.Collator('zh-CN', { numeric: true })
const entries = computed(() => matches.value.filter(({ item }) => category.value === 'all' || item.kind === category.value)
  .sort((a, b) => {
    if (sort.value === 'liked' && a.likes !== b.likes) return b.likes - a.likes
    if (sort.value !== 'name') {
      const hot = b.users - a.users || (b.item.stars ?? 0) - (a.item.stars ?? 0)
      if (hot) return hot
    }
    return collator.compare(a.item.name, b.item.name)
  }))
const page = ref(1)
const pageSize = 24
watch([search, selected, onlyNew, category, sort], () => { page.value = 1 })
watch(entries, list => { page.value = Math.min(page.value, Math.max(1, Math.ceil(list.length / pageSize))) })
const visible = computed(() => entries.value.slice((page.value - 1) * pageSize, page.value * pageSize))

const open = ref(false)
const direct = ref(false)
const sourceId = ref('npm')
const spec = ref('')
const preview = ref<MagpieListing | null>(null)
const busy = ref(false)
const error = ref('')
const sourceName = computed(() => props.catalog.sources.find(s => s.id === sourceId.value)?.name)
const previous = computed(() => preview.value && installed.value.get(preview.value.id))
const origin = computed(() => previous.value && props.catalog.installations[previous.value.pluginKey])
const replacing = computed(() => !!previous.value && (origin.value?.source !== sourceId.value || origin.value?.spec !== spec.value))

function start(source: string, item?: MagpieListing) {
  direct.value = !item
  sourceId.value = source
  spec.value = item?.repository ?? item?.package ?? ''
  error.value = ''
  preview.value = item?.revision ? item : null
  open.value = true
  if (item && !preview.value) void resolve(source === 'npm' ? undefined : item.version)
}
async function resolve(version?: string) {
  busy.value = true
  error.value = ''
  try {
    const item = await api.resolveMagpie({ source: sourceId.value, spec: spec.value.trim(), version })
    if (sourceId.value !== 'github') spec.value = item.package
    preview.value = item
  } catch (e) { error.value = e instanceof Error ? e.message : '无法读取发行信息' }
  finally { busy.value = false }
}
async function install() {
  const item = preview.value
  if (!item || item.unsupported || busy.value) return
  busy.value = true
  error.value = ''
  try {
    const plugin = await api.installMagpie({ source: sourceId.value, spec: spec.value, version: item.version, revision: item.revision, replace: replacing.value })
    emit('installed')
    open.value = false
    const status = plugin.state === 'Disabled' ? '已更新，当前已禁用' : item.pageOnly && !item.requiresBackend ? '已安装入口页' : '已安装'
    message.success(item.name + ' v' + plugin.version + ' ' + status)
  } catch (e) { error.value = e instanceof Error ? e.message : '安装失败' }
  finally { busy.value = false }
}
</script>

<template>
  <section aria-label="Magpie 市场">
    <div class="plugin-update-toolbar">
      <div class="market-filter">
        <NInput v-model:value="search" clearable placeholder="搜索插件、平台或功能" :input-props="{ 'aria-label': '搜索 Magpie 插件' }">
          <template #prefix><NIcon :component="SearchOutline" /></template>
        </NInput>
      </div>
      <div>
        <NButton secondary @click="managing = true"><template #icon><NIcon :component="OptionsOutline" /></template>管理来源</NButton>
        <NButton secondary @click="start('github')">从 GitHub 安装</NButton>
        <NButton type="primary" @click="start('npm')"><template #icon><NIcon :component="AddOutline" /></template>从 npm 安装</NButton>
      </div>
    </div>
    <div class="market-kinds" role="group" aria-label="插件类型">
      <button v-for="(label, kind) in categories" :key="kind" type="button" :aria-pressed="category === kind" @click="category = kind">
        {{ label }} <span>{{ counts[kind] ?? 0 }}</span>
      </button>
    </div>
    <div class="plugin-update-toolbar">
      <div>
        <NSelect v-model:value="selected" :options="sourceOptions" aria-label="市场来源" style="width: 185px" />
        <NSelect v-model:value="sort" :options="sorts" aria-label="排序" style="width: 112px" />
        <NCheckbox v-model:checked="onlyNew">只看未安装</NCheckbox>
        <NButton text :loading="loading" @click="refresh">
          <template #icon><NIcon :component="RefreshOutline" /></template>刷新市场
        </NButton>
      </div>
      <NPagination v-if="entries.length > pageSize" v-model:page="page" :item-count="entries.length" :page-size="pageSize" :page-slot="5" size="small" />
    </div>
    <template v-for="(query, i) in queries" :key="feeds[i]?.id">
      <NAlert v-if="query.isError" type="warning" class="source-error">{{ feeds[i]?.name }} · {{ query.error?.message }} <NButton text @click="query.refetch()">重试</NButton></NAlert>
    </template>
    <NAlert v-if="stats.isError.value" type="warning" class="source-error">热度数据加载失败 · {{ stats.error.value?.message }} <NButton text @click="stats.refetch()">重试</NButton></NAlert>
    <NSpin v-if="loading && !entries.length" class="center-spin" />
    <NEmpty v-else-if="!entries.length" description="没有匹配的插件" class="plugin-manager-empty" />
    <div v-else class="plugin-card-grid">
      <NCard v-for="{ item, source, key, plugin, sameSource, users, likes } in visible" :key="key" :bordered="false" class="plugin-card market-card" content-style="display:flex;flex-direction:column">
        <div class="plugin-card-head">
          <h3>{{ item.name }}</h3>
          <NTag :type="source.id === 'community' ? 'success' : 'default'" :bordered="false" size="small">{{ source.name }}</NTag>
        </div>
        <div class="plugin-card-source">{{ item.repository ?? item.package }} <template v-if="item.version">· v{{ item.version }}</template></div>
        <p class="plugin-card-description">{{ item.description }}</p>
        <div class="plugin-card-buttons">
          <NTag type="info" :bordered="false" size="small">{{ categories[item.kind] }}</NTag>
          <NTag v-for="provider in item.providers" :key="provider" :bordered="false" size="small">{{ provider }}</NTag>
        </div>
        <div class="plugin-card-footer">
          <template v-if="plugin?.state === 'Active' && sameSource">
            <RouterLink v-if="plugin.hasMainPage" class="dashboard-link" :to="pluginEntryLink(plugin).to">{{ pluginEntryLink(plugin).label }}</RouterLink>
            <NButton v-else text @click="emit('login', plugin.pluginKey)">账号与设置</NButton>
          </template>
          <span v-else-if="!item.unsupported && (users || likes)" class="plugin-card-muted">{{ users.toLocaleString() }} 台设备使用 · {{ likes }} 喜欢</span>
          <span v-if="item.unsupported" class="plugin-card-muted">{{ item.unsupported }}</span>
          <span v-else-if="sameSource && plugin && plugin.version === item.version" class="plugin-card-muted">已安装 v{{ plugin.version }}</span>
          <NButton v-else :type="plugin ? 'default' : 'primary'" size="small" @click="start(source.id, item)">
            {{ plugin ? (sameSource ? '检查更新' : '更换来源') : '安装' }}
          </NButton>
        </div>
      </NCard>
    </div>
    <MagpieSourceManager v-if="managing" :sources="catalog.sources" @select="selected = $event" @close="managing = false" />
    <NModal v-model:show="open" preset="card" :title="'从 ' + sourceName + ' 安装'" :closable="!busy" :mask-closable="!busy" :close-on-esc="!busy" style="width:min(500px, calc(100vw - 32px))">
      <div class="plugin-subscribe-form">
        <template v-if="direct && !preview">
          <label>{{ sourceId === 'npm' ? 'npm 包名，可指定版本' : 'GitHub 仓库地址' }}</label>
          <NInput v-model:value="spec" :disabled="busy" :placeholder="sourceId === 'npm' ? '@scope/package@1.0.0 或 package' : 'owner/repo 或 https://github.com/owner/repo'" @keyup.enter="!busy && spec.trim() && resolve()" />
        </template>
        <template v-if="preview">
          <strong>{{ preview.package }} · v{{ preview.version }}</strong>
          <small v-if="sourceId === 'github'">{{ spec }} · {{ preview.revision.slice(0, 12) }}</small>
          <div>{{ preview.description }}</div>
          <NAlert v-if="preview.unsupported" type="error">{{ preview.unsupported }}</NAlert>
          <NAlert v-else-if="preview.kind === 'page'" :type="preview.pageOnly || preview.requiresBackend ? 'warning' : 'info'">
            <template v-if="preview.pageOnly && preview.requiresBackend">独立看板插件。安装后由宿主启动插件后台，可在当前页面通过 Router2API 查看看板。</template>
            <template v-else-if="preview.pageOnly">仅安装看板入口页。可以在浏览器中填写看板地址，或在服务端配置管理员只读转发。看板服务由外部管理。</template>
            <template v-else>页面在浏览器沙箱运行，可保存本地偏好。</template>
            <template v-if="preview.readsUsage">允许读取宿主用量统计或平台列表。</template>
          </NAlert>
          <NAlert v-else type="warning">提供方将使用宿主系统权限并共享 Magpie 登录数据。仅安装可信且已包含依赖的插件。</NAlert>
          <NAlert v-if="previous" type="warning">将覆盖 {{ origin?.name ?? '本地或订阅仓库' }} 的 v{{ previous.version }}，{{ replacing ? '来源将变更为 ' + sourceName : '来源相同' }}。</NAlert>
        </template>
        <NSpin v-else-if="busy" />
        <NAlert v-if="error" type="error">{{ error }}</NAlert>
        <div class="modal-actions">
          <NButton :disabled="busy" @click="open = false">取消</NButton>
          <NButton v-if="preview" type="primary" :loading="busy" :disabled="!!preview.unsupported" @click="install">{{ previous ? '确认覆盖' : preview.pageOnly && !preview.requiresBackend ? '仅安装入口页' : '确认安装' }}</NButton>
          <NButton v-else-if="direct" type="primary" :loading="busy" :disabled="!spec.trim()" @click="resolve()">读取插件信息</NButton>
        </div>
      </div>
    </NModal>
  </section>
</template>

<style scoped>
.market-kinds { display: flex; flex-wrap: wrap; gap: 5px; padding: 5px; margin-bottom: 16px; background: var(--surface-subtle); border: 1px solid var(--border); border-radius: 14px; }
.market-kinds button { display: inline-flex; align-items: center; justify-content: center; gap: 8px; padding: 9px 13px; border: none; border-radius: 10px; color: var(--text-secondary); font: inherit; font-weight: 550; background: transparent; cursor: pointer; }
.market-kinds button:hover { background: var(--surface); color: var(--text); }
.market-kinds button[aria-pressed=true] { background: var(--primary); color: var(--surface); }
.market-kinds span { font-size: 12px; font-variant-numeric: tabular-nums; opacity: .8; }
@media (max-width: 700px) {
  .market-kinds button { padding: 7px 8px; gap: 5px; font-size: 13px; }
  .plugin-update-toolbar > div { max-width: 100%; }
}
.market-card h3 { margin: 0; overflow-wrap: anywhere; }
.plugin-update-toolbar > .market-filter { flex: 1 1 340px; flex-wrap: nowrap; max-width: 480px; }
.market-card .plugin-card-source { margin: 5px 0 12px; overflow-wrap: anywhere; }
.market-card .plugin-card-description { flex: 1; display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 3; overflow: hidden; }
.market-card :deep(.n-tag__content) { max-width: 132px; overflow: hidden; text-overflow: ellipsis; }
.market-card :deep(.n-button), .plugin-update-toolbar :deep(.n-button:not(.n-button--text-type)) { border-radius: 9px; padding-inline: 14px; height: 34px; }
.market-card { border-radius: 14px; }
.market-card:hover { border-color: var(--hover-border); box-shadow: 0 6px 20px -12px #0002; }
.source-error { margin-bottom: 12px; }
.market-card .plugin-card-footer { justify-content: flex-end; }
.market-card .plugin-card-footer > :first-child:not(:only-child) { margin-right: auto; }
</style>
