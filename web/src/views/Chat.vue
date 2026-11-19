<script setup>
import { ref, computed, watch, onMounted, onBeforeUnmount, nextTick } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { get, post, patch, del, upload, fmtTime, fmtSize, uuidv4 } from '../api'
import { md } from '../md'
import { useAuth } from '../store'
import ProjectFactCard from '../components/ProjectFactCard.vue'

const route = useRoute(); const router = useRouter(); const auth = useAuth()
const convs = ref([]); const agents = ref([]); const projects = ref([]); const messages = ref([]); const runs = ref([])
const conv = ref(null); const input = ref(''); const files = ref([]); const agentId = ref(''); const projectId = ref('')
const live = ref(null); const showSettings = ref(false); const search = ref(''); const err = ref(''); const box = ref(null)
const attachments = ref([])
const facts = ref([]); const factHandled = ref({})
let es = null

const curAgent = computed(() => agents.value.find((a) => a.id === (conv.value?.agentId || agentId.value)))
const filtered = computed(() => convs.value.filter((c) => !search.value || (c.title || '').includes(search.value)))
const lastRun = computed(() => runs.value[0])
const canResume = computed(() => !live.value && lastRun.value && ['interrupted', 'failed', 'cancelled', 'partial'].includes(lastRun.value.status) && lastRun.value.checkpoint !== undefined)
const busy = computed(() => !!live.value)

// 交付验收（与运行状态正交）：跑完了 ≠ 交付被验收通过
const accLabel = { passed: '已通过', failed: '未通过', pending: '待验收', unknown: '待核对', blocked: '资料不足' }
const levelLabel = { complete: '已完成', partial: '部分完成', undetermined: '完成度待定' }
const acceptance = computed(() => {
  const r = lastRun.value
  if (!r || !r.acceptanceStatus || r.acceptanceStatus === 'not_requested') return null
  return { status: r.acceptanceStatus, label: accLabel[r.acceptanceStatus] || r.acceptanceStatus, level: r.completionLevel, issues: r.acceptanceIssues || [] }
})

// ===== 项目要素卡（0.9.5）：Agent 交上来的要素，人确认后才补进项目 =====
// 要素卡是个人级的、跨对话的：列表一次拉全，再按 sourceRunId 归位到对应的运行/助手消息。
/**
 * 要素卡列表：个人级、跨对话，页面加载时拉一次，运行结束后再刷一次。
 *
 * **只显示当前对话产出的卡**：别处对话的待确认卡跑来这里会让人误以为它跟当前话题有关，
 * 那些去「项目要素」页看。已处理过的卡留在原地（factHandled），显示落地结果。
 */
const shownFacts = computed(() => facts.value.filter((c) => {
  if (!(c.status === 'pending' || factHandled.value[c.id])) return false
  return !c.sourceConversationId || c.sourceConversationId === conv.value?.id
}))

/** 时间戳解析：.NET 给的是 7 位小数，截到毫秒更稳。 */
function parseTs(s) { return Date.parse(String(s || '').replace(/(\.\d{3})\d+/, '$1')) }

/** 要素卡 → 该次运行产出的助手消息下标；对不上返回 -1。 */
function runToMsgIndex(runId) {
  if (!runId) return -1
  const r = runs.value.find((x) => x.id === runId)
  if (!r) return -1
  const start = parseTs(r.startedAt)
  if (Number.isNaN(start)) return -1
  // 运行没结束（还在跑/被中断）时，用下一次运行的开始时间兜住区间，别把别的运行的消息算进来
  let end = r.endedAt ? parseTs(r.endedAt) : NaN
  if (Number.isNaN(end)) {
    const starts = runs.value.filter((x) => x.id !== runId).map((x) => parseTs(x.startedAt)).filter((t) => !Number.isNaN(t) && t > start)
    end = starts.length ? Math.min(...starts) : Infinity
  }
  let idx = -1
  for (let i = 0; i < messages.value.length; i++) {
    const m = messages.value[i]
    if (m.role !== 'assistant' || !(m.content || '').trim()) continue
    const ts = parseTs(m.ts)
    if (Number.isNaN(ts)) continue
    if (ts >= start && ts <= end) idx = i
  }
  return idx
}

