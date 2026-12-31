import { computed, toValue, type MaybeRefOrGetter } from 'vue'
import { useQueries, useQuery } from '@tanstack/vue-query'
import { api, type MagpieListing, type MagpieSource, type MagpieSources, type PluginDescriptor } from '@/services/api'

export interface MagpieCatalogEntry {
  item: MagpieListing
  source: MagpieSource
  key: string
  plugin?: PluginDescriptor
  sameSource: boolean
  users: number
  likes: number
}

export function useMagpieCatalog(
  catalog: MaybeRefOrGetter<MagpieSources | undefined>,
  plugins: MaybeRefOrGetter<PluginDescriptor[]>,
) {
  // npm 和 GitHub 共用同一份第三方目录，各条记录单独指定安装方式。
  const feeds = computed(() => {
    const value = toValue(catalog)
    if (!value) return []
    const sources = value.sources.filter(source => source.id !== 'npm' && source.id !== 'github')
    if (value.sources.some(source => source.id === 'github')) sources.push({ id: 'tagged', name: 'Magpie 第三方目录' })
    return sources
  })
  const queries = useQueries({
    queries: computed(() => feeds.value.map(feed => ({
      queryKey: ['magpie-market', feed.id],
      staleTime: 300_000,
      retry: false,
      queryFn: async () => ({ feed: feed.id, items: await api.magpieMarket(feed.id) }),
    }))),
  })
  const stats = useQuery({ queryKey: ['magpie-stats'], queryFn: api.magpieStats, staleTime: 300_000, retry: false })
  const loading = computed(() => queries.value.some(query => query.isFetching))
  const installed = computed(() => new Map(toValue(plugins).map(plugin => [plugin.pluginKey, plugin])))
  const bySource = computed(() => new Map(Object.entries(toValue(catalog)?.installations ?? {})
    .map(([id, origin]) => [origin.source + ':' + origin.spec, id])))
  const entries = computed<MagpieCatalogEntry[]>(() => {
    const value = toValue(catalog)
    if (!value) return []
    const sources = new Map(value.sources.map(source => [source.id, source]))
    const community = queries.value.find(query => query.data?.feed === 'community')?.data?.items ?? []
    const listed = new Set(community.map(item => item.package))
    return queries.value.flatMap(({ data }) => {
      if (!data) return []
      const tagged = data.feed === 'tagged'
      return data.items.flatMap(item => {
        if (tagged && listed.has(item.package)) return []
        const source = sources.get(tagged ? (item.repository ? 'github' : 'npm') : data.feed)
        if (!source) return []
        const key = source.id + ':' + (item.repository ?? item.package)
        const id = bySource.value.get(key) ?? item.id
        const plugin = installed.value.get(id)
        if (plugin?.runtime === 'magpie-page' && bySource.value.has(key)) item = { ...item, kind: 'page' }
        const statKey = item.repository ? 'github:' + item.repository : item.package
        const counts = stats.data.value?.[statKey]
        return [{ item, source, key, plugin, sameSource: bySource.value.has(key),
          users: counts?.users ?? 0, likes: counts?.likes ?? 0 }]
      })
    })
  })
  function refresh() {
    queries.value.forEach(query => query.refetch())
    void stats.refetch()
  }
  return { feeds, queries, stats, loading, entries, refresh }
}
