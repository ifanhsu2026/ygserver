<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { get, post, patch, del, upload, fmtSize, fmtTime } from '../api'
import { md } from '../md'
import Crud from '../components/Crud.vue'

const route = useRoute(); const router = useRouter(); const id = route.params.id
const data = ref(null); const meta = ref(null); const tab = ref('overview'); const err = ref(''); const edit = reactive({}); const editing = ref(false)
const stageTo = ref(''); const stageReason = ref(''); const check = ref(null)
const materials = ref({ items: [], categories: [] }); const hits = ref([]); const q = ref(''); const cat = ref('其他'); const activity = ref([]); const reports = ref([]); const reportView = ref(null)
const screening = ref(null); const ic = ref(null); const matrix = ref(null); const evaluation = ref(null)
const dimensionDefs = [
  ['strategyFit', '策略匹配'], ['market', '市场空间'], ['team', '团队'], ['productTech', '产品技术'],
  ['commercialization', '商业化'], ['valuationReturn', '估值回报'], ['verifiability', '可验证性'],
]
const screeningForm = reactive({ outcome: '观察', reason: '', confidence: 0.5, strategyFit: 0.5, verifyQuestions: '', meetingQuestions: '', dimensions: Object.fromEntries(dimensionDefs.map(([k]) => [k, 0])) })

const p = computed(() => data.value?.project); const prog = computed(() => data.value?.progress)
const venture = computed(() => p.value?.template !== 'general')
const tabs = computed(() => [['overview', '概览'], ['materials', '资料'], ['tasks', '任务'], ['milestones', '里程碑'], ['worklogs', '日志'], ['risks', '红旗'], ...(venture.value ? [['diligence', '尽调矩阵'], ['gates', '初筛/投委会']] : []), ['reports', '报告'], ['activity', '动态']])
const pipeline = computed(() => meta.value?.stages || [])
const idx = computed(() => pipeline.value.findIndex((s) => s.stage === p.value?.stage))

async function load() { data.value = await get(`/projects/${id}`); Object.assign(edit, JSON.parse(JSON.stringify(data.value.project))) }
async function save() {
  err.value = ''
  try {
    const b = { ...edit, expectedVersion: p.value.version }
    for (const k of ['supportPoints', 'opposePoints', 'tags']) b[k] = Array.isArray(edit[k]) ? edit[k] : String(edit[k] || '').split('\n').filter(Boolean)
    b.raiseAmount = Number(b.raiseAmount) || 0; b.valuation = Number(b.valuation) || 0
    data.value = await patch(`/projects/${id}`, b); editing.value = false; await load()
  } catch (e) { err.value = e.message }
}
async function doCheck() { check.value = stageTo.value ? await get(`/projects/${id}/stage/check?to=${stageTo.value}&reason=${encodeURIComponent(stageReason.value)}`) : null }
async function doStage() {
  err.value = ''
  try { data.value = await post(`/projects/${id}/stage`, { to: stageTo.value, reason: stageReason.value, expectedVersion: p.value.version }); stageTo.value = ''; stageReason.value = ''; check.value = null; await load(); loadActivity() }
  catch (e) { err.value = e.message; if (e.details?.reasons) check.value = { allowed: false, reasons: e.details.reasons } }
}
async function loadMat() { materials.value = await get(`/projects/${id}/materials`) }
async function up(e) {
  for (const f of e.target.files) { try { const r = await upload(`/projects/${id}/materials`, f, { category: cat.value }); if (r.duplicate) alert(`「${f.name}」已存在（${r.material.fileName}）`) } catch (x) { alert(x.message) } }
  e.target.value = ''; await loadMat(); setTimeout(loadMat, 2500)
}
async function search() { hits.value = q.value ? await get(`/search?q=${encodeURIComponent(q.value)}&projectId=${id}`) : [] }
async function matPatch(m, b) { await patch(`/projects/${id}/materials/${m.id}`, b); loadMat() }
async function matDel(m) { if (confirm(`删除资料「${m.fileName}」？`)) { await del(`/projects/${id}/materials/${m.id}`); loadMat() } }
async function loadActivity() { activity.value = await get(`/projects/${id}/activity`) }
async function loadReports() { reports.value = await get(`/projects/${id}/reports`) }
async function genReport() { reportView.value = await post(`/projects/${id}/reports`); loadReports(); load() }
async function genTasks() { await post(`/projects/${id}/tasks/generate`, {}); tab.value = 'overview'; setTimeout(() => (tab.value = 'tasks'), 0); await loadMatrix() }
async function loadMatrix() { matrix.value = await get(`/projects/${id}/diligence-matrix`) }
async function loadEvaluation() { evaluation.value = await get(`/projects/${id}/screening-evaluation`) }
async function submitScreening() {
  err.value = ''
  try {
    await post(`/projects/${id}/screening-notes`, {
      ...screeningForm,
      confidence: Number(screeningForm.confidence), strategyFit: Number(screeningForm.strategyFit),
      verifyQuestions: screeningForm.verifyQuestions.split('\n').map(x => x.trim()).filter(Boolean),
      meetingQuestions: screeningForm.meetingQuestions.split('\n').map(x => x.trim()).filter(Boolean),
    })
    Object.assign(screeningForm, { outcome: '观察', reason: '', verifyQuestions: '', meetingQuestions: '' })
    await loadEvaluation(); screening.value?.load?.()
  } catch (e) { err.value = e.message }
}
async function removeProject() { if (confirm(`删除项目「${p.value.name}」及其全部资料？不可恢复。`)) { await del(`/projects/${id}`); router.push('/projects') } }
async function discuss() { const c = await post('/conversations', { projectId: id }); router.push(`/chat/${c.id}`) }
function selTab(t) { tab.value = t; if (t === 'materials') loadMat(); if (t === 'activity') loadActivity(); if (t === 'reports') loadReports(); if (t === 'diligence') loadMatrix(); if (t === 'gates') loadEvaluation() }