/** 要素卡归位：实时运行里的、对应到助手消息的、其余兜底（不猜）。 */
const factPlacement = computed(() => {
  const byMsg = new Map(); const liveCards = []; const fallback = []
  const liveId = live.value?.runId || ''
  for (const c of shownFacts.value) {
    if (liveId && c.sourceRunId === liveId) { liveCards.push(c); continue }
    const idx = runToMsgIndex(c.sourceRunId)
    if (idx >= 0) { if (!byMsg.has(idx)) byMsg.set(idx, []); byMsg.get(idx).push(c) }
    else fallback.push(c)
  }
  return { byMsg, live: liveCards, fallback }
})

/** 要素卡不是当前对话产出的，标一下来源，免得以为是自己这个对话跑出来的。 */
function factHint(c) {
  const cid = c.sourceConversationId
  if (!cid) return '来自后台运行'
  if (cid === conv.value?.id) return ''
  const other = convs.value.find((x) => x.id === cid)
  return other ? `来自对话「${other.title || '新对话'}」` : '来自其它对话'
}

/** 落地/丢弃后就地更新这张卡，并留在原地显示结果。 */
function onFactChanged(r) {
  const card = r?.card || r
  if (!card?.id) return
  facts.value = facts.value.map((c) => (c.id === card.id ? { ...c, ...card, candidates: c.candidates || [] } : c))
  factHandled.value = { ...factHandled.value, [card.id]: true }
}

/** 要素卡列表：个人级、跨对话，页面加载时拉一次，运行结束后再刷一次。 */
async function loadFacts() {
  try { facts.value = await get('/project-facts') } catch { facts.value = [] }
}

const items = computed(() => {
  const out = []
  const byMsg = factPlacement.value.byMsg
  for (let i = 0; i < messages.value.length; i++) {
    const m = messages.value[i]
    if (m.role === 'user') out.push({ kind: 'user', m })
    else if (m.role === 'assistant') {
      if (m.content?.trim()) out.push({ kind: 'assistant', m })
      // 交付附件卡片：attach_file 调用被持久化在助手消息的 toolCalls 里，
      // 运行结束后（刷新页面、重新打开对话）据此重建卡片——实时 SSE 流只在运行中效。
      for (const a of attachedFiles(m)) out.push({ kind: 'file', a })
      // 该次运行产出的要素卡：跟在对应助手消息后面
      for (const c of byMsg.get(i) || []) out.push({ kind: 'fact', card: c })
    }
  }
  return out
})

/** 从助手消息的 toolCalls 中取出 attach_file 登记的交付文件（path + note）。 */
function attachedFiles(m) {
  const out = []
  for (const c of m.toolCalls || []) {
    if (c.name !== 'attach_file') continue
    try {
      const a = JSON.parse(c.arguments || '{}')
      if (!a.path) continue
      out.push({ path: a.path, name: a.path.split('/').pop(), note: a.note || '' })
    } catch { /* 参数不是合法 JSON，忽略 */ }
  }
  return out
}

// 工具调用跨助手消息、跨运行汇总；实时事件也只更新这一行，不再插入工具卡片。
const toolHistory = computed(() => {
  const all = []
  for (const m of messages.value) for (const call of (m.toolCalls || [])) all.push({ call })
  for (const b of (live.value?.blocks || [])) if (b.t === 'tool') all.push(b)
  return all
})
const liveItems = computed(() => (live.value?.blocks || [])
  // 空文本块不渲染：模型流式重试（rewind）后可能留下空壳，渲染出来就是一条没内容的白条
  .filter((b) => b.t !== 'tool' && !(b.t === 'text' && !(b.text || '').trim())))

/** 工具调用一行摘要：按工具名归并计数（skill/规范读取也在这里体现）。 */
function toolBreakdown(tools) {
  const c = {}
  for (const t of tools) {
    const n = t.call ? t.call.name : t.name
    c[n] = (c[n] || 0) + 1
  }
  return Object.entries(c).map(([n, k]) => `${n}×${k}`).join(' · ')
}

