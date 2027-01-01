<script setup lang="ts">
import { computed, h, onBeforeUnmount, ref } from 'vue'
import { useQueryClient } from '@tanstack/vue-query'
import { NAlert, NButton, NInput, NModal, NSelect, NSwitch, useMessage, type SelectRenderLabel } from 'naive-ui'
import { api, type MagpieAuthorization, type MagpieOption, type MagpiePrompt, type MagpieProvider } from '@/services/api'

const props = defineProps<{
  id?: string
  initialPlatform?: string
  accountId?: string
  publicMode?: boolean
  embedded?: boolean
}>()
const emit = defineEmits<{ close: []; linked: [provider: string, label: string] }>()
const message = useMessage()
const queries = useQueryClient()
const controller = new AbortController()
onBeforeUnmount(() => controller.abort())
const providers = ref<MagpieProvider[]>([])
const selected = ref(props.initialPlatform ?? '')
const index = ref(0)
const platform = computed(() => providers.value.find(p => p.id === selected.value))
const methods = computed(() => platform.value?.methods ?? [])
const method = computed(() => methods.value[index.value])
const options = computed(() => methods.value.map((m, value) => ({ label: m.labels?.zh || m.label, value })))
const renderOptionLabel: SelectRenderLabel = option => typeof option.label === 'string'
  ? h('span', { title: option.label }, option.label)
  : null
const inputs = ref<Record<string, string>>({})
const prompt = ref<MagpiePrompt | null>(null)
const authorization = ref<MagpieAuthorization | null>(null)
const answer = ref('')
const busy = ref(false)
const error = ref('')
const needKey = computed(() => method.value?.type === 'api' && !method.value.keyless && !method.value.keyAsked)
function authorizationLink(flow: MagpieAuthorization | null) {
  const url = flow?.url
  return url && /^https?:\/\//i.test(url) ? url : ''
}
const link = computed(() => authorizationLink(authorization.value))

function call<T>(action: string, extra: Record<string, unknown> = {}) {
  const body = { action, provider: selected.value, accountId: props.accountId, method: index.value, inputs: inputs.value, ...extra }
  if (!props.id) throw new Error('缺少 Magpie 插件标识')
  if (props.publicMode) return api.magpiePublicLogin<T>(props.id, body, controller.signal)
  return api.magpieLogin<T>(props.id, body, controller.signal)
}
async function run(action: () => Promise<void>) {
  busy.value = true
  error.value = ''
  try { await action() }
  catch (e) { if (!controller.signal.aborted) error.value = e instanceof Error ? e.message : '登录失败' }
  finally { busy.value = false }
}
async function nextPrompt() {
  prompt.value = (await call<{ prompt: MagpiePrompt | null }>('prompt')).prompt
  answer.value = ''
}
async function setOption(option: MagpieOption, value: boolean) {
  const confirmation = option.confirms?.zh || option.confirm
  if (value && confirmation && !window.confirm(confirmation)) return
  await run(async () => {
    if (!props.id) throw new Error('缺少 Magpie 插件标识')
    option.value = await api.setMagpieOption(props.id, selected.value, option.key, value)
    await queries.invalidateQueries({ queryKey: ['model-plaza'] })
  })
}
function reset(provider: string, methodIndex: number) {
  selected.value = provider
  index.value = methodIndex
  inputs.value = {}
  answer.value = ''
  authorization.value = null
  prompt.value = null
  if (method.value) return nextPrompt()
  throw new Error('该平台未提供登录方式')
}
async function linkAuthorization(flow: MagpieAuthorization, automatic = false) {
  try {
    return await call<{ provider: string; label?: string }>('callback', {
      session: flow.session,
      generation: flow.generation,
      code: flow.method === 'code' ? answer.value : '',
    })
  } catch (cause) {
    if (automatic) authorization.value = null
    throw cause
  }
}
async function proceed() {
  if (prompt.value) {
    inputs.value[prompt.value.key] = answer.value
    await nextPrompt()
    return
  }
  type LinkedAccount = { provider: string; label?: string }
  let account: LinkedAccount
  if (authorization.value) {
    account = await linkAuthorization(authorization.value)
  } else if (method.value.type === 'oauth') {
    const next = await call<MagpieAuthorization>('authorize')
    answer.value = ''
    const url = authorizationLink(next)
    if (url && !next.opened) window.open(url, '_blank', 'noopener,noreferrer')
    authorization.value = next
    if (next.method === 'code') return
    account = await linkAuthorization(next, true)
  } else {
    account = await call<LinkedAccount>('apiKey', { key: answer.value })
  }
  if (!props.publicMode) {
    message.success('已关联账号 ' + (account.label || account.provider))
    emit('linked', account.provider, account.label ?? '')
    await Promise.all([queries.invalidateQueries({ queryKey: ['accounts'] }), queries.invalidateQueries({ queryKey: ['model-plaza'] })])
  } else {
    emit('linked', account.provider, account.label ?? '')
  }
  emit('close')
}
void run(async () => {
  providers.value = await call<MagpieProvider[]>('methods')
  await reset(props.initialPlatform || providers.value[0]?.id || '', 0)
})
</script>

