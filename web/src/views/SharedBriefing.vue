<script setup>
import { ref, onMounted } from 'vue'
import { get } from '../api'

const pid = ref(''); const md = ref(''); const sources = ref(''); const err = ref('')
async function load() {
  err.value = ''
  try {
    const r = await get(`/shared-projects/${pid.value}/briefing`)
    md.value = r.markdown || ''; sources.value = r.sources || ''
  } catch (e) { err.value = e.message }
}
onMounted(() => { pid.value = window.location.pathname.split('/').pop() || ''; load() })
</script>

<template>
  <div style="padding:16px;max-width:1000px;margin:0 auto" class="col">
    <div class="row">
      <h2 style="margin:0">会前简报</h2>
      <span class="muted small">本地结构永远可用：需要追问 · 上次以来的变化 · 参考材料</span>
      <span style="flex:1"></span>
      <router-link to="/shared-projects" class="link">← 返回共享项目</router-link>
    </div>
    <div v-if="err" class="err">{{ err }}</div>
    <div v-if="sources" class="muted small">数据来源：{{ sources }}</div>
    <div class="card" style="white-space:pre-wrap;line-height:1.7">{{ md || '（简报生成中）' }}</div>
    <button class="link" @click="load">刷新</button>
  </div>
</template>