// ===== 产物交付区：本次对话产出的全部文件，直接给下载链接 =====
const deliverables = computed(() => {
  const map = new Map()
  const put = (path, note, delivered) => {
    if (!path) return
    const p = path.replace(/^\/+/, '')
    const cur = map.get(p)
    if (cur) { if (note && !cur.note) cur.note = note; cur.delivered = cur.delivered || delivered; return }
    map.set(p, { path: p, name: p.split('/').pop(), note: note || '', delivered: !!delivered })
  }
  // ① attach_file 登记的交付物（带说明）
  for (const m of messages.value) for (const a of attachedFiles(m)) put(a.path, a.note, true)
  // ② 运行产物清单（未 attach 的过程文件也在列，可下载）
  for (const r of runs.value) for (const p of (r.artifacts || [])) put(p, '', false)
  // ③ 实时流里的产物
  for (const b of (live.value?.blocks || [])) if (b.t === 'artifact') put(b.path, b.note, true)
  return [...map.values()].sort((a, b) => (b.delivered - a.delivered) || a.path.localeCompare(b.path))
})
const deliveredCount = computed(() => deliverables.value.filter((d) => d.delivered).length)

// 文件大小：借 workspace/tree 拿（按父目录取一次，缓存）
const fileSizes = ref({})
const sizeDirs = new Set()
async function loadFileSizes(paths) {
  const dirs = [...new Set(paths.map((p) => (p.includes('/') ? p.slice(0, p.lastIndexOf('/')) : '')))]
  for (const d of dirs) {
    if (sizeDirs.has(d)) continue
    sizeDirs.add(d)
    try {
      const list = await get('/workspace/tree' + (d ? `?path=${encodeURIComponent(d)}` : ''))
      for (const e of list) fileSizes.value = { ...fileSizes.value, [e.path]: e.size }
    } catch { /* 取不到大小就不显示 */ }
  }
}
function sizeOf(p) { return fileSizes.value[p] }
function toggleZone() { if (deliverables.value.length) loadFileSizes(deliverables.value.map((d) => d.path)) }

async function loadConvs() { convs.value = await get('/conversations') }
async function loadConv(id) {
  closeStream(); live.value = null
  if (!id) { conv.value = null; messages.value = []; runs.value = []; return }
  conv.value = await get(`/conversations/${id}`)
  messages.value = await get(`/conversations/${id}/messages`)
  runs.value = await get(`/conversations/${id}/runs`)
  projectId.value = conv.value.projectId || ''
  const r = runs.value[0]
  if (r && ['queued', 'running'].includes(r.status)) attach(r.id)
  scroll()
}
function scroll() { nextTick(() => { if (box.value) box.value.scrollTop = box.value.scrollHeight }) }
function closeStream() { if (es) { es.close(); es = null } }

function attach(runId) {
  live.value = { runId, blocks: [], status: 'running', usage: null, queue: null }
  let seq = 0
  es = new EventSource(`/api/v1/runs/${runId}/events`)
  const L = live.value
  const lastText = () => { const b = L.blocks[L.blocks.length - 1]; return b?.t === 'text' ? b : (L.blocks.push({ t: 'text', text: '' }), L.blocks[L.blocks.length - 1]) }
  const on = (type, fn) => es.addEventListener(type, (e) => { try { fn(JSON.parse(e.data)) } catch {} scroll() })
  on('message.delta', (d) => { if (!d.text) return; lastText().text += d.text })
  // 回退（模型流式重试时撤回已输出的字）：
  // ① 必须从**后往前找文本块**，不能新建 —— 新建会留下一条空白卡片；
  // ② 可能跨多个文本块（思考块会插在文本块中间），所以要逐块扣字符直到扣够。
  on('message.rewind', (d) => {
    let n = d.chars || 0
    if (n <= 0) return
    for (let i = L.blocks.length - 1; i >= 0 && n > 0; i--) {
      const b = L.blocks[i]
      if (b.t !== 'text') continue
      const keep = Math.max(0, b.text.length - n)
      n -= (b.text.length - keep)
      b.text = b.text.slice(0, keep)
    }
  })
  on('reasoning.delta', (d) => { let b = L.blocks.find((x) => x.t === 'reason'); if (!b) { b = { t: 'reason', text: '' }; L.blocks.push(b) } b.text += d.text })
  on('tool.started', (d) => L.blocks.push({ t: 'tool', callId: d.callId, name: d.name, args: d.args, status: 'running' }))
  on('tool.finished', (d) => {
    const b = L.blocks.find((x) => x.t === 'tool' && x.callId === d.callId); if (b) Object.assign(b, { status: d.status, ms: d.ms, summary: d.summary })
    // Agent 交上来要素卡时立刻拉一次，实时块区域就能看到待确认的卡
    if (d.name === 'submit_project_facts') loadFacts()
  })
  on('receipt', (d) => L.blocks.push({ t: 'receipt', ...d }))
  on('confirm.required', (d) => L.blocks.push({ t: 'confirm', ...d, done: false }))
  on('confirm.resolved', (d) => { const b = L.blocks.find((x) => x.t === 'confirm' && x.callId === d.callId); if (b) Object.assign(b, { done: true, approved: d.approved }) })
  on('artifact', (d) => L.blocks.push({ t: 'artifact', ...d }))
  on('subrun.started', (d) => L.blocks.push({ t: 'sub', ...d, status: 'running' }))
  on('subrun.finished', (d) => { const b = L.blocks.find((x) => x.t === 'sub' && x.runId === d.runId); if (b) b.status = d.status })
  on('run.notice', (d) => L.blocks.push({ t: 'notice', text: d.text }))
  on('run.state', (d) => {
    L.status = d.state
    L.queue = d.state === 'queued' ? { position: d.queuePosition || null, queued: d.queuedRuns, running: d.runningRuns, limit: d.globalLimit } : null
  })
  on('usage', (d) => { L.usage = d })
  on('run.finished', async (d) => { closeStream(); L.finished = d; await loadConv(conv.value.id); loadConvs(); loadFacts() })
  es.onerror = () => { if (es && es.readyState === EventSource.CLOSED) { closeStream(); live.value = null } }
}

