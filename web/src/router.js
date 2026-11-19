import { createRouter, createWebHistory } from 'vue-router'
import { useAuth } from './store'

const routes = [
  { path: '/login', component: () => import('./views/Login.vue'), meta: { open: true } },
  { path: '/setup', component: () => import('./views/Setup.vue'), meta: { open: true } },
  {
    path: '/', component: () => import('./views/Layout.vue'),
    children: [
      { path: '', redirect: '/chat' },
      { path: 'chat/:id?', component: () => import('./views/Chat.vue') },
      { path: 'projects', component: () => import('./views/Projects.vue') },
      { path: 'projects/:id', component: () => import('./views/ProjectDetail.vue') },
      { path: 'shared-projects', component: () => import('./views/SharedProjects.vue') },
      { path: 'shared-projects/:id/research', component: () => import('./views/SharedResearch.vue') },
      { path: 'shared-projects/:id/import', component: () => import('./views/SharedImport.vue') },
      { path: 'shared-projects/:id/briefing', component: () => import('./views/SharedBriefing.vue') },
      { path: 'shared-projects/:id/ic', component: () => import('./views/SharedIC.vue') },
      { path: 'shared-projects/:id/review', component: () => import('./views/SharedReview.vue') },
      { path: 'my-todos', component: () => import('./views/MyTodos.vue') },
      { path: 'project-facts', component: () => import('./views/ProjectFacts.vue') },
      { path: 'resources', component: () => import('./views/Resources.vue') },
      { path: 'settings', component: () => import('./views/Settings.vue') },
      { path: 'admin', redirect: '/admin/models' },
      { path: 'admin/models', component: () => import('./views/AdminModels.vue'), meta: { admin: true } },
      { path: 'admin/agents', component: () => import('./views/AdminAgents.vue'), meta: { admin: true } },
      { path: 'admin/skills', component: () => import('./views/AdminSkills.vue'), meta: { admin: true } },
      { path: 'admin/standards', component: () => import('./views/AdminStandards.vue'), meta: { admin: true } },
      { path: 'admin/souls', component: () => import('./views/AdminSouls.vue'), meta: { admin: true } },
      { path: 'admin/combinations', component: () => import('./views/AdminCombinations.vue'), meta: { admin: true } },
      { path: 'admin/users', component: () => import('./views/AdminUsers.vue'), meta: { admin: true } },
      { path: 'admin/teams', component: () => import('./views/AdminTeams.vue'), meta: { admin: true } },
      { path: 'admin/system', component: () => import('./views/AdminSystem.vue'), meta: { admin: true } },
    ],
  },
]

const router = createRouter({ history: createWebHistory(), routes })

router.beforeEach(async (to) => {
  const auth = useAuth()
  if (!auth.loaded) await auth.load()
  if (auth.needsSetup && to.path !== '/setup') return '/setup'
  if (!auth.needsSetup && to.path === '/setup') return '/login'
  if (to.meta.open) return auth.me && to.path === '/login' ? '/' : true
  if (!auth.me) return '/login'
  if (to.meta.admin && !auth.isAdmin) return '/chat'
  return true
})

window.addEventListener('yg-unauthorized', () => { const a = useAuth(); a.me = null; if (router.currentRoute.value.path !== '/login') router.push('/login') })
export default router
