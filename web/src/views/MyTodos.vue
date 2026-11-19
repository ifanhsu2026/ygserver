<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { get, post, patch, fmtTime } from '../api'

const list = ref([]); const err = ref(''); const filter = ref(''); const status = ref('active'); const q = ref('')
const show = ref(false); const progressItem = ref(null); const history = ref([])
const form = reactive({ title: '', detail: '', projectId: '', owner: '', dueAt: '', priority: 'normal' })
const projects = computed(() => { const m = new Map(); list.value.forEach(x => m.set(x.projectId, x.projectName)); return [...m.entries()].map(([id, name]) => ({ id, name })) })
const shown = computed(() => list.value.filter(x => {
  if (filter.value && x.projectId !== filter.value) return false
  if (status.value === 'active' && ['done', 'cancelled', 'archived'].includes(x.status)) return false
  if (status.value !== 'all' && status.value !== 'active' && x.status !== status.value) return false
  if (q.value && !(x.title + x.detail + x.owner + x.projectName).toLowerCase().includes(q.value.toLowerCase())) return false
  return true
}))
const sourceLabel = { agent: 'Agent', followup: '会后跟进', manual: '手工记录' }

async function load() { err.value = ''; try { list.value = await get('/work-items') } catch (e) { err.value = e.message } }
async function create() {
  err.value = ''
  try {
    await post('/work-items', { ...form, dueAt: form.dueAt ? new Date(form.dueAt).toISOString() : null })
    show.value = false; Object.assign(form, { title: '', detail: '', projectId: '', owner: '', dueAt: '', priority: 'normal' }); await load()
  } catch (e) { err.value = e.message }
}
async function setStatus(item, next) {
  try { await patch(`/work-items/${item.id}`, { status: next, expectedVersion: item.version, note: next === 'done' ? '已完成' : next === 'open' ? '重新打开' : next === 'archived' ? '已归档' : '开始处理' }); await load() } catch (e) { err.value = e.message }
}
async function addProgress(item) {
  const note = window.prompt(`为「${item.title}」追加进展`)
  if (!note?.trim()) return
  try { await post(`/work-items/${item.id}/progress`, { note: note.trim(), expectedVersion: item.version }); await load() } catch (e) { err.value = e.message }
}
async function showHistory(item) { progressItem.value = item; history.value = await get(`/work-items/${item.id}/progress`) }
onMounted(load)
</script>

