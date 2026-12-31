import type { PluginDescriptor } from './api'

export function magpieSubscriptionsLink(pluginKey: string) {
  return '/magpie-subscriptions?plugin=' + encodeURIComponent(pluginKey)
}

export function hasOwnPluginPage(plugin: PluginDescriptor) {
  return plugin.runtime === 'magpie-page' || plugin.hasRealPage || plugin.hasDashboard || plugin.pageOnly
}

export function isMagpieSubscriptionPlugin(plugin: PluginDescriptor) {
  return plugin.runtime === 'magpie' && plugin.hasProviders && !hasOwnPluginPage(plugin)
}

export function pluginEntryLink(plugin: PluginDescriptor) {
  if (plugin.runtime === 'magpie' && !hasOwnPluginPage(plugin))
    return { to: magpieSubscriptionsLink(plugin.pluginKey), label: '管理订阅' }
  return { to: '/plugins/' + encodeURIComponent(plugin.pluginKey), label: '打开页面' }
}