async function send() {
  const text = input.value.trim(); if (!text || busy.value) return
  err.value = ''
  try {
    if (!conv.value) {
      const c = await post('/conversations', { agentId: agentId.value || undefined, projectId: projectId.value || undefined })
      conv.value = c; router.replace(`/chat/${c.id}`); await loadConvs()
    }
    const ids = []
    const uploaded = []
    const failed = []
    for (const f of files.value) {
      try {
        const a = await upload(`/conversations/${conv.value.id}/attachments`, f)
        ids.push(a.id); uploaded.push({ id: a.id, fileName: f.name, size: f.size, mime: f.type })
      } catch (e) { failed.push(`${f.name}（${e.message}）`) }
    }
    // 附件失败必须让用户看见，不能悄悄消失
    if (failed.length) err.value = `${failed.length} 个附件添加失败：${failed.join('；')}`
    if (files.value.length && !ids.length) return
    const key = uuidv4()
    const r = await fetch(`/api/v1/conversations/${conv.value.id}/runs`, { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'Idempotency-Key': key, 'X-CSRF-Token': auth.me.csrf }, body: JSON.stringify({ text, attachmentIds: ids }) })
    const j = await r.json(); if (!r.ok) throw new Error(j.message)
    messages.value.push({ id: 'tmp', role: 'user', content: text, attachments: uploaded })
    input.value = ''; files.value = []
    attach(j.runId)
  } catch (e) { err.value = e.message }
}

async function stop() { if (live.value) await post(`/runs/${live.value.runId}/cancel`) }
async function resume() { const j = await post(`/runs/${lastRun.value.id}/resume`); attach(j.runId) }
async function confirm(b, approve) { try { await post(`/runs/${live.value.runId}/confirmations/${b.callId}`, { approve, hash: b.hash }) } catch (e) { err.value = e.message } }
async function newChat() { router.push('/chat'); conv.value = null; messages.value = []; runs.value = [] }
async function delConv(c) { if (!confirmDlg(`删除对话「${c.title || '新对话'}」？`)) return; try { await del(`/conversations/${c.id}`); await loadConvs(); if (conv.value?.id === c.id) newChat() } catch (e) { err.value = e.message } }
const confirmDlg = (m) => window.confirm(m)
async function loadAttachments() {
  if (!conv.value) { attachments.value = []; return }
  try { attachments.value = await get(`/conversations/${conv.value.id}/attachments`) } catch { attachments.value = [] }
}
async function removeAttachment(a) {
  if (!confirmDlg(`删除附件「${a.fileName}」？`)) return
  try { await del(`/attachments/${a.id}`); await loadAttachments() } catch (e) { err.value = e.message }
}
async function openSettings() { showSettings.value = true; await loadAttachments() }
async function saveSettings() {
  await patch(`/conversations/${conv.value.id}`, { customPrompt: conv.value.customPrompt || '', title: conv.value.title, modelId: conv.value.modelId || '', projectId: projectId.value })
  showSettings.value = false; await loadConv(conv.value.id); loadConvs()
}
async function setProject() { if (conv.value) { await patch(`/conversations/${conv.value.id}`, { projectId: projectId.value }); conv.value.projectId = projectId.value || null } }
function pick(e) { files.value.push(...e.target.files); e.target.value = '' }
function onKey(e) { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); send() } }

