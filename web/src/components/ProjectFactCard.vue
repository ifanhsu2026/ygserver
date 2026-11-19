<script setup>
import { ref, computed, watch } from 'vue'
import { post, fmtTime } from '../api'

// 要素卡：Agent 交上来的项目要素，人确认后才补进已有项目或新建项目。
// 卡片本身是自足的（自带操作与多候选选择框），对话页和「项目要素」页共用。
const props = defineProps({
  card: { type: Object, required: true },
  hint: { type: String, default: '' },
})
const emit = defineEmits(['changed'])

const busy = ref(false); const err = ref(''); const result = ref(null)
const picking = ref(false); const pickTarget = ref('')

const STATUS = { pending: '待确认', applied: '已落地', discarded: '已丢弃' }
const statusLabel = computed(() => STATUS[props.card.status] || props.card.status)
const statusCls = computed(() => props.card.status === 'pending' ? 'warn' : props.card.status === 'applied' ? 'ok' : '')
// 卡片来源（0.15.0）：一眼看出这张卡是 Agent 交的、检索后自动开的，还是收尾兜底开的
const SOURCE_KINDS = { agent: 'Agent 提交', search: '检索自动', auto: '自动兜底' }
const sourceKindLabel = computed(() => SOURCE_KINDS[props.card.sourceKind] || '')
const sourceKindCls = computed(() => props.card.sourceKind === 'agent' ? '' : 'warn')
const pending = computed(() => props.card.status === 'pending')
const candidates = computed(() => props.card.candidates || [])
// fields 只含非空字段，这里再判一次空值，避免渲染出 undefined
const fields = computed(() => (props.card.fields || []).filter((f) => f && f.value !== null && f.value !== undefined && f.value !== ''))
const title = computed(() => {
  const c = props.card.companyName || props.card.name || '未命名项目'
  return props.card.name && props.card.name !== props.card.companyName ? `${c} · ${props.card.name}` : c
})
const matchHint = computed(() => {
  const n = candidates.value.length
  if (n === 0) return '没有匹配到已有项目，可新建'
  if (n === 1) return `建议关联到「${candidates.value[0].name}」`
  return `匹配到 ${n} 个同名项目，请选择要补进哪一个`
})

// 列表里的卡换了一张（组件被复用）时，把上一张的结果清掉，别张冠李戴
watch(() => props.card.id, () => { result.value = null; err.value = ''; picking.value = false })

async function act(fn) {
  if (busy.value) return
  busy.value = true; err.value = ''
  try { await fn() } catch (e) { err.value = e.message } finally { busy.value = false }
}

/** 补进指定项目（只补空字段，不覆盖已有值）。 */
async function applyLink(targetId) {
  picking.value = false
  await act(async () => {
    const r = await post(`/project-facts/${props.card.id}/apply`, { mode: 'link', targetProjectId: targetId })
    result.value = { text: '已补进项目', projectId: r.projectId, projectName: r.projectName }
    emit('changed', r)
  })
}
/** 关联并补全：命中唯一直接用；命中多个必须人挑（不默认第一个）；没有命中则只能新建。 */
function onLink() {
  const n = candidates.value.length
  if (n === 0) { err.value = '没有匹配到已有项目，可新建'; return }
  if (n === 1) { applyLink(candidates.value[0].id); return }
  pickTarget.value = ''; picking.value = true
}
async function onCreate() {
  await act(async () => {
    const r = await post(`/project-facts/${props.card.id}/apply`, { mode: 'create' })
    result.value = { text: '已新建项目', projectId: r.projectId, projectName: r.projectName }
    emit('changed', r)
  })
}
async function onDiscard() {
  if (!window.confirm('丢弃这张要素卡？')) return
  await act(async () => {
    const r = await post(`/project-facts/${props.card.id}/discard`)
    result.value = { text: '已丢弃' }
    emit('changed', r)
  })
}
</script>