<template>
  <component :is="embedded ? 'div' : NModal"
    v-bind="embedded ? {} : { show: true, preset: 'card', title: 'Magpie 账号与设置', style: 'width:min(480px, calc(100vw - 32px))' }"
    @update:show="emit('close')">
    <div class="plugin-subscribe-form" :class="{ 'magpie-login-embedded': embedded }">
      <template v-if="!publicMode">
        <label>平台</label>
        <NSelect :value="selected" :disabled="busy || !!accountId" :options="providers.map(p => ({ label: p.name || p.id, value: p.id }))" :render-label="renderOptionLabel" @update:value="value => run(() => reset(value, 0))" />
        <div v-for="option in platform?.options" :key="option.key" class="provider-option">
          <div>{{ option.labels?.zh || option.label }}<small>{{ option.descriptions?.zh || option.description }}</small></div>
          <NSwitch :value="option.value" :disabled="busy" :aria-label="option.labels?.zh || option.label" @update:value="value => setOption(option, value)" />
        </div>
      </template>
      <label>登录方式</label>
      <NSelect :value="index" :disabled="busy" :options="options" :render-label="renderOptionLabel" @update:value="value => run(() => reset(selected, value))" />
      <template v-if="prompt">
        <label>{{ prompt.messages?.zh || prompt.message }}</label>
        <NSelect v-if="prompt.options" v-model:value="answer" :options="prompt.options" :disabled="busy" :render-label="renderOptionLabel" />
        <NInput v-else v-model:value="answer" type="password" show-password-on="click" :placeholder="prompt.placeholder" :disabled="busy" />
      </template>
      <template v-else-if="authorization">
        <p>{{ authorization.instructions }}</p>
        <a v-if="link" :href="link" target="_blank" rel="noopener noreferrer" class="dashboard-link">打开授权页面 ↗</a>
        <NInput v-if="authorization.method === 'code'" v-model:value="answer" placeholder="输入授权码" :disabled="busy" />
      </template>
      <NInput v-else-if="needKey" v-model:value="answer" type="password" :placeholder="method.placeholder || 'API Key'" :disabled="busy" />
      <NAlert v-if="error" type="error">{{ error }}</NAlert>
      <div class="modal-actions" :class="{ 'is-embedded': embedded }">
        <NButton v-if="!embedded" @click="emit('close')">关闭</NButton>
        <NButton type="primary" :block="embedded" :loading="busy" :disabled="!method || (!prompt && needKey && !answer.trim())" @click="run(proceed)">
          {{ prompt ? '下一步' : authorization ? (authorization.method === 'code' ? '完成授权' : '等待授权中') : '登录' }}
        </NButton>
      </div>
    </div>
  </component>
</template>

<style scoped>
.provider-option { display: flex; justify-content: space-between; align-items: center; gap: 16px; }
.provider-option small { display: block; margin-top: 4px; color: var(--muted); }
.magpie-login-embedded { min-width: 0; }
</style>