onMounted(async () => {
  agents.value = await get('/agents'); projects.value = await get('/projects'); await loadConvs()
  agentId.value = (agents.value.find((a) => a.id === auth.me.lastAgentId) || agents.value[0])?.id || ''
  await loadConv(route.params.id)
  loadFacts()
})
watch(() => route.params.id, (id) => { if (id !== conv.value?.id) loadConv(id) })
onBeforeUnmount(closeStream)
</script>

<template>
  <div class="chat-layout row">
    <aside class="chat-sidebar hide-sm col">
      <button class="primary new-chat" @click="newChat">新建对话</button>
      <input v-model="search" class="conversation-search" placeholder="搜索对话" />
      <div class="conversation-list col">
        <div v-for="c in filtered" :key="c.id" class="conversation-item row" :class="{ active:c.id === conv?.id }">
          <router-link :to="`/chat/${c.id}`" class="grow">{{ c.pinned ? '📌 ' : '' }}{{ c.title || '新对话' }}</router-link>
          <button class="link danger delete-conversation" title="删除" @click="delConv(c)">×</button>
        </div>
      </div>
      <div v-if="!filtered.length" class="muted small empty-conversations">暂无对话</div>
    </aside>

    <section class="chat-main col grow">
      <div class="chat-topbar row">
        <template v-if="!conv">
          <span class="muted">Agent</span>
          <select v-model="agentId" style="width:200px"><option v-for="a in agents" :key="a.id" :value="a.id">{{ a.name }}</option></select>
        </template>
        <strong v-else>{{ curAgent?.name || 'Agent' }}</strong>
        <span class="muted small hide-sm">{{ curAgent?.description }}</span>
        <span class="right muted small">关联项目</span>
        <select v-model="projectId" style="width:180px" @change="setProject"><option value="">（无）</option><option v-for="p in projects" :key="p.id" :value="p.id">{{ p.name }}</option></select>
        <button v-if="conv" @click="openSettings">对话设置</button>
      </div>

      <!-- 产物交付区：本次对话产出的全部文件，展开即可直接下载 -->
      <details v-if="deliverables.length" class="delivery-zone" @toggle="toggleZone">
        <summary class="row" style="cursor:pointer">
          <b>📦 产物交付区</b>
          <span class="tag" :class="deliveredCount ? 'ok' : 'warn'">{{ deliverables.length }} 个文件</span>
          <span v-if="deliveredCount" class="muted small">其中 {{ deliveredCount }} 个已交付</span>
          <span class="right muted small">点击展开下载</span>
        </summary>
        <div class="row wrap" style="gap:6px;padding:6px 0">
          <a v-for="d in deliverables" :key="d.path" class="tag" :href="`/api/v1/files/download?path=${encodeURIComponent(d.path)}`" target="_blank"
             :title="d.note || d.path" :style="d.delivered ? 'border-color:var(--ok)' : ''">
            📄 {{ d.name }}
            <span v-if="sizeOf(d.path)" class="muted small">{{ fmtSize(sizeOf(d.path)) }}</span>
            <span v-if="d.delivered" class="tag ok" style="margin-left:4px">已交付</span>
          </a>
        </div>
      </details>

      <div ref="box" class="chat-stream grow">
        <div v-if="!items.length && !live" class="chat-empty muted">
          <div class="chat-empty-mark">YG</div>
          <h2>{{ curAgent?.name || '选择一个 Agent 开始对话' }}</h2><div>{{ curAgent?.description }}</div>
          <div class="chat-empty-hint">输入你的研究任务，Agent 会协助检索、分析并整理交付物</div>
        </div>
        <div class="message-list col">
          <div v-if="live?.status === 'queued'" class="card small" style="border-color:var(--warn)">
            ⏳ 任务已进入全局排队队列<span v-if="live.queue?.position">，当前第 {{ live.queue.position }} 位</span>。
            <span class="muted">系统正在运行 {{ live.queue?.running ?? '—' }} / {{ live.queue?.limit ?? '—' }} 个任务，排队 {{ live.queue?.queued ?? '—' }} 个；名额释放后会按提交顺序自动开始。</span>
          </div>
          <div v-if="toolHistory.length" class="card small row" style="white-space:nowrap" :title="toolBreakdown(toolHistory)">
            <span class="grow" style="overflow:hidden;text-overflow:ellipsis">🔧 工具调用共 {{ toolHistory.length }} 次 <span class="muted">{{ toolBreakdown(toolHistory) }}</span></span>
          </div>
          <template v-for="(it, i) in items" :key="i">
            <div v-if="it.kind === 'user'" class="message-card user-message">{{ it.m.content }}
              <div v-for="a in it.m.attachments || []" :key="a.id || a.fileName" class="tag">📎
                <a v-if="a.id" :href="`/api/v1/attachments/${a.id}/download`" target="_blank" :title="a.size ? `大小 ${fmtSize(a.size)}` : '下载附件'">{{ a.fileName }}</a>
                <span v-else :title="a.size ? `大小 ${fmtSize(a.size)}` : ''">{{ a.fileName }}</span>
                <span v-if="a.size" class="muted small"> {{ fmtSize(a.size) }}</span></div></div>
            <div v-else-if="it.kind === 'assistant'" class="message-card assistant-message md" v-html="md(it.m.content)"></div>
            <div v-else-if="it.kind === 'file'" class="card small">📎 <a :href="`/api/v1/files/download?path=${encodeURIComponent(it.a.path)}`" target="_blank">{{ it.a.name }}</a> <span class="muted">{{ it.a.note }}</span></div>
            <ProjectFactCard v-else-if="it.kind === 'fact'" :card="it.card" :hint="factHint(it.card)" @changed="onFactChanged" />
          </template>

          <div v-if="acceptance" class="card small" :style="{ borderColor: acceptance.status === 'passed' ? 'var(--ok)' : 'var(--warn)' }">
            交付验收：<b>{{ acceptance.label }}</b>
            <span class="muted">（{{ levelLabel[acceptance.level] || acceptance.level }}）</span>
            <div v-if="acceptance.issues.length" class="small muted" style="margin-top:4px">
              <div v-for="(x, i) in acceptance.issues" :key="i">· {{ x }}</div>
            </div>
          </div>

          <template v-if="live">
            <template v-for="(b, i) in liveItems" :key="i">
              <div v-if="b.t === 'text'" class="message-card assistant-message md" v-html="md(b.text)"></div>
              <details v-else-if="b.t === 'reason'" class="card small muted"><summary>思考中…</summary><pre style="white-space:pre-wrap">{{ b.text }}</pre></details>
              <div v-else-if="b.t === 'receipt'" class="card small" style="border-color:var(--ok)">✅ {{ b.summary }} <router-link v-if="b.projectId" :to="`/projects/${b.projectId}`">查看项目</router-link></div>
              <div v-else-if="b.t === 'confirm'" class="card" style="border-color:var(--warn)">
                <div><b>需要你确认</b>：{{ b.tool }} <code class="small">{{ b.summary }}</code></div>
                <div v-if="!b.done" class="row"><button class="primary" @click="confirm(b, true)">同意</button><button @click="confirm(b, false)">拒绝</button></div>
                <div v-else class="muted">{{ b.approved ? '已同意' : '已拒绝' }}</div></div>
              <div v-else-if="b.t === 'artifact'" class="card small">📎 <a :href="`/api/v1/files/download?path=${encodeURIComponent(b.path)}`" target="_blank">{{ b.name }}</a> <span class="muted">{{ b.note }}</span></div>
              <div v-else-if="b.t === 'sub'" class="card small">🤝 子 Agent「{{ b.agent }}」<span class="tag">{{ b.status }}</span> <span class="muted">{{ b.task }}</span></div>
              <div v-else-if="b.t === 'notice'" class="muted small">{{ b.text }}</div>
            </template>
            <!-- 实时运行里的要素卡：Agent 刚交上来，还在这次运行里 -->
            <ProjectFactCard v-for="c in factPlacement.live" :key="c.id" :card="c" :hint="factHint(c)" @changed="onFactChanged" />
            <div class="muted small">{{ live.status === 'queued' ? '排队中…' : '运行中…' }}<span v-if="live.usage"> · 本次用量 {{ live.usage.input }}/{{ live.usage.output }} tokens</span></div>
          </template>
          <div v-if="canResume" class="card row" style="border-color:var(--warn)">上次运行{{ lastRun.status === 'interrupted' ? '被中断' : lastRun.status === 'cancelled' ? '已停止' : lastRun.status === 'partial' ? '部分完成' : '失败' }}：{{ lastRun.error || '' }}<button class="primary right" @click="resume">接续</button></div>

          <!-- 对不上具体运行的要素卡：统一放在消息区末尾，不猜它属于哪条消息 -->
          <div v-if="factPlacement.fallback.length" class="col">
            <div class="muted small">以下要素卡待你确认</div>
            <ProjectFactCard v-for="c in factPlacement.fallback" :key="c.id" :card="c" :hint="factHint(c)" @changed="onFactChanged" />
          </div>
        </div>
      </div>

      <div class="chat-composer">
        <div v-if="err" class="err small" role="alert">{{ err }}</div>
        <div class="row wrap"><span v-for="(f, i) in files" :key="i" class="tag">📎 {{ f.name }} <button class="link" @click="files.splice(i, 1)">×</button></span></div>
        <div class="composer-panel">
          <div class="row composer-row">
            <label class="attachment-button" title="添加附件">📎<input type="file" multiple hidden @change="pick" /></label>
            <textarea v-model="input" rows="2" class="grow composer-input" placeholder="输入消息，Enter 发送，Shift+Enter 换行" :disabled="busy" @keydown="onKey"></textarea>
            <button v-if="busy" class="danger send-button" @click="stop">停止</button>
            <button v-else class="primary send-button" :disabled="!input.trim()" @click="send">发送</button>
          </div>
          <div class="composer-hint">Enter 发送 · Shift + Enter 换行</div>
        </div>
      </div>
    </section>

    <div v-if="showSettings && conv" class="modal-bg" @click.self="showSettings = false">
      <div class="modal col">
        <h3 style="margin:0">对话设置</h3>
        <label class="f"><span>标题</span><input v-model="conv.title" /></label>
        <label class="f"><span>附加条件（本对话专属，优先级最高）</span><textarea v-model="conv.customPrompt" rows="4"></textarea></label>
        <label v-if="curAgent?.models?.length" class="f"><span>模型</span>
          <select v-model="conv.modelId"><option :value="null">默认</option><option v-for="m in curAgent.models" :key="m.id" :value="m.id">{{ m.name }}</option></select></label>
        <div class="muted small">创建于 {{ fmtTime(conv.createdAt) }} · Agent 版本 v{{ conv.agentVersion }}</div>
        <div class="col" style="gap:4px">
          <b class="small">附件（{{ attachments.length }}）</b>
          <div v-if="!attachments.length" class="muted small">本对话还没有附件</div>
          <div v-for="a in attachments" :key="a.id" class="row small">
            📎 <a :href="a.downloadUrl" target="_blank">{{ a.fileName }}</a>
            <span class="muted">{{ fmtSize(a.size) }}</span>
            <span v-if="a.extractStatus && a.extractStatus !== 'done'" class="tag warn">抽取：{{ a.extractStatus }}</span>
            <button class="link right" @click="removeAttachment(a)">删除</button>
          </div>
        </div>
        <div class="row"><button class="primary" @click="saveSettings">保存</button><button @click="showSettings = false">取消</button></div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.chat-layout { height:100%;align-items:stretch;gap:0 }
