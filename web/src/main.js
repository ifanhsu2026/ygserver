import { createApp } from 'vue'
import { createPinia } from 'pinia'
import App from './App.vue'
import router from './router'
import './style.css'

const app = createApp(App)
app.use(createPinia()).use(router).mount('#app')

const current = __WEB_VERSION__
setInterval(async () => {
  try {
    const v = await (await fetch('/version.json', { cache: 'no-store' })).json()
    if (v.version && v.version !== current) window.dispatchEvent(new CustomEvent('yg-new-version', { detail: v.version }))
  } catch {}
}, 120000)
