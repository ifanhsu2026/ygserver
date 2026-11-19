import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import { readFileSync } from 'node:fs'

const version = JSON.parse(readFileSync(new URL('./package.json', import.meta.url))).version

export default defineConfig({
  plugins: [vue()],
  define: { __WEB_VERSION__: JSON.stringify(version) },
  build: { outDir: process.env.YG_WEB_OUT || '../../../Publish/YGServer/_stage/web', emptyOutDir: true, chunkSizeWarningLimit: 900 },
  server: { port: 5173, proxy: { '/api': 'http://127.0.0.1:8080', '/healthz': 'http://127.0.0.1:8080' } },
})
