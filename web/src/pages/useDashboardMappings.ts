import type { ComputedRef } from 'vue'
import { useQuery } from '@tanstack/vue-query'
import { api, type DashboardMapping, type DashboardStatus } from '@/services/api'

export const dashboardKey = ['dashboard-mappings']

export function useDashboardMappings(enabled?: ComputedRef<boolean>) {
  return useQuery({
    queryKey: dashboardKey,
    queryFn: api.dashboardMappings,
    enabled,
    retry: false,
    gcTime: 0,
    refetchInterval: current => current.state.data?.some(row => row.monitoring && row.name) ? 5000 : false,
  })
}

export function monitorLogs(plugin: string) {
  return { name: 'plugin-logs', query: { plugin, eventType: 'dashboard.monitor' } }
}

export function monitorLabel(row: DashboardMapping) {
  if (row.invalid) return '看板地址无效'
  if (!row.monitoring) return '看板监测已关闭'
  if (!row.address && !row.defaultPort) return '等待配置看板地址'
  return row.observation ? healthLabel(row.observation.health) : '等待首次检查'
}

export function healthLabel(result: DashboardStatus) {
  switch (result.state) {
    case 'unbound': return '宿主端口 ' + result.port + ' 未监听'
    case 'listening': return '宿主端口 ' + result.port + ' 已监听，服务身份未确认'
    case 'unavailable': return '宿主无法读取端口监听状态'
    case 'online': return '看板首页可访问'
    case 'notHtml': return '服务已响应，首页格式不符'
    case 'timeout': return '连接超时'
    case 'unreachable': return '无法连接看板服务'
    case 'httpError': return '看板返回 HTTP ' + result.status
  }
}