.chat-sidebar { width:260px;flex:none;padding:16px 12px;background:color-mix(in srgb,var(--panel) 72%,transparent);border-right:1px solid var(--line);overflow:hidden }
.new-chat { width:100% }
.conversation-search { margin:2px 0 4px }
.conversation-list { gap:4px;overflow:auto;min-height:0;padding-right:2px }
.conversation-item { gap:5px;padding:7px 8px;border-radius:9px;color:var(--muted);transition:background .16s ease,color .16s ease }
.conversation-item:hover { background:var(--panel2);color:var(--text) }
.conversation-item.active { background:var(--accent-soft);color:var(--accent) }
.conversation-item a { overflow:hidden;white-space:nowrap;text-overflow:ellipsis;color:inherit;font-size:.88rem }
.delete-conversation { opacity:0;flex:none;font-size:1.05rem }
.conversation-item:hover .delete-conversation,.conversation-item.active .delete-conversation { opacity:1 }
.empty-conversations { padding:18px 6px;text-align:center }
.chat-main { min-width:0;padding:0;gap:0 }
.chat-topbar { min-height:58px;padding:10px 18px;background:var(--panel);border-bottom:1px solid var(--line);gap:12px }
.chat-topbar>strong { white-space:nowrap }
.chat-topbar select { max-width:200px;min-height:36px;padding-top:6px;padding-bottom:6px }
.delivery-zone { padding:8px 18px;background:var(--panel);border-bottom:1px solid var(--line) }
.chat-stream { overflow:auto;padding:24px 20px;scroll-behavior:smooth }
.message-list { max-width:880px;margin:0 auto;gap:16px }
.chat-empty { max-width:580px;margin:10vh auto 0;text-align:center;display:flex;flex-direction:column;align-items:center;gap:10px }
.chat-empty-mark { display:grid;place-items:center;width:58px;height:58px;margin-bottom:6px;border-radius:18px;background:var(--gradient);color:#fff;font-weight:800;box-shadow:0 12px 30px color-mix(in srgb,var(--accent) 25%,transparent) }
.chat-empty h2 { margin:0;color:var(--text);font-size:1.45rem;letter-spacing:-.025em }
.chat-empty-hint { margin-top:8px;font-size:.82rem }
.message-card { padding:15px 18px;border-radius:16px;line-height:1.75;overflow-wrap:anywhere }
.user-message { align-self:flex-end;max-width:82%;background:var(--gradient);color:#fff;white-space:pre-wrap;border-bottom-right-radius:5px;box-shadow:0 8px 22px color-mix(in srgb,var(--accent) 18%,transparent) }
.user-message a { color:#fff;text-decoration:underline }
.user-message .tag { background:#ffffff20;border-color:#ffffff35;color:#fff }
.user-message .muted { color:#ffffffbb }
.assistant-message { align-self:flex-start;width:100%;background:var(--panel);border:1px solid var(--line);border-bottom-left-radius:5px;box-shadow:var(--shadow-sm) }
.chat-composer { padding:12px 18px 10px;background:var(--panel);border-top:1px solid var(--line) }
.composer-panel { max-width:900px;margin:6px auto 0;padding:10px 12px 6px;border:1px solid var(--line);border-radius:15px;background:var(--panel);box-shadow:0 5px 20px #25385808;transition:border-color .18s ease,box-shadow .18s ease }
.composer-panel:focus-within { border-color:var(--accent);box-shadow:0 0 0 3px color-mix(in srgb,var(--accent) 10%,transparent) }
.composer-row { align-items:flex-end;gap:10px }
.composer-input { min-height:48px;max-height:180px;padding:5px 2px;border:0;border-radius:0;resize:none;background:transparent;box-shadow:none }
.composer-input:hover,.composer-input:focus { border:0;box-shadow:none }
.attachment-button { display:grid;place-items:center;width:34px;height:34px;margin-bottom:4px;border-radius:9px;cursor:pointer;color:var(--muted) }
.attachment-button:hover { background:var(--panel2);color:var(--accent) }
.send-button { min-width:66px;margin-bottom:2px }
.composer-hint { padding-left:44px;color:var(--muted);font-size:.68rem;opacity:.8 }
@media (max-width:760px) {
  .chat-topbar { flex-wrap:wrap;padding:9px 12px;gap:8px }
  .chat-topbar .right { margin-left:0 }
  .chat-topbar select { max-width:160px }
  .chat-stream { padding:16px 10px }
  .message-list { gap:12px }
  .user-message { max-width:92% }
  .message-card { padding:13px 14px }
  .chat-composer { padding:9px 10px 7px }
  .composer-hint { display:none }
  .composer-panel { margin-top:4px }
}
</style>