onMounted(async () => { meta.value = await get('/projects/meta'); await load() })

const T = { prio: ['紧急', '高', '普通', '低'], tstat: ['待办', '进行中', '阻塞', '完成', '取消'], mstat: ['待开始', '进行中', '已完成', '已逾期'], sev: ['严重', '高', '中', '低'], rstat: ['未处理', '已处理', '已知悉接受'] }
</script>

<template>
  <div v-if="p" style="padding:16px;max-width:1200px;margin:0 auto" class="col">
    <div class="row wrap">
      <router-link to="/projects">← 项目</router-link><h2 style="margin:0">{{ p.name }}</h2><span class="tag">{{ data.stageLabel }}</span>
      <button class="right" @click="discuss">与 Agent 讨论此项目</button><button class="danger" @click="removeProject">删除</button>
    </div>
    <div v-if="venture" class="row wrap small">
      <template v-for="(s, i) in pipeline" :key="s.stage"><span class="tag" :style="{ background: i === idx ? 'var(--accent)' : '', color: i === idx ? 'var(--accent-text)' : '', opacity: i > idx ? .6 : 1 }">{{ s.label }}</span><span v-if="i < pipeline.length - 1" class="muted">›</span></template>
      <span v-if="idx < 0" class="tag warn">{{ data.stageLabel }}（分支）</span>
    </div>
    <nav class="tabs"><button v-for="[k, l] in tabs" :key="k" :class="{ on: tab === k }" @click="selTab(k)">{{ l }}</button></nav>

    <div v-if="tab === 'overview'" class="col">
      <div class="grid">
        <div class="card">任务<h3 style="margin:0">{{ prog.tasksDone }}/{{ prog.tasksTotal }}</h3><span v-if="prog.tasksOverdue" class="tag bad">逾期 {{ prog.tasksOverdue }}</span></div>
        <div class="card">里程碑<h3 style="margin:0">{{ prog.milestonesDone }}/{{ prog.milestonesTotal }}</h3><span v-if="prog.milestonesOverdue" class="tag bad">逾期 {{ prog.milestonesOverdue }}</span></div>
        <div class="card">资料<h3 style="margin:0">{{ prog.materialCount }}</h3></div>
        <div class="card">阻断红旗<h3 style="margin:0" :class="prog.openBlockingRisks ? 'err' : ''">{{ prog.openBlockingRisks }}</h3></div>
      </div>
      <div class="card col">
        <div class="row"><strong>阶段推进</strong><span class="muted small">只列出合法的目标阶段</span></div>
        <div class="row wrap">
          <select v-model="stageTo" style="width:200px" @change="doCheck"><option value="">选择目标阶段</option><option v-for="t in data.targets" :key="t.stage" :value="t.stage">{{ t.label }}</option></select>
          <input v-model="stageReason" placeholder="原因（拒绝时必填）" class="grow" @input="doCheck" />
          <button class="primary" :disabled="!stageTo || (check && !check.allowed)" @click="doStage">推进</button>
        </div>
        <ul v-if="check && !check.allowed" class="err" style="margin:0"><li v-for="r in check.reasons" :key="r">{{ r }}</li></ul>
        <div v-else-if="check" class="tag ok" style="align-self:flex-start">门槛已满足</div>
        <div v-if="data.missingCategories?.length && p.stage === 'diligence'" class="muted small">资料库尚缺分类：{{ data.missingCategories.join('、') }}</div>
      </div>
      <div class="card col">
        <div class="row"><strong>项目信息</strong><button v-if="!editing" class="right" @click="editing = true">编辑</button><template v-else><button class="primary right" @click="save">保存</button><button @click="editing = false; load()">取消</button></template></div>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="grid">
          <label class="f"><span>名称</span><input v-model="edit.name" :disabled="!editing" /></label>
          <template v-if="venture">
            <label class="f"><span>公司</span><input v-model="edit.companyName" :disabled="!editing" /></label><label class="f"><span>赛道</span><input v-model="edit.sector" :disabled="!editing" /></label>
            <label class="f"><span>轮次</span><input v-model="edit.round" :disabled="!editing" /></label>
            <label class="f"><span>融资额（{{ edit.amountUnit }}）</span><input v-model="edit.raiseAmount" type="number" :disabled="!editing" /></label>
            <label class="f"><span>估值（{{ edit.amountUnit }}）</span><input v-model="edit.valuation" type="number" :disabled="!editing" /></label>
            <label class="f"><span>金额单位</span><select v-model="edit.amountUnit" :disabled="!editing"><option v-for="u in meta.amountUnits" :key="u">{{ u }}</option></select></label>
          </template>
          <label class="f"><span>负责人</span><input v-model="edit.ownerName" :disabled="!editing" /></label><label class="f"><span>团队</span><input v-model="edit.team" :disabled="!editing" /></label>
          <label class="f"><span>优先级</span><select v-model="edit.priority" :disabled="!editing"><option value="low">低</option><option value="medium">中</option><option value="high">高</option><option value="urgent">紧急</option></select></label>
        </div>
        <label v-if="venture" class="f"><span>一句话观点</span><input v-model="edit.oneLinerOpinion" :disabled="!editing" /></label>
        <div v-if="venture" class="grid">
          <label class="f"><span>支持论据（每行一条，≤3）</span><textarea :value="Array.isArray(edit.supportPoints) ? edit.supportPoints.join('\n') : edit.supportPoints" :disabled="!editing" rows="3" @input="edit.supportPoints = $event.target.value"></textarea></label>
          <label class="f"><span>反对理由（每行一条，≤3）</span><textarea :value="Array.isArray(edit.opposePoints) ? edit.opposePoints.join('\n') : edit.opposePoints" :disabled="!editing" rows="3" @input="edit.opposePoints = $event.target.value"></textarea></label>
        </div>
        <label class="f"><span>下一步</span><input v-model="edit.nextStep" :disabled="!editing" /></label>
        <label class="f"><span>说明 / 阶段备注</span><textarea v-model="edit.description" :disabled="!editing" rows="2"></textarea></label>
      </div>
    </div>

    <div v-else-if="tab === 'materials'" class="col">
      <div class="row wrap"><select v-model="cat" style="width:130px"><option v-for="c in meta.materialCategories" :key="c">{{ c }}</option></select>
        <label class="primary" style="cursor:pointer;padding:6px 14px;border-radius:8px;background:var(--accent);color:var(--accent-text)">上传资料<input type="file" multiple hidden @change="up" /></label>
        <input v-model="q" placeholder="全文检索资料/日志" style="width:260px" @keyup.enter="search" /><button @click="search">检索</button></div>
      <div v-if="hits.length" class="card col"><strong>检索结果</strong><div v-for="h in hits" :key="h.id"><b>{{ h.title }}</b> <span class="tag">{{ h.kind === 'material' ? '资料' : '日志' }}</span><div class="small muted">{{ h.snippet }}</div></div></div>
      <div class="row wrap small"><span v-for="c in materials.categories" :key="c.category" class="tag" :class="c.count ? 'ok' : ''">{{ c.category }} {{ c.count }}</span></div>
      <div class="card" style="overflow:auto"><table><thead><tr><th>文件</th><th>分类</th><th>版本</th><th>大小</th><th>抽取</th><th>上传</th><th></th></tr></thead><tbody>
        <tr v-for="m in materials.items" :key="m.id"><td><a :href="`/api/v1/projects/${id}/materials/${m.id}/download`">{{ m.fileName }}</a></td>
          <td><select :value="m.category" @change="matPatch(m, { category: $event.target.value })"><option v-for="c in meta.materialCategories" :key="c">{{ c }}</option></select></td>
          <td>v{{ m.docVersion }}</td><td>{{ fmtSize(m.size) }}</td>
          <td><span class="tag" :class="m.extractStatus === 'done' ? 'ok' : m.extractStatus === 'pending' ? 'warn' : 'bad'">{{ { done: '已抽取', pending: '处理中', empty: '无文本', failed: '失败', ocr_unavailable: '需OCR包' }[m.extractStatus] }}</span></td>
          <td class="small muted">{{ fmtTime(m.createdAt) }}</td>
          <td><label v-if="m.category === '交易文件'" class="small"><input type="checkbox" style="width:auto" :checked="m.signed" @change="matPatch(m, { signed: $event.target.checked })" /> 已签署</label><button class="link danger" @click="matDel(m)">删</button></td></tr>
        <tr v-if="!materials.items.length"><td colspan="7" class="muted" style="text-align:center">暂无资料</td></tr></tbody></table></div>
    </div>

    <Crud v-else-if="tab === 'tasks'" :url="`/projects/${id}/tasks`" title="任务" :defaults="{ priority: '普通', status: '待办' }" :cols="[{ key: 'title', label: '任务' }, { key: 'area', label: '领域' }, { key: 'priority', label: '优先级' }, { key: 'status', label: '状态' }, { key: 'assigneeName', label: '负责人' }, { key: 'dueDate', label: '截止', cls: (r) => (r.isOverdue ? 'err' : '') }, { key: 'conclusion', label: '结论' }]"
      :fields="[{ key: 'title', label: '标题', required: true }, { key: 'area', label: '领域', options: ['', ...Object.keys({团队:1,市场:1,产品:1,技术:1,客户:1,财务:1,法务:1,股权:1,合规:1,估值:1})] }, { key: 'priority', label: '优先级', options: T.prio }, { key: 'status', label: '状态', options: T.tstat }, { key: 'assigneeName', label: '负责人' }, { key: 'dueDate', label: '截止日期', type: 'date' }, { key: 'conclusion', label: '结论', type: 'text' }]" @changed="load">
      <template #actions><button v-if="venture" @click="genTasks">按模板生成尽调任务</button></template></Crud>
    <Crud v-else-if="tab === 'milestones'" :url="`/projects/${id}/milestones`" title="里程碑" :defaults="{ status: '待开始' }" :cols="[{ key: 'title', label: '里程碑' }, { key: 'dueDate', label: '到期', cls: (r) => (r.isOverdue ? 'err' : '') }, { key: 'status', label: '状态' }]"
      :fields="[{ key: 'title', label: '名称', required: true }, { key: 'dueDate', label: '到期日', type: 'date', required: true }, { key: 'status', label: '状态', options: T.mstat }]" @changed="load" />
    <Crud v-else-if="tab === 'worklogs'" :url="`/projects/${id}/worklogs`" title="工作日志" :cols="[{ key: 'createdAt', label: '时间', fmt: (v) => fmtTime(v) }, { key: 'title', label: '标题' }, { key: 'content', label: '内容', fmt: (v) => (v || '').slice(0, 120) }, { key: 'source', label: '来源', fmt: (v) => (v === 'agent' ? 'Agent' : '人工') }]"
      :fields="[{ key: 'title', label: '标题', required: true }, { key: 'content', label: '内容', type: 'text' }]" />
    <Crud v-else-if="tab === 'risks'" :url="`/projects/${id}/risks`" title="红旗" :defaults="{ severity: '中', category: '其他', status: '未处理' }" :cols="[{ key: 'severity', label: '严重度' }, { key: 'category', label: '类别' }, { key: 'description', label: '描述' }, { key: 'status', label: '状态', cls: (r) => (r.isBlockingOpen ? 'err' : '') }, { key: 'resolvedNote', label: '处理说明' }]"
      :fields="[{ key: 'description', label: '描述', type: 'text', required: true }, { key: 'severity', label: '严重度', options: T.sev }, { key: 'category', label: '类别（前七类为阻断类）', options: meta.riskCategories }, { key: 'status', label: '状态', options: T.rstat }, { key: 'resolvedNote', label: '处理说明', type: 'text' }]" @changed="load" />

    <div v-else-if="tab === 'diligence'" class="col">
      <div class="diligence-summary row wrap">
        <span class="tag">已覆盖 {{ matrix?.coveredAreas || 0 }}/10 领域</span>
        <span class="tag warn" v-if="matrix?.missingAreas">缺失 {{ matrix?.missingAreas }} 领域</span>
        <span class="tag bad" v-if="matrix?.blockingRisks">阻断 {{ matrix?.blockingRisks }}</span>
        <span class="tag warn" v-if="matrix?.overdueTasks">逾期任务 {{ matrix?.overdueTasks }}</span>
        <span class="tag warn" v-if="matrix?.ocrUnavailableMaterials">需 OCR {{ matrix?.ocrUnavailableMaterials }}</span>
        <button class="primary right" @click="genTasks">按缺失模板生成任务</button>
      </div>
      <div class="diligence-grid">
        <div v-for="area in matrix?.areas || []" :key="area.area" class="card diligence-card" :class="{ uncovered: !area.covered }">
          <div class="row"><strong>{{ area.area }}</strong><span class="tag" :class="area.covered ? 'ok' : 'warn'">{{ area.covered ? '已覆盖' : '待补齐' }}</span></div>
          <div class="diligence-metrics small"><span>资料 {{ area.materialCount }}</span><span>证据 {{ area.evidenceCount }}</span><span>未结任务 {{ area.openTaskCount }}</span><span v-if="area.overdueTaskCount" class="err">逾期 {{ area.overdueTaskCount }}</span><span v-if="area.blockingRiskCount" class="err">阻断 {{ area.blockingRiskCount }}</span><span v-if="area.ocrUnavailableCount" class="err">需 OCR {{ area.ocrUnavailableCount }}</span></div>
          <div v-if="area.missingChecklist.length" class="small muted">缺失：{{ area.missingChecklist.join('、') }}</div>
          <div v-else class="small muted">模板检查项均已建任务</div>
        </div>
      </div>
    </div>

    <div v-else-if="tab === 'gates'" class="col">
      <div v-if="evaluation" class="card col screening-evaluation">
        <div class="row wrap"><strong>系统初筛建议：{{ evaluation.suggestedOutcome }}</strong><span class="tag" :class="evaluation.gatePassed ? 'ok' : 'bad'">{{ evaluation.gatePassed ? '无阻断门槛' : '存在阻断门槛' }}</span></div>
        <div v-if="evaluation.lowDimensions.length" class="small muted">低分维度：{{ evaluation.lowDimensions.map(k => dimensionDefs.find(d => d[0] === k)?.[1] || k).join('、') }}</div>
        <div v-if="evaluation.blockingRedFlags.length" class="small err">阻断红旗：{{ evaluation.blockingRedFlags.join('、') }}</div>
      </div>
      <form class="card col" @submit.prevent="submitScreening">
        <strong>新增七维初筛</strong>
        <div class="dimension-grid">
          <label v-for="[key, label] in dimensionDefs" :key="key" class="f"><span>{{ label }}</span><select v-model.number="screeningForm.dimensions[key]"><option v-for="n in 6" :key="n - 1" :value="n - 1">{{ n - 1 }}</option></select></label>
        </div>
        <div class="row"><label class="f grow"><span>人工结论</span><select v-model="screeningForm.outcome"><option>推进</option><option>观察</option><option>拒绝</option></select></label><label class="f grow"><span>置信度（0–1）</span><input v-model="screeningForm.confidence" type="number" min="0" max="1" step="0.1" /></label><label class="f grow"><span>策略匹配（0–1）</span><input v-model="screeningForm.strategyFit" type="number" min="0" max="1" step="0.1" /></label></div>
        <label class="f"><span>结论理由与主要反方风险</span><textarea v-model="screeningForm.reason" rows="3"></textarea></label>
        <div class="row"><label class="f grow"><span>验证问题（每行一条）</span><textarea v-model="screeningForm.verifyQuestions" rows="3"></textarea></label><label class="f grow"><span>会面问题（每行一条）</span><textarea v-model="screeningForm.meetingQuestions" rows="3"></textarea></label></div>
        <button class="primary">提交七维初筛</button>
      </form>
      <Crud :url="`/projects/${id}/screening-notes`" title="初筛记录" :defaults="{ outcome: '观察' }" :cols="[{ key: 'createdAt', label: '时间', fmt: (v) => fmtTime(v) }, { key: 'outcome', label: '结论' }, { key: 'reason', label: '理由' }, { key: 'verifyQuestions', label: '验证问题' }]"
        :fields="[{ key: 'outcome', label: '结论', options: ['推进', '观察', '拒绝'] }, { key: 'reason', label: '理由', type: 'text' }, { key: 'verifyQuestions', label: '验证问题（每行一条）', type: 'lines' }]" @changed="load" />
      <Crud :url="`/projects/${id}/ic-resolutions`" title="投委会决议" :defaults="{ outcome: '暂缓' }" :cols="[{ key: 'date', label: '日期' }, { key: 'outcome', label: '结果' }, { key: 'conditions', label: '条件' }, { key: 'materialId', label: '决议材料', fmt: (v) => (materials.items.find((m) => m.id === v)?.fileName || v || '') }]"
        :fields="[{ key: 'outcome', label: '结果', options: ['通过', '条件通过', '否决', '暂缓'] }, { key: 'date', label: '决议日期', type: 'date' }, { key: 'conditions', label: '条件', type: 'text' }, { key: 'materialId', label: '决议材料 ID（在“资料”页上传后复制）' }]" @changed="load" />
    </div>

    <div v-else-if="tab === 'reports'" class="col">
      <div class="row"><button class="primary" @click="genReport">生成进展报告</button></div>
      <div v-if="reportView" class="card md" v-html="md(reportView.content)"></div>
      <div class="card"><table><thead><tr><th>报告</th><th>摘要</th><th>生成</th><th></th></tr></thead><tbody>
        <tr v-for="r in reports" :key="r.id"><td><a href="#" @click.prevent="reportView = r">{{ r.title }}</a></td><td class="small">{{ r.summary }}</td><td class="small muted">{{ fmtTime(r.createdAt) }}</td>
          <td><a :href="`/api/v1/projects/${id}/reports/${r.id}/export?format=docx`">docx</a> <a :href="`/api/v1/projects/${id}/reports/${r.id}/export?format=html`">html</a> <a :href="`/api/v1/projects/${id}/reports/${r.id}/export?format=md`">md</a></td></tr>
        <tr v-if="!reports.length"><td colspan="4" class="muted" style="text-align:center">暂无报告</td></tr></tbody></table></div>
    </div>

    <div v-else-if="tab === 'activity'" class="card"><table><tbody>
      <tr v-for="a in activity" :key="a.id"><td class="small muted" style="white-space:nowrap">{{ fmtTime(a.createdAt) }}</td><td>{{ a.detail }}</td><td><span class="tag">{{ a.actor.startsWith('run:') ? 'Agent' : '人工' }}</span></td></tr></tbody></table></div>
  </div>
</template>

<style scoped>
.diligence-summary { margin-bottom:4px }
.diligence-grid { display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:12px }
.diligence-card { display:flex;flex-direction:column;gap:10px }
.diligence-card.uncovered { border-style:dashed }
.diligence-metrics { display:flex;gap:6px 14px;flex-wrap:wrap;color:var(--muted) }
.dimension-grid { display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:10px }
.screening-evaluation { border-color:var(--accent) }
@media (max-width:760px) { .diligence-grid { grid-template-columns:1fr }.dimension-grid { grid-template-columns:repeat(2,minmax(0,1fr)) } }
</style>
