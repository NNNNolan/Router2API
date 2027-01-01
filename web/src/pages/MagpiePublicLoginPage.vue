<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { NAlert, NButton, NCard, NEmpty, NIcon, NSelect, NSpin } from 'naive-ui'
import { CheckmarkCircleOutline, KeyOutline } from '@vicons/ionicons5'
import BrandWordmark from '@/components/BrandWordmark.vue'
import { api, type MagpiePublicLoginProvider } from '@/services/api'
import MagpieLogin from './MagpieLogin.vue'

const providers = ref<MagpiePublicLoginProvider[]>([])
const selectedKey = ref('')
const loading = ref(true)
const error = ref('')
const completed = ref(false)
const accountLabel = ref('')
let controller: AbortController | null = null
const referrer = document.createElement('meta')
referrer.name = 'referrer'
referrer.content = 'no-referrer'
document.head.appendChild(referrer)

onBeforeUnmount(() => {
  controller?.abort()
  referrer.remove()
})

function keyOf(item: MagpiePublicLoginProvider) {
  return encodeURIComponent(item.pluginKey) + '/' + encodeURIComponent(item.provider)
}

const selected = computed(() => providers.value.find(item => keyOf(item) === selectedKey.value) ?? null)
const options = computed(() => providers.value.map(item => ({
  label: item.providerName || item.provider,
  value: keyOf(item),
})))

async function load() {
  controller?.abort()
  const current = new AbortController()
  controller = current
  loading.value = true
  error.value = ''
  try {
    const result = await api.magpiePublicLoginProviders(current.signal)
    if (current.signal.aborted) return
    providers.value = result
    if (!result.some(item => keyOf(item) === selectedKey.value))
      selectedKey.value = result[0] ? keyOf(result[0]) : ''
  } catch (cause) {
    if (!current.signal.aborted)
      error.value = cause instanceof Error ? cause.message : '读取登录平台失败。'
  } finally {
    if (controller === current) loading.value = false
  }
}

function onLinked(_provider: string, label: string) {
  accountLabel.value = label.trim()
  completed.value = true
}

function continueLogin() {
  completed.value = false
  accountLabel.value = ''
}

void load()
</script>

<template>
  <main class="login-page">
    <section class="login-panel public-login-panel" aria-labelledby="public-login-title">
      <div class="login-brand">
        <BrandWordmark />
      </div>
      <NCard class="login-card" :bordered="false">
        <div class="login-heading public-login-heading">
          <div class="eyebrow"><NIcon :component="KeyOutline" /> Magpie 登录</div>
          <h1 id="public-login-title">订阅平台登录</h1>
          <p>选择平台完成登录，账号会保存到 Magpie 订阅管理。</p>
        </div>
        <div v-if="loading" class="public-login-state"><NSpin size="large" /></div>
        <NAlert v-else-if="error" type="error" title="无法读取登录平台">
          {{ error }}
          <div class="public-login-retry"><NButton text @click="load">重试</NButton></div>
        </NAlert>
        <div v-else-if="completed" class="public-login-success">
          <NIcon :component="CheckmarkCircleOutline" size="42" />
          <strong>{{ accountLabel ? `${accountLabel} 账号登录成功` : '账号登录成功' }}</strong>
          <NButton secondary @click="continueLogin">继续登录其他平台</NButton>
        </div>
        <template v-else>
          <NEmpty v-if="!providers.length" description="暂无可登录的 Magpie 订阅插件" />
          <template v-else>
            <div class="plugin-subscribe-form public-provider-field">
              <label>平台</label>
              <NSelect v-model:value="selectedKey" :options="options" :disabled="!providers.length" />
            </div>
            <MagpieLogin v-if="selected" :key="selectedKey" embedded public-mode :id="selected.pluginKey"
              :initial-platform="selected.provider" @linked="onLinked" @close="() => {}" />
          </template>
        </template>
      </NCard>
      <p class="login-footer">Router2API · Magpie 公开登录页</p>
    </section>
  </main>
</template>

<style scoped>
.public-login-panel { width: min(100%, 480px); }
.public-login-heading { margin-bottom: 18px; }
.public-login-state { display: grid; place-items: center; min-height: 160px; }
.public-login-retry { margin-top: 8px; }
.public-provider-field { margin-bottom: 12px; }
.public-login-success { display: grid; justify-items: center; gap: 14px; padding: 22px 12px 10px; text-align: center; }
.public-login-success .n-icon { color: var(--success); }
.public-login-success strong { font-size: 17px; overflow-wrap: anywhere; }
</style>
