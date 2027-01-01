import { createRouter, createWebHistory } from 'vue-router'
import { useAuth } from '@/stores/auth'
import LoginPage from '@/pages/LoginPage.vue'
import AdminLayout from '@/layouts/AdminLayout.vue'
import DashboardPage from '@/pages/DashboardPage.vue'
import AnalyticsPage from '@/pages/AnalyticsPage.vue'
import AccountsPage from '@/pages/AccountsPage.vue'
import ProxiesPage from '@/pages/ProxiesPage.vue'
import PluginsPage from '@/pages/PluginsPage.vue'
import MagpieSubscriptionsPage from '@/pages/MagpieSubscriptionsPage.vue'
import TestPage from '@/pages/TestPage.vue'
import LogsPage from '@/pages/LogsPage.vue'
import TaskLogsPage from '@/pages/TaskLogsPage.vue'
import PluginLogsPage from '@/pages/PluginLogsPage.vue'
import PluginPage from '@/pages/PluginPage.vue'
import ConfigPage from '@/pages/ConfigPage.vue'
import DashboardSettingsPage from '@/pages/DashboardSettingsPage.vue'
import DashboardProxyPage from '@/pages/DashboardProxyPage.vue'
import ModelPlazaPage from '@/pages/ModelPlazaPage.vue'
import ModelMappingsPage from '@/pages/ModelMappingsPage.vue'
import PrivacyPage from '@/pages/PrivacyPage.vue'
import TracesPage from '@/pages/TracesPage.vue'
import LogMigrationPage from '@/pages/LogMigrationPage.vue'
import MagpiePublicLoginPage from '@/pages/MagpiePublicLoginPage.vue'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/login', name: 'login', component: LoginPage, meta: { public: true } },
    { path: '/magpie-login', name: 'magpie-public-login', component: MagpiePublicLoginPage, meta: { public: true } },
    {
      path: '/',
      component: AdminLayout,
      meta: { requiresAuth: true },
      children: [
        { path: '', name: 'dashboard', component: DashboardPage },
        { path: 'analytics', name: 'analytics', component: AnalyticsPage },
        { path: 'models', name: 'models', component: ModelPlazaPage },
        { path: 'model-mappings', name: 'model-mappings', component: ModelMappingsPage },
        { path: 'accounts', name: 'accounts', component: AccountsPage, props: route => ({ pluginKey: typeof route.query.plugin === 'string' ? route.query.plugin : undefined }) },
        { path: 'proxies', name: 'proxies', component: ProxiesPage },
        { path: 'plugins', name: 'plugins', component: PluginsPage },
        { path: 'plugins/:pluginKey', name: 'plugin-page', component: PluginPage },
        { path: 'magpie-subscriptions', name: 'magpie-subscriptions', component: MagpieSubscriptionsPage, props: route => ({ initialPlugin: typeof route.query.plugin === 'string' ? route.query.plugin : undefined }) },
        { path: 'dashboards/:pluginKey', name: 'dashboard-proxy', component: DashboardProxyPage, props: true },
        { path: 'test', name: 'test', component: TestPage, props: route => ({ requestedModel: route.query.model }) },
        { path: 'logs', name: 'logs', component: LogsPage },
        { path: 'traces', name: 'traces', component: TracesPage },
        { path: 'traces/requests', name: 'trace-requests', component: TracesPage },
        { path: 'traces/requests/:id', name: 'trace-request', component: TracesPage },
        { path: 'privacy', name: 'privacy', component: PrivacyPage },
        { path: 'task-logs', name: 'task-logs', component: TaskLogsPage },
        { path: 'plugin-logs', name: 'plugin-logs', component: PluginLogsPage },
        { path: 'settings/config', name: 'config', component: ConfigPage },
        { path: 'settings/dashboards', name: 'dashboard-settings', component: DashboardSettingsPage },
        { path: 'settings/log-migration', name: 'log-migration', component: LogMigrationPage },
      ],
    },
  ],
})

router.beforeEach(async (to) => {
  if (to.meta.public) return true
  const auth = useAuth()
  if (await auth.load()) return true
  return { name: 'login', query: { redirect: to.fullPath } }
})

export default router
