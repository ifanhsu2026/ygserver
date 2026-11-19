<script setup>
import { ref } from 'vue'
import { useAuth } from './store'
const auth = useAuth()
const newVer = ref('')
window.addEventListener('yg-new-version', (e) => { newVer.value = e.detail })
</script>
<template>
  <div v-if="newVer" class="update-banner card" role="status">
    <span>网页已更新到 {{ newVer }}</span><a href="#" @click.prevent="location.reload()">刷新页面</a>
  </div>
  <router-view />
  <div v-if="auth.toast" class="toast" role="status">{{ auth.toast }}</div>
</template>

<style scoped>
.update-banner { position:fixed;top:12px;left:50%;transform:translateX(-50%);z-index:60;display:flex;align-items:center;gap:12px;max-width:calc(100vw - 28px);padding:10px 16px;box-shadow:var(--shadow-md) }
</style>
