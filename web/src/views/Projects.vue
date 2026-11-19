<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { useRouter } from 'vue-router'
import { get, post } from '../api'

const router = useRouter()
const list = ref([]); const meta = ref(null); const stage = ref(''); const q = ref(''); const show = ref(false); const err = ref('')
const f = reactive({ name: '', template: 'venture-standard', companyName: '', sector: '', round: '', raiseAmount: 0, amountUnit: '万元', ownerName: '', priority: 'medium' })

const shown = computed(() => list.value.filter((p) => (!stage.value || p.stage === stage.value) && (!q.value || (p.name + p.companyName).toLowerCase().includes(q.value.toLowerCase()))))
const stages = computed(() => meta.value ? [...meta.value.stages, ...meta.value.branches, ...meta.value.generalStatuses] : [])
const prioLabel = { low: '低', medium: '中', high: '高', urgent: '紧急' }
const prioClass = { low: 'ok', medium: '', high: 'warn', urgent: 'bad' }

async function load() { list.value = await get('/projects') }
async function create() {
  err.value = ''
  try { const r = await post('/projects', { ...f, raiseAmount: Number(f.raiseAmount) || 0 }); router.push(`/projects/${r.project.id}`) } catch (e) { err.value = e.message }
}
onMounted(async () => { meta.value = await get('/projects/meta'); await load() })
</script>

<template>
  <div class="page col">
    <div class="page-header">
      <div class="page-heading"><span class="eyebrow">Investment pipeline</span><h1 class="page-title">项目</h1><span class="page-subtitle">跟踪项目进展、任务与关键风险</span></div>
      <div class="toolbar right">
        <input v-model="q" placeholder="搜索项目名称或公司" aria-label="搜索项目" />
        <select v-model="stage" aria-label="筛选项目阶段"><option value="">全部阶段</option><option v-for="s in stages" :key="s.stage" :value="s.stage">{{ s.label }}</option></select>
        <button class="primary" @click="show = true">新建项目</button>
      </div>
    </div>
    <div class="list-meta"><span class="tag">{{ shown.length }} 个项目</span><span v-if="q || stage" class="muted small">已应用筛选条件</span></div>
    <div class="card table-shell">
      <table>
        <thead><tr><th>项目名称</th><th>阶段</th><th>优先级</th><th>负责人</th><th>任务进度</th><th>风险</th><th>最近更新</th></tr></thead>
        <tbody>
          <tr v-for="p in shown" :key="p.id">
            <td><router-link class="project-name" :to="`/projects/${p.id}`">{{ p.name }}</router-link><div class="project-company">{{ p.companyName }}<span v-if="p.sector"> · {{ p.sector }}</span></div></td>
            <td><span class="tag">{{ p.stageLabel }}</span></td>
            <td><span class="tag" :class="prioClass[p.priority]">{{ prioLabel[p.priority] || p.priority }}</span></td>
            <td>{{ p.ownerName || '—' }}</td>
            <td><div class="task-progress"><span>{{ p.tasksDone }}/{{ p.tasksTotal }}</span><span v-if="p.tasksOverdue" class="tag bad">逾期 {{ p.tasksOverdue }}</span></div></td>
            <td><span v-if="p.blockingRisks" class="tag bad">{{ p.blockingRisks }} 个阻断</span><span v-else class="muted">—</span></td>
            <td class="muted small">{{ new Date(p.updatedAt).toLocaleDateString('zh-CN') }}</td>
          </tr>
          <tr v-if="!shown.length"><td colspan="7"><div class="empty-state"><span class="empty-mark">P</span><strong>{{ q || stage ? '没有匹配的项目' : '还没有项目' }}</strong><span>{{ q || stage ? '试试调整搜索词或筛选条件' : '新建一个项目，开始管理研究与推进过程' }}</span></div></td></tr>
        </tbody>
      </table>
    </div>
    <div v-if="show" class="modal-bg" @click.self="show = false">
      <form class="modal col" @submit.prevent="create">
        <div class="page-heading"><span class="eyebrow">New project</span><h2 class="modal-title">新建项目</h2><span class="page-subtitle">建立项目档案，后续再逐步完善研究与任务信息</span></div>
        <label class="f"><span>模板（创建后不可更换）</span><select v-model="f.template"><option v-for="t in meta.templates" :key="t.id" :value="t.id">{{ t.name }}</option></select></label>
        <label class="f"><span>项目名称</span><input v-model="f.name" placeholder="例如：云帆机器人 A 轮" required /></label>
        <div v-if="f.template === 'venture-standard'" class="col">
          <div class="row form-row"><label class="f grow"><span>公司</span><input v-model="f.companyName" /></label><label class="f grow"><span>赛道</span><input v-model="f.sector" /></label></div>
          <div class="row form-row"><label class="f grow"><span>轮次</span><input v-model="f.round" /></label><label class="f grow"><span>融资额</span><input v-model="f.raiseAmount" type="number" min="0" /></label>
            <label class="f unit-field"><span>单位</span><select v-model="f.amountUnit"><option v-for="u in meta.amountUnits" :key="u">{{ u }}</option></select></label></div>
        </div>
        <div class="row form-row"><label class="f grow"><span>负责人</span><input v-model="f.ownerName" /></label>
          <label class="f"><span>优先级</span><select v-model="f.priority"><option v-for="(l, k) in prioLabel" :key="k" :value="k">{{ l }}</option></select></label></div>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row modal-actions"><button type="button" @click="show = false">取消</button><button class="primary right">创建项目</button></div>
      </form>
    </div>
  </div>
</template>
<style scoped>
.toolbar input { width:250px }
.toolbar select { width:150px }
.list-meta { display:flex;align-items:center;gap:10px;min-height:24px }
.project-name { color:var(--text);font-weight:650 }
.project-name:hover { color:var(--accent) }
.project-company { margin-top:3px;color:var(--muted);font-size:.82em }
.task-progress { display:flex;align-items:center;gap:7px;white-space:nowrap }
.modal-title { margin:0;font-size:1.45rem;letter-spacing:-.02em }
.modal-actions { margin-top:6px;padding-top:16px;border-top:1px solid var(--line) }
.unit-field { min-width:100px }
@media (max-width:760px) {
  .toolbar input,.toolbar select { width:auto;flex:1 }
  .toolbar button { width:100% }
  .form-row { flex-direction:column;align-items:stretch }
}
</style>
