<script setup>
import { ref } from 'vue'
import { get, post } from '../api'

const q = ref(''); const loading = ref(false); const err = ref(''); const result = ref(null)
const selected = ref(null); const fullText = ref(''); const nextOffset = ref(-1); const reading = ref(false)
// 自动建卡后的提示（0.15.0）：搜索公司之后系统会给这家公司开一张待确认的项目要素卡
const cardNote = ref(null)
const labels = { project:'项目', material:'资料', worklog:'工作日志', webcapture:'网页快照', report:'报告', thesis:'命题', evidence:'证据', attachment:'对话附件', research:'研究索引' }

async function search() {
  if (!q.value.trim()) { err.value = '请输入检索词'; return }
  loading.value = true; err.value = ''; result.value = null; cardNote.value = null
  try {
    result.value = await get(`/resources/search?q=${encodeURIComponent(q.value.trim())}&limit=40`)
    await autoCard(result.value.cardSuggestion)
  } catch (e) { err.value = e.message } finally { loading.value = false }
}

/**
 * 自动建卡（0.15.0）：后端在检索结果里给出建卡建议时，**自动**给这家公司开一张
 * 待确认的项目要素卡 —— 搜完公司就有项目卡片，不用再手工誊台账。
 * 已有同名项目时后端不会给建议；建卡失败不影响检索结果。
 */
async function autoCard(sug) {
  if (!sug || !sug.companyName) return
  try {
    const r = await post('/project-facts/auto', {
      companyName: sug.companyName,
      sourceArtifact: sug.sourceArtifact || '',
      sourceQuote: sug.sourceQuote || '',
      sourceKind: 'search',
    })
    if (r.existing) cardNote.value = { type: 'exists', company: sug.companyName, project: r.existing.name }
    else if (r.card) cardNote.value = { type: 'created', company: sug.companyName, id: r.card.id }
  } catch (e) {
    // 建卡失败**不打断检索**（自动建卡是附加价值，不是检索的前提）
    cardNote.value = { type: 'failed', company: sug.companyName, message: e.message }
  }
}
async function open(item) {
  selected.value = item; fullText.value = ''; nextOffset.value = -1; reading.value = true
  try {
    const r = await get(`/resources/${encodeURIComponent(item.ref)}?limit=8000`)
    fullText.value = r.excerpt; nextOffset.value = r.nextOffset
    Object.assign(selected.value, r)
  } catch (e) { err.value = e.message } finally { reading.value = false }
}
async function more() {
  if (nextOffset.value < 0) return
  reading.value = true
  try {
    const r = await get(`/resources/${encodeURIComponent(selected.value.ref)}?offset=${nextOffset.value}&limit=8000`)
    fullText.value += `\n${r.excerpt}`; nextOffset.value = r.nextOffset
  } finally { reading.value = false }
}
</script>
<template>
  <div class="page resources-page col">
    <div class="page-header">
      <div class="page-heading"><span class="eyebrow">Research assets</span><h1 class="page-title">研究资料</h1><span class="page-subtitle">跨项目、跨会话查找资料、证据、报告与研究记录</span></div>
    </div>
    <form class="search-panel card" @submit.prevent="search">
      <div class="row search-row"><input v-model="q" placeholder="输入公司、产品、客户、数字或研究关键词" autofocus /><button class="primary" :disabled="loading">{{ loading ? '检索中…' : '检索' }}</button></div>
      <div class="muted small">结果保留来源、版本与定位；部分来源失败时会单独说明，不会误报为“没有资料”</div>
    </form>
    <div v-if="err" class="err">{{ err }}</div>
    <div v-if="cardNote" class="result-summary row wrap">
      <template v-if="cardNote.type === 'created'">
        <span class="tag ok">已为「{{ cardNote.company }}」建立待确认项目卡片</span>
        <router-link class="small" to="/project-facts">去要素卡页确认 →</router-link>
      </template>
      <template v-else-if="cardNote.type === 'exists'">
        <span class="tag">「{{ cardNote.company }}」已在项目「{{ cardNote.project }}」里</span>
      </template>
      <template v-else>
        <span class="tag warn">为「{{ cardNote.company }}」建立卡片失败：{{ cardNote.message }}</span>
      </template>
    </div>
    <div v-if="result" class="result-summary row wrap"><span class="tag">{{ result.items.length }} 条结果</span><span v-if="result.failures.length" class="tag warn">{{ result.failures.length }} 个来源失败</span><span v-else class="tag ok">检索完整</span></div>
    <div v-if="result?.failures.length" class="failure-list col"><div v-for="f in result.failures" :key="f.source" class="small muted">来源失败：{{ f.source }} · {{ f.message }}</div></div>
    <div v-if="result && !result.items.length" class="card empty-state"><span class="empty-mark">R</span><strong>没有找到相关资料</strong><span>试试更换关键词，或先通过项目资料与对话积累研究内容</span></div>
    <div class="resource-grid">
      <button v-for="item in result?.items || []" :key="item.ref" class="resource-card card" @click="open(item)">
        <div class="row wrap"><span class="tag">{{ labels[item.type] || item.type }}</span><span class="muted small">{{ item.projectName }}</span><span class="right muted small">{{ item.sourceStatus }}</span></div>
        <strong class="resource-title">{{ item.title }}</strong>
        <span class="resource-excerpt">{{ item.excerpt || '（无正文摘要）' }}</span>
        <div class="resource-meta row wrap"><span v-if="item.version">v{{ item.version }}</span><span v-if="item.locator">{{ item.locator }}</span><span class="right">查看来源 →</span></div>
      </button>
    </div>
    <div v-if="selected" class="modal-bg" @click.self="selected = null">
      <div class="modal col resource-modal">
        <div class="row wrap"><div class="page-heading"><span class="eyebrow">{{ labels[selected.type] || selected.type }}</span><h2 class="resource-modal-title">{{ selected.title }}</h2><span class="page-subtitle">{{ selected.projectName }} · {{ selected.sourceStatus }}</span></div><button class="link right" @click="selected = null">关闭</button></div>
        <div class="resource-detail-meta row wrap"><span v-if="selected.version" class="tag">v{{ selected.version }}</span><span v-if="selected.locator" class="tag">{{ selected.locator }}</span><a v-if="selected.downloadUrl" :href="selected.downloadUrl" target="_blank">打开原始链接</a></div>
        <pre class="resource-fulltext">{{ reading && !fullText ? '读取中…' : fullText || '（没有可读取的正文）' }}</pre>
        <button v-if="nextOffset >= 0" :disabled="reading" @click="more">{{ reading ? '读取中…' : '加载下一页' }}</button>
      </div>
    </div>
  </div>
