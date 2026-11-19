<script setup>
import { ref, computed, onMounted } from 'vue'
import { useRoute } from 'vue-router'
import { get } from '../api'
import { md } from '../md'

const route = useRoute()
// 项目 ID 从路由参数取，不用 pathname 切串（路由尾段不是项目 ID）
const pid = computed(() => String(route.params.id || ''))
const proj = ref(null); const kpi = ref(null); const review = ref('')
const err = ref(''); const busy = ref(false)

async function load() {
  err.value = ''
  try {
    proj.value = await get(`/shared-projects/${pid.value}`)
    const r = await get(`/shared-projects/${pid.value}/review`)
    review.value = r.markdown || ''
    kpi.value = r.kpi || {}
  } catch (e) { err.value = e.message }
}

// 导出复盘：走接口拿 Markdown 原文，用 Blob 落地成文件（接口本身已审计留痕）
async function exportMd() {
  busy.value = true
  try {
    const res = await fetch(`/api/v1/shared-projects/${pid.value}/review`, { credentials: 'same-origin' })
    if (!res.ok) throw new Error('导出失败')
    const j = await res.json()
    const blob = new Blob([j.markdown || ''], { type: 'text/markdown;charset=utf-8' })
    const a = document.createElement('a')
    a.href = URL.createObjectURL(blob)
    a.download = `项目复盘-${(proj.value?.name || 'project').replace(/[\\/:*?"<>|]/g, '_')}.md`
    a.click()
    URL.revokeObjectURL(a.href)
  } catch (e) { err.value = e.message } finally { busy.value = false }
}

const cards = computed(() => {
  const k = kpi.value || {}
  return [
    { label: '当前阶段', value: k.stageLabel || '—', sub: `进度 ${k.progress ?? 0}%` },
    { label: '证据', value: k.evidenceCount ?? 0, sub: `命题 ${k.thesisCount ?? 0} 条，未收口 ${k.thesisOpen ?? 0} 条` },
    { label: '待办未完成', value: k.taskOpen ?? 0, sub: `逾期 ${k.taskOverdue ?? 0} 条` },
    { label: '待确认提案', value: k.proposalPending ?? 0, sub: `待复核 ${k.proposalNeedsReview ?? 0} 条` },
    { label: '待澄清跟进', value: k.followupNeedsClarify ?? 0, sub: `阻断红旗 ${k.openBlockingRisks ?? 0} 条` },
    { label: '投委会决议', value: k.icDecisionCount ?? 0, sub: `已冻结 ${k.icFrozen ?? 0} 条` },
  ]
})
onMounted(load)
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row">
      <h2 style="margin:0">项目复盘</h2>
      <span class="muted small">{{ proj?.name || '' }}｜KPI 与复盘只汇总已有事实，不代你下结论</span>
      <span style="flex:1"></span>
      <button class="primary" :disabled="busy" @click="exportMd">导出 Markdown</button>
      <router-link class="link" :to="`/shared-projects/${pid}/ic`">投委会</router-link>
      <router-link class="link" to="/shared-projects">← 返回共享项目</router-link>
    </div>
    <div v-if="err" class="err">{{ err }}</div>

    <div class="row" style="flex-wrap:wrap;gap:8px">
      <div v-for="c in cards" :key="c.label" class="card" style="min-width:170px;flex:1">
        <div class="muted small">{{ c.label }}</div>
        <div style="font-size:22px;font-weight:600">{{ c.value }}</div>
        <div class="muted small">{{ c.sub }}</div>
      </div>
    </div>

    <div v-if="kpi?.screeningLatest || kpi?.icLatestOutcome" class="card">
      <div class="row"><b>最新结论</b><span style="flex:1"></span>
        <span v-if="kpi.screeningLatest" class="tag ok">初筛：{{ kpi.screeningLatest }}</span>
        <span v-if="kpi.icLatestOutcome" class="tag ok">投委会：{{ kpi.icLatestOutcome }}</span>
      </div>
    </div>

    <div class="card" style="overflow:auto">
      <div v-if="review" class="md" v-html="md(review)"></div>
      <div v-else class="muted small">正在生成复盘…</div>
    </div>
  </div>
</template>