<template>
  <div class="page col">
    <div class="page-header">
      <div class="page-heading"><span class="eyebrow">Action items</span><h1 class="page-title">我的待办</h1><span class="page-subtitle">统一记录个人与项目事项、来源、期限和进展</span></div>
      <button class="primary right" @click="show = true">快速记录</button>
    </div>
    <div class="toolbar todo-filters">
      <input v-model="q" placeholder="搜索事项、负责人或项目" />
      <select v-model="filter"><option value="">全部项目</option><option v-for="p in projects" :key="p.id" :value="p.id">{{ p.name }}</option></select>
      <select v-model="status"><option value="active">未结事项</option><option value="all">全部状态</option><option value="open">待办</option><option value="in_progress">进行中</option><option value="blocked">阻塞</option><option value="done">已完成</option><option value="cancelled">已取消</option><option value="archived">已归档</option></select>
      <button @click="load">刷新</button>
    </div>
    <div><span class="tag">{{ shown.length }} 项</span></div>
    <div v-if="err" class="err">{{ err }}</div>
    <div class="todo-list col">
      <div v-for="item in shown" :key="item.id" class="card todo-card" :class="{ overdue: item.isOverdue }">
        <div class="row wrap"><strong class="todo-title">{{ item.title }}</strong><span class="tag" :class="item.isOverdue ? 'bad' : item.status === 'done' ? 'ok' : item.status === 'blocked' ? 'warn' : ''">{{ item.statusLabel }}</span><span v-if="item.isOverdue" class="tag bad">已逾期</span><span class="tag">{{ item.priorityLabel }}</span><span class="right muted small">{{ sourceLabel[item.sourceKind] || item.sourceKind }}</span></div>
        <div class="todo-meta small"><span>{{ item.projectName }}</span><span v-if="item.owner">负责人 {{ item.owner }}</span><span v-if="item.dueAt">截止 {{ fmtTime(item.dueAt) }}</span><span>更新 {{ fmtTime(item.updatedAt) }}</span></div>
        <div v-if="item.detail" class="todo-detail small">{{ item.detail }}</div>
        <div class="row wrap todo-actions">
          <button v-if="item.status === 'open'" @click="setStatus(item, 'in_progress')">开始</button>
          <button v-if="!['done', 'cancelled', 'archived'].includes(item.status)" class="primary" @click="setStatus(item, 'done')">完成</button>
          <button v-if="['done', 'cancelled'].includes(item.status)" @click="setStatus(item, 'open')">重开</button>
          <button @click="addProgress(item)">追加进展</button>
          <button class="link" @click="showHistory(item)">进展历史</button>
          <button v-if="item.status !== 'archived'" class="link danger right" @click="setStatus(item, 'archived')">归档</button>
        </div>
      </div>
      <div v-if="!shown.length" class="card empty-state"><span class="empty-mark">✓</span><strong>{{ list.length ? '当前筛选没有事项' : '还没有事项' }}</strong><span>{{ list.length ? '调整项目、状态或关键词筛选' : '点击“快速记录”创建第一项工作' }}</span></div>
    </div>

    <div v-if="show" class="modal-bg" @click.self="show = false">
      <form class="modal col" @submit.prevent="create">
        <div class="page-heading"><span class="eyebrow">Quick capture</span><h2 class="modal-title">快速记录</h2><span class="page-subtitle">可记录个人事项，也可归属到项目</span></div>
        <label class="f"><span>事项标题</span><input v-model="form.title" placeholder="例如：周五前补齐客户续约数据" required /></label>
        <label class="f"><span>具体要求</span><textarea v-model="form.detail" rows="4" placeholder="背景、交付物或完成标准"></textarea></label>
        <div class="row form-row"><label class="f grow"><span>关联项目</span><select v-model="form.projectId"><option value="">个人事项</option><option v-for="p in projects" :key="p.id" :value="p.id">{{ p.name }}</option></select></label><label class="f grow"><span>负责人</span><input v-model="form.owner" placeholder="可留空" /></label></div>
        <div class="row form-row"><label class="f grow"><span>截止时间</span><input v-model="form.dueAt" type="datetime-local" /></label><label class="f grow"><span>优先级</span><select v-model="form.priority"><option value="low">低</option><option value="normal">普通</option><option value="high">高</option><option value="urgent">紧急</option></select></label></div>
        <div class="row modal-actions"><button type="button" @click="show = false">取消</button><button class="primary right">创建事项</button></div>
      </form>
    </div>

    <div v-if="progressItem" class="modal-bg" @click.self="progressItem = null">
      <div class="modal col"><div class="row"><h2 class="modal-title">进展历史</h2><button class="link right" @click="progressItem = null">关闭</button></div><strong>{{ progressItem.title }}</strong>
        <div v-if="!history.length" class="muted">还没有追加进展记录</div>
        <div v-for="entry in history" :key="entry.id" class="history-entry"><div class="small muted">{{ fmtTime(entry.createdAt) }} · {{ entry.actor }} · {{ entry.status }}</div><div>{{ entry.note }}</div></div>
      </div>
    </div>
  </div>
</template>
<style scoped>
.todo-filters input { min-width:260px;flex:1 }
.todo-filters select { width:auto;min-width:150px }
.todo-list { gap:12px }
.todo-card { display:flex;flex-direction:column;gap:10px }
.todo-card.overdue { border-color:color-mix(in srgb,var(--danger) 45%,var(--line)) }
.todo-title { font-size:1rem }
.todo-meta { display:flex;gap:6px 16px;flex-wrap:wrap;color:var(--muted) }
.todo-detail { color:var(--muted);white-space:pre-wrap;line-height:1.7 }
.todo-actions { padding-top:10px;border-top:1px solid var(--line) }
.modal-title { margin:0;font-size:1.4rem }
.modal-actions { padding-top:14px;border-top:1px solid var(--line) }
.history-entry { padding:10px 0;border-bottom:1px solid var(--line) }
.history-entry:last-child { border-bottom:0 }
@media (max-width:760px) { .todo-filters input { min-width:0 }.todo-filters select { flex:1;min-width:0 }.form-row { flex-direction:column;align-items:stretch } }
</style>