</template>
<style scoped>
.resources-page { max-width:1220px }
.search-panel { display:flex;flex-direction:column;gap:8px }
.search-row input { flex:1;min-height:44px;font-size:1rem }
.search-row button { min-width:96px;min-height:44px }
.result-summary { min-height:24px }
.failure-list { padding:10px 14px;border-radius:10px;background:var(--warn-soft) }
.resource-grid { display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:14px }
.resource-card { display:flex;flex-direction:column;align-items:stretch;gap:10px;text-align:left;transition:transform .16s ease,border-color .16s ease,box-shadow .16s ease }
.resource-card:hover { transform:translateY(-2px);border-color:color-mix(in srgb,var(--accent) 45%,var(--line));box-shadow:var(--shadow-md) }
.resource-title { color:var(--text);font-size:1rem;line-height:1.5 }
.resource-excerpt { color:var(--muted);font-size:.85rem;line-height:1.7;display:-webkit-box;-webkit-line-clamp:4;-webkit-box-orient:vertical;overflow:hidden;white-space:pre-wrap }
.resource-meta { margin-top:auto;color:var(--muted);font-size:.75rem }
.resource-meta .right { color:var(--accent) }
.resource-modal { width:min(900px,96vw) }
.resource-modal-title { margin:0;font-size:1.35rem }
.resource-detail-meta { font-size:.82rem }
.resource-fulltext { max-height:52vh;overflow:auto;margin:0;padding:16px;border:1px solid var(--line);border-radius:11px;background:var(--panel2);color:var(--text);font:0.86rem/1.8 inherit;white-space:pre-wrap;overflow-wrap:anywhere }
@media (max-width:760px) { .resource-grid { grid-template-columns:1fr }.search-row { align-items:stretch;flex-direction:column }.search-row button { width:100% } }
</style>