<template>
  <div class="fact-card card col" :class="card.status">
    <div class="fact-header row wrap">
      <div class="fact-title"><strong>{{ title }}</strong><span v-if="hint" class="fact-hint">{{ hint }}</span></div>
      <span v-if="sourceKindLabel" class="tag source-kind" :class="sourceKindCls">{{ sourceKindLabel }}</span>
      <span class="tag" :class="statusCls">{{ statusLabel }}</span>
      <span class="fact-time right">{{ fmtTime(card.createdAt) }}</span>
    </div>

    <div v-if="fields.length" class="fact-fields">
      <div v-for="f in fields" :key="f.key" class="fact-field"><span>{{ f.label }}</span><strong>{{ f.value }}</strong></div>
    </div>

    <div class="fact-source">
      <span class="source-label">来源依据</span>
      <div v-if="card.sourceArtifact" class="source-artifact">{{ card.sourceArtifact }}</div>
      <div v-if="card.sourceQuote" class="source-quote">“{{ card.sourceQuote }}”</div>
      <div v-if="!card.sourceArtifact && !card.sourceQuote" class="muted">未标注出处</div>
    </div>

    <div v-if="pending" class="match-hint"><span>匹配建议</span>{{ matchHint }}<small>仅补充空字段，不覆盖已有内容</small></div>

    <div v-if="result" class="fact-result row wrap">
      <span class="tag" :class="result.projectId ? 'ok' : ''">{{ result.text }}</span>
      <span v-if="result.projectName">{{ result.projectName }}</span>
      <router-link v-if="result.projectId" :to="`/projects/${result.projectId}`">查看项目</router-link>
    </div>
    <div v-else-if="card.status === 'applied' && card.appliedProjectId" class="fact-result row wrap">
      <span class="tag ok">已落地</span>
      <router-link :to="`/projects/${card.appliedProjectId}`">查看项目</router-link>
      <span v-if="card.filledFields?.length" class="muted small">已补全：{{ card.filledFields.join('、') }}</span>
    </div>
    <div v-else-if="card.status === 'discarded'" class="muted small">这张要素卡已丢弃，不会再写入项目</div>

    <div v-if="err" class="err small">{{ err }}</div>

    <div v-if="pending" class="fact-actions row wrap">
      <button class="primary" :disabled="busy || !candidates.length" @click="onLink">{{ busy ? '处理中…' : '关联并补全' }}</button>
      <button :disabled="busy" @click="onCreate">新建项目</button>
      <button class="link danger right" :disabled="busy" @click="onDiscard">丢弃要素卡</button>
    </div>

    <div v-if="picking" class="modal-bg" @click.self="picking = false">
      <div class="modal col">
        <div class="page-heading"><h3 class="picker-title">选择要补进的项目</h3><span class="page-subtitle">匹配到 {{ candidates.length }} 个同名项目，请明确指定目标</span></div>
        <div class="candidate-list">
          <label v-for="c in candidates" :key="c.id" class="candidate row" :class="{ selected:pickTarget === c.id }">
            <input type="radio" :value="c.id" v-model="pickTarget" />
            <span class="grow"><strong>{{ c.name }}</strong><small>{{ c.companyName }}<span v-if="c.stageLabel || c.stage"> · {{ c.stageLabel || c.stage }}</span></small></span>
          </label>
        </div>
        <div class="row picker-actions"><button @click="picking = false">取消</button><button class="primary right" :disabled="!pickTarget || busy" @click="applyLink(pickTarget)">确定补全</button></div>
      </div>
    </div>
  </div>
</template>
<style scoped>
.fact-card { position:relative;overflow:hidden;gap:14px;border-left:3px solid var(--line) }
.fact-card.pending { border-left-color:var(--warn) }
.fact-card.applied { border-left-color:var(--ok) }
.fact-header { gap:10px }
.fact-title { display:flex;flex-direction:column;gap:2px;min-width:0 }
.fact-title strong { font-size:1.03rem;letter-spacing:-.01em }
.fact-hint { color:var(--muted);font-size:.78rem }
.fact-time { color:var(--muted);font-size:.76rem;white-space:nowrap }
.fact-fields { display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:10px 20px;padding:13px 15px;border-radius:11px;background:var(--panel2) }
.fact-field { display:flex;flex-direction:column;gap:2px;min-width:0 }
.fact-field span { color:var(--muted);font-size:.75rem }
.fact-field strong { font-size:.86rem;font-weight:550;overflow-wrap:anywhere }
.fact-source { padding-left:12px;border-left:2px solid color-mix(in srgb,var(--accent) 35%,var(--line));color:var(--muted);font-size:.82rem;display:flex;flex-direction:column;gap:4px }
.source-label { color:var(--accent);font-size:.72rem;font-weight:650;letter-spacing:.05em }
.source-artifact { color:var(--text);overflow-wrap:anywhere }
.source-quote { line-height:1.7;overflow-wrap:anywhere }
.match-hint { display:flex;align-items:center;gap:7px;flex-wrap:wrap;color:var(--muted);font-size:.82rem }
.match-hint>span { color:var(--warn);font-weight:650 }
.match-hint small { color:var(--muted) }
.fact-result { font-size:.85rem }
.fact-actions { padding-top:12px;border-top:1px solid var(--line) }
.picker-title { margin:0;font-size:1.35rem }
.candidate-list { display:flex;flex-direction:column;gap:8px }
.candidate { padding:12px 14px;border:1px solid var(--line);border-radius:11px;cursor:pointer;transition:border-color .16s ease,background .16s ease }
.candidate.selected { border-color:var(--accent);background:var(--accent-soft) }
.candidate input { width:auto;min-height:0 }
.candidate .grow { display:flex;flex-direction:column;gap:2px }
.candidate small { color:var(--muted) }
.picker-actions { padding-top:14px;border-top:1px solid var(--line) }
@media (max-width:600px) {
  .fact-time { width:100%;margin-left:0 }
  .fact-fields { grid-template-columns:repeat(2,minmax(0,1fr));gap:10px }
  .fact-actions .right { margin-left:0 }
}
</style>
