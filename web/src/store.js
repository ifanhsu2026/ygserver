import { defineStore } from 'pinia'
import { get, post, put, setCsrf } from './api'

export const useAuth = defineStore('auth', {
  state: () => ({ me: null, loaded: false, needsSetup: false, toast: '' }),
  getters: { isAdmin: (s) => s.me?.role === 'admin' },
  actions: {
    async load() {
      try {
        const st = await get('/setup/status')
        this.needsSetup = st.needsSetup
        if (!st.needsSetup) this.setMe(await get('/me'))
      } catch { this.me = null }
      this.loaded = true
    },
    setMe(me) { this.me = me; setCsrf(me?.csrf); this.applyPrefs() },
    async login(login, password) { this.setMe(await post('/auth/login', { login, password })) },
    async logout() { try { await post('/auth/logout') } catch {} this.me = null; setCsrf('') },
    async savePrefs(prefs, displayName, about) { this.setMe(await put('/me/preferences', { prefs, displayName, about })) },
    applyPrefs() {
      const p = this.me?.prefs || { theme: 'system', fontSize: 'md', density: 'normal' }
      const dark = p.theme === 'dark' || (p.theme === 'system' && window.matchMedia('(prefers-color-scheme: dark)').matches)
      const el = document.documentElement
      el.dataset.theme = dark ? 'dark' : 'light'; el.dataset.font = p.fontSize; el.dataset.density = p.density
    },
    notify(msg) { this.toast = msg; setTimeout(() => { if (this.toast === msg) this.toast = '' }, 3500) },
  },
})
