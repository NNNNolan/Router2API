import type { Account, MagpieUsageWindow } from './api'

const windowLabels: Record<string, string> = {
  Credits: '积分',
  'Extra credits': '额外积分',
  'Total credits': '总积分',
}

export function magpieAccountUsable(account: Account) {
  const credential = account.credential
  const magpie = account.credentialKind === 'Magpie' ||
    (account.pluginKey.startsWith('magpie-') && typeof credential.magpieAccount === 'string')
  return magpie && credential.authType !== 'signedOut' && credential.missing !== 'true'
}

export function magpieUsageKey(account: Account) {
  return ['magpie-usage', account.pluginKey, account.platform, account.id, account.credential.authType ?? ''] as const
}

export function magpieUsageLabel(name: string) {
  return windowLabels[name] ?? name
}

export function magpieUsageText(window: MagpieUsageWindow) {
  const unit = window.unit === 'credits' ? '积分' : window.unit
  const raw = window.display ||
    (window.limit > 0 ? `${window.amount} / ${window.limit}` : window.balance != null ? String(window.balance) : '')
  if (!raw) return unit
  if (!unit) return raw
  const lower = raw.toLowerCase()
  if ((window.unit && lower.includes(window.unit.toLowerCase())) || lower.includes(unit.toLowerCase())) return raw
  return `${raw} ${unit}`
}

export function magpieUsagePercent(window: MagpieUsageWindow) {
  const value = window.used ?? (window.limit > 0 ? window.amount / window.limit * 100 : 0)
  return Math.max(0, Math.min(100, value))
}

export function magpieUsageResetText(value: string) {
  if (!value) return ''
  const timestamp = Date.parse(value)
  if (!Number.isFinite(timestamp)) return ''
  const remaining = timestamp - Date.now()
  if (remaining <= 0) return '即将重置'
  const hours = Math.max(1, Math.round(remaining / 3_600_000))
  return hours < 24 ? `${hours} 小时后重置` : `${Math.round(hours / 24)} 天后重置`
}

export function magpieTotalWindow(windows: MagpieUsageWindow[]) {
  return windows.find(item => /^total/i.test(item.name)) ?? windows[0] ?? null
}
