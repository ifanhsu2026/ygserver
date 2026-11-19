<script setup>
import { ref, computed, onMounted } from 'vue'
import { get } from '../api'
import ProjectFactCard from '../components/ProjectFactCard.vue'

// 我的项目要素卡：Agent 从产出里嗅探出来的要素，待我确认后补进项目。
const list = ref([]); const convs = ref([]); const err = ref(''); const filter = ref('all')
const RANK = { pending: 0, applied: 1, discarded: 2 }

const sorted = computed(() => [...list.value].sort((a, b) =>
  (RANK[a.status] ?? 3) - (RANK[b.status] ?? 3) || (Date.parse(b.createdAt) || 0) - (Date.parse(a.createdAt) || 0)))
const shown = computed(() => filter.value === 'all' ? sorted.value : sorted.value.filter((c) => c.status === filter.value))
const counts = computed(() => ({
  pending: list.value.filter((c) => c.status === 'pending').length,
  applied: list.value.filter((c) => c.status === 'applied').length,
  discarded: list.value.filter((c) => c.status === 'discarded').length,
}))

async function load() {
  err.value = ''
  try { list.value = await get('/project-facts') } catch (e) { err.value = e.message }
}
/** 落地/丢弃后就地更新这张卡。 */
function onChanged(r) {
  const card = r?.card || r
  if (!card?.id) return
  list.value = list.value.map((c) => (c.id === card.id ? { ...c, ...card, candidates: c.candidates || [] } : c))
}
/** 要素来自哪个对话，标一下免得认错。 */
function hint(c) {
  if (!c.sourceConversationId) return ''
  const other = convs.value.find((x) => x.id === c.sourceConversationId)
  return other ? `来自对话「${other.title || '新对话'}」` : ''
}
onMounted(async () => {
  await load()
  try { convs.value = await get('/conversations') } catch { convs.value = [] }
})
</script>

<template>
  <div class="page facts-page col">
    <div class="page-header">
      <div class="page-heading"><span class="eyebrow">Project intelligence</span><h1 class="page-title">项目要素</h1><span class="page-subtitle">核对 Agent 提取的项目要素，确认后再写入项目档案</span></div>
      <button class="right" @click="load">刷新</button>
    </div>
    <div class="facts-stats">
      <button type="button" class="stat-card" :class="{ active:filter === 'all' }" @click="filter = 'all'"><span class="stat-value">{{ list.length }}</span><span class="stat-label">全部要素卡</span></button>
      <button type="button" class="stat-card pending" :class="{ active:filter === 'pending' }" @click="filter = 'pending'"><span class="stat-value">{{ counts.pending }}</span><span class="stat-label">待确认</span></button>
      <button type="button" class="stat-card applied" :class="{ active:filter === 'applied' }" @click="filter = 'applied'"><span class="stat-value">{{ counts.applied }}</span><span class="stat-label">已落地</span></button>
      <button type="button" class="stat-card discarded" :class="{ active:filter === 'discarded' }" @click="filter = 'discarded'"><span class="stat-value">{{ counts.discarded }}</span><span class="stat-label">已丢弃</span></button>
    </div>
    <div v-if="err" class="err">{{ err }}</div>
    <div class="facts-list col">
      <ProjectFactCard v-for="c in shown" :key="c.id" :card="c" :hint="hint(c)" @changed="onChanged" />
      <div v-if="!shown.length" class="card empty-state"><span class="empty-mark">F</span><strong>{{ list.length ? '当前分类没有要素卡' : '还没有项目要素卡' }}</strong><span>{{ list.length ? '切换到其他分类查看' : 'Agent 完成研究后可从产出中提取要素，并在这里等待你的确认' }}</span></div>
    </div>
  </div>
</template>
<style scoped>
.facts-page { max-width:1180px }
.facts-stats { display:grid;grid-template-columns:repeat(4,1fr);gap:12px }
.stat-card { display:flex;flex-direction:column;align-items:flex-start;gap:2px;padding:15px 18px;text-align:left;background:var(--panel);box-shadow:var(--shadow-sm) }
.stat-card:hover:not(:disabled) { transform:translateY(-1px) }
.stat-card.active { border-color:var(--accent);background:var(--accent-soft);box-shadow:0 0 0 1px var(--accent) }
.stat-card.pending.active { border-color:var(--warn);background:var(--warn-soft);box-shadow:0 0 0 1px var(--warn) }
.stat-card.applied.active { border-color:var(--ok);background:var(--ok-soft);box-shadow:0 0 0 1px var(--ok) }
.stat-value { color:var(--text);font-size:1.65rem;font-weight:720;line-height:1.25;letter-spacing:-.03em }
.stat-label { color:var(--muted);font-size:.8rem;font-weight:500 }
.facts-list { gap:12px }
@media (max-width:600px) {
  .facts-stats { grid-template-columns:repeat(2,1fr);gap:8px }
  .stat-card { padding:12px 14px }
}
</style>
