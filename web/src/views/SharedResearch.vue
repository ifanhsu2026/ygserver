<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { get, post, patch, uuidv4 } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const pid = ref(''); const proj = ref(null)
const theses = ref([]); const evidence = ref([]); const proposals = ref([])
const err = ref(''); const tab = ref('thesis'); const review = ref(null)
const showThesis = ref(false); const tf = reactive({ domain: '', statement: '', importance: 'normal', openQuestions: '', dueAt: '' })
const showEvidence = ref(false); const ef = reactive({ thesisId: '', direction: 'support', materialId: '', materialVersion: 1, locator: '', quote: '', dataPeriod: '', url: '' })
const showProposal = ref(false); const pf = reactive({ kind: 'thesis', thesisId: '', currentJudgment: '', conclusion: '', recommendation: '', rationale: '', direction: 'support', materialId: '', materialVersion: 1, locator: '', quote: '', preview: '' })

const IMP = { normal: '一般', important: '重要', critical: '关键' }
const PS = { draft: '草稿', pending: '待确认', adopted: '已采纳', rejected: '已拒绝', withdrawn: '已撤回', needs_review: '需复核' }
// 本页路由末段是 research，取倒数第二段才是共享项目 ID（只用于页内跳转链接）
const selfId = (() => { const s = window.location.pathname.split('/').filter(Boolean); return s[s.length - 2] || '' })()
const pending = computed(() => proposals.value.filter(p => p.status === 'pending'))
const myEvidence = computed(() => evidence.value)
const reviewChanged = computed(() => new Set(review.value?.changedThesisIds || []))
const reviewStatusLabel = { resolved: '已解决', partial: '部分支持', contradicted: '有冲突', unverified: '待核实' }
const reviewStatusClass = { resolved: 'ok', partial: 'warn', contradicted: 'bad', unverified: 'warn' }

// ===== 会后跟进候选 =====
const followups = ref([])
const showFollow = ref(false); const ff = reactive({ type: 'actionItem', title: '', detail: '', owner: '', dueRaw: '', dueDate: '', quote: '', locator: '', sourceMaterialId: '' })
const FU = { decision: '决定', actionItem: '承诺', question: '问题' }
const FUS = { draft: '草稿', pending: '待确认', needsClarify: '待澄清', confirmed: '已确认', rejected: '已否决' }

async function loadReview() { review.value = await get(`/shared-projects/${pid.value}/conclusion-review`) }
async function load() {
  err.value = ''
  try {
    proj.value = await get(`/shared-projects/${pid.value}`)
    theses.value = await get(`/shared-projects/${pid.value}/theses`)
    evidence.value = await get(`/shared-projects/${pid.value}/evidence`)
    proposals.value = await get(`/shared-projects/${pid.value}/proposals`)
    followups.value = await get(`/shared-projects/${pid.value}/followups`)
    await loadReview()
  } catch (e) { err.value = e.message }
}
async function createThesis() {
  err.value = ''
  try {
    await post(`/shared-projects/${pid.value}/theses`, {
      domain: tf.domain, statement: tf.statement, importance: tf.importance,
      dueAt: tf.dueAt || null,
      openQuestions: tf.openQuestions ? tf.openQuestions.split('\n').map(x => x.trim()).filter(Boolean) : [],
    })
    showThesis.value = false; Object.assign(tf, { domain: '', statement: '', importance: 'normal', openQuestions: '', dueAt: '' }); load()
  } catch (e) { err.value = e.message }
}
async function setImportance(t, imp) {
  if (imp === t.importance) return
  try { await patch(`/shared-projects/${pid.value}/theses/${t.id}`, { importance: imp, expectedVersion: t.version }); load() } catch (e) { auth.notify(e.message) }
}
async function addEvidence() {
  err.value = ''
  try {
    await post(`/shared-projects/${pid.value}/evidence`, {
      thesisId: ef.thesisId || '', direction: ef.direction, materialId: ef.materialId, materialVersion: Number(ef.materialVersion) || 0,
      locator: ef.locator, quote: ef.quote, dataPeriod: ef.dataPeriod, url: ef.url,
    })
    showEvidence.value = false; Object.assign(ef, { thesisId: '', direction: 'support', materialId: '', materialVersion: 1, locator: '', quote: '', dataPeriod: '', url: '' }); load()
  } catch (e) { err.value = e.message }
}
async function submitProposal() {
  err.value = ''
  try {
    let payload, preview
    if (pf.kind === 'thesis') {
      payload = { thesisId: pf.thesisId, currentJudgment: pf.currentJudgment }
      preview = `命题结论：${pf.currentJudgment || '（未填）'}`
    } else if (pf.kind === 'evidence') {
      payload = { direction: pf.direction, materialId: ef.materialId, materialVersion: 1, locator: pf.locator, quote: pf.quote }
      preview = `证据：${pf.quote || '（未填）'}`
    } else {
      payload = { conclusion: pf.conclusion, recommendation: pf.recommendation, rationale: pf.rationale }
      preview = `初筛建议：${pf.recommendation || pf.conclusion || '（未填）'}`
    }
    await post(`/shared-projects/${pid.value}/proposals`, { kind: pf.kind, payload, preview, targetVersion: 0 })
    showProposal.value = false; Object.assign(pf, { kind: 'thesis', thesisId: '', currentJudgment: '', conclusion: '', recommendation: '', rationale: '', direction: 'support', materialId: '', materialVersion: 1, locator: '', quote: '', preview: '' }); load()
  } catch (e) { err.value = e.message }
}
async function submitFollow() {
  err.value = ''
  try {
    const r = await post(`/shared-projects/${pid.value}/followups`, {
      type: ff.type, title: ff.title, detail: ff.detail, owner: ff.owner,
      dueRaw: ff.dueRaw, dueDate: ff.dueDate || null, quote: ff.quote, locator: ff.locator,
      sourceMaterialId: ff.sourceMaterialId,
    })
    showFollow.value = false
    Object.assign(ff, { type: 'actionItem', title: '', detail: '', owner: '', dueRaw: '', dueDate: '', quote: '', locator: '', sourceMaterialId: '' })
    auth.notify(r.status === 'needsClarify' ? '缺少出处，已标为「待澄清」，请补上原文或手工录入' : '已提交候选，待人确认')
    load()
  } catch (e) { err.value = e.message }
}
async function confirmFollow(f) {
  try {
    await post(`/shared-projects/${pid.value}/followups/${f.id}/confirm`, { operationId: uuidv4(), expectedVersion: f.version })
    auth.notify('已确认并写入正式记录'); load()
  } catch (e) { auth.notify(e.message) }
}
async function rejectFollow(f) {
  try { await post(`/shared-projects/${pid.value}/followups/${f.id}/reject`, {}); load() } catch (e) { auth.notify(e.message) }
}
async function resolve(p, action) {
  try {
    // 唯一操作号：同一请求重试返回原结果，不会重复落地
    await post(`/shared-projects/${pid.value}/proposals/${p.id}/resolve`, { action, operationId: uuidv4(), expectedVersion: p.version })
    load()
  } catch (e) { auth.notify(e.message) }
}
async function withdraw(p) {
  try { await post(`/shared-projects/${pid.value}/proposals/${p.id}/withdraw`, {}); load() } catch (e) { auth.notify(e.message) }
}
onMounted(() => { pid.value = location.hash.includes('#') ? '' : (window.location.pathname.split('/').pop() || ''); load() })
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row">
      <h2 style="margin:0">研究与证据</h2>
      <span class="muted small">{{ proj?.name || '' }}｜共享的是结论与证据，聊天记录仍是个人可见</span>
      <span style="flex:1"></span>
      <router-link to="/shared-projects" class="link">← 返回共享项目</router-link>
    </div>
    <div v-if="err" class="err">{{ err }}</div>

    <div class="row">
      <button class="link" :class="{ strong: tab === 'thesis' }" @click="tab = 'thesis'">命题（{{ theses.length }}）</button>
      <button class="link" :class="{ strong: tab === 'evidence' }" @click="tab = 'evidence'">证据（{{ evidence.length }}）</button>
      <button class="link" :class="{ strong: tab === 'proposal' }" @click="tab = 'proposal'">待审提案（{{ pending.length }}）</button>
      <button class="link" :class="{ strong: tab === 'followup' }" @click="tab = 'followup'">会后跟进（{{ followups.length }}）</button>
      <button class="link" :class="{ strong: tab === 'review' }" @click="tab = 'review'">结论复核（{{ review?.changedThesisIds?.length || 0 }}）</button>
      <router-link class="link" :to="`/shared-projects/${pid}/briefing`">会前简报</router-link>
      <router-link class="link" :to="`/shared-projects/${selfId}/import`">导入台账</router-link>
      <span style="flex:1"></span>
      <button v-if="tab === 'thesis'" class="primary" @click="showThesis = true">+ 新建命题</button>
      <button v-else-if="tab === 'evidence'" class="primary" @click="showEvidence = true">+ 加入证据</button>
      <button v-else-if="tab === 'proposal'" class="primary" @click="showProposal = true">+ 提交提案</button>
      <button v-else-if="tab === 'followup'" class="primary" @click="showFollow = true">+ 提交跟进候选</button>
      <button v-else class="primary" @click="loadReview">重新复核</button>
    </div>

    <!-- 命题 -->
    <div v-if="tab === 'thesis'" class="col">
      <div v-for="t in theses" :key="t.id" class="card col">
        <div class="row">
          <b>{{ t.statement }}</b>
          <span class="tag" :class="t.importance === 'critical' ? 'bad' : t.importance === 'important' ? 'warn' : ''">{{ IMP[t.importance] || t.importance }}</span>
          <span class="muted small">{{ t.domain || '未分类' }}</span>
          <span style="flex:1"></span>
          <select v-if="proj?.isLead" :value="t.importance" @change="setImportance(t, $event.target.value)" style="width:auto">
            <option value="normal">一般</option><option value="important">重要</option><option value="critical">关键</option>
          </select>
        </div>
        <div v-if="t.currentJudgment" class="small">当前判断：{{ t.currentJudgment }}</div>
        <div v-if="t.openQuestions?.length" class="small muted">待验证：{{ t.openQuestions.join('；') }}</div>
        <div class="small muted">负责人 {{ t.ownerUserId || '未指派' }}<span v-if="t.dueAt">｜复核期限 {{ new Date(t.dueAt).toLocaleDateString('zh-CN') }}</span></div>
      </div>
      <div v-if="!theses.length" class="card muted">还没有命题。命题是团队要验证的判断（例如「头部客户续约率高」）。</div>
    </div>

    <!-- 证据 -->
    <div v-else-if="tab === 'evidence'" class="col">
      <div v-for="e in myEvidence" :key="e.id" class="card col">
        <div class="row">
          <span class="tag" :class="e.direction === 'support' ? 'ok' : 'bad'">{{ e.direction === 'support' ? '支持' : '反驳' }}</span>
          <span class="muted small">{{ e.locator || e.url || '未标注来源' }}</span>
          <span v-if="e.dataPeriod" class="muted small">{{ e.dataPeriod }}</span>
          <span v-if="e.thesisId" class="muted small">关联命题 {{ e.thesisId.slice(0, 8) }}</span>
        </div>
        <div class="small">“{{ e.quote }}”</div>
      </div>
      <div v-if="!myEvidence.length" class="card muted">还没有证据。证据必须能回跳到原文：资料版本 + 定位符 + 引用选段。</div>
    </div>

    <!-- 结论复核 -->
    <div v-else-if="tab === 'review'" class="col">
      <div class="card small muted">{{ review?.coverageNote }}</div>
      <div v-for="item in review?.items || []" :key="item.thesisId" class="card col" :class="{ 'review-changed': reviewChanged.has(item.thesisId) }">
        <div class="row wrap">
          <b>{{ item.statement }}</b>
          <span class="tag" :class="reviewStatusClass[item.status]">{{ reviewStatusLabel[item.status] || item.status }}</span>
          <span v-if="reviewChanged.has(item.thesisId)" class="tag warn">较上次有变化</span>
        </div>
        <div class="small">当前判断：{{ item.currentJudgment || '（未填写）' }}</div>
        <div class="small muted">{{ item.basis }}</div>
        <div v-for="line in item.evidence" :key="line.id" class="review-evidence small">
          <span class="tag" :class="line.direction === 'support' ? 'ok' : 'bad'">{{ line.direction === 'support' ? '支持' : '反驳' }}</span>
          <span v-if="line.afterThesis" class="tag">后续证据</span>
          <span class="muted">{{ line.locator || line.url }} · v{{ line.materialVersion }}</span>
          <div>“{{ line.quote }}”</div>
        </div>
      </div>
      <div v-if="review && !review.items.length" class="card muted">该项目还没有命题，暂无可复核结论。</div>
    </div>

    <!-- 提案 -->
    <div v-else-if="tab === 'proposal'" class="col">
      <div v-for="p in proposals" :key="p.id" class="card col">
        <div class="row">
          <span class="tag">{{ PS[p.status] || p.status }}</span>
          <span class="muted small">{{ p.kind }}</span>
          <span style="flex:1"></span>
          <span class="muted small">发起 {{ p.submittedBy }}<span v-if="p.resolvedBy">｜签发 {{ p.resolvedBy }}</span></span>
        </div>
        <div class="small">{{ p.preview || p.payload }}</div>
        <div v-if="p.status === 'pending'" class="row">
          <button class="primary" @click="resolve(p, 'adopt')">确认采纳</button>
          <button @click="resolve(p, 'reject')">拒绝</button>
          <button class="link" @click="withdraw(p)">撤回</button>
          <span class="muted small">重要命题的结论与正式初筛结论需要团队长签发。</span>
        </div>
      </div>
      <div v-if="!proposals.length" class="card muted">还没有提案。提案是「把结论提交到共享区待审」，采纳后才成为正式记录。</div>
    </div>

    <!-- 跟进候选 -->
    <div v-else class="col">
      <div v-for="f in followups" :key="f.id" class="card col">
        <div class="row">
          <span class="tag">{{ FU[f.type] || f.type }}</span>
          <b>{{ f.title }}</b>
          <span class="tag" :class="f.status === 'needsClarify' ? 'bad' : f.status === 'confirmed' ? 'ok' : 'warn'">{{ FUS[f.status] || f.status }}</span>
          <span style="flex:1"></span>
          <span class="muted small">{{ f.owner || '责任人待确认' }}<span v-if="f.dueDate">｜截止 {{ new Date(f.dueDate).toLocaleDateString('zh-CN') }}</span></span>
        </div>
        <div v-if="f.detail" class="small">{{ f.detail }}</div>
        <div v-if="f.quote" class="small muted">原文：“{{ f.quote }}”<span v-if="f.locator">（{{ f.locator }}）</span></div>
        <div v-if="f.status === 'needsClarify'" class="small" style="color:var(--warn)">缺少出处，已标为「待澄清」——请补上原文或手工录入，确认后才会写入正式记录。</div>
        <div v-if="f.status === 'draft' || f.status === 'pending'" class="row">
          <button class="primary" @click="confirmFollow(f)">确认并写入</button>
          <button @click="rejectFollow(f)">否决</button>
          <span class="muted small">承诺 → 项目任务；决定 → 工作日志；问题 → 待验证问题。</span>
        </div>
      </div>
      <div v-if="!followups.length" class="card muted">还没有跟进候选。候选来自访谈纪要的提取，是**待人确认的草稿**，确认后才写入正式记录。</div>
    </div>

    <!-- 提交跟进候选 -->
    <div v-if="showFollow" class="modal-bg" @click.self="showFollow = false">
      <form class="modal col" @submit.prevent="submitFollow"><h3 style="margin:0">提交跟进候选</h3>
        <label class="f"><span>类型</span><select v-model="ff.type"><option value="actionItem">承诺（会变成任务）</option><option value="decision">决定（会写成工作日志）</option><option value="question">问题（会进待验证问题）</option></select></label>
        <label class="f"><span>标题</span><input v-model="ff.title" required /></label>
        <label class="f"><span>具体内容</span><textarea v-model="ff.detail" rows="2"></textarea></label>
        <label class="f"><span>责任人（不知道就留空）</span><input v-model="ff.owner" /></label>
        <label class="f"><span>原话时间表述</span><input v-model="ff.dueRaw" placeholder="如「周五前」" /></label>
        <label class="f"><span>建议截止日</span><input v-model="ff.dueDate" type="date" /></label>
        <label class="f"><span>出处原话（逐字摘录）</span><textarea v-model="ff.quote" rows="2"></textarea></label>
        <label class="f"><span>定位符</span><input v-model="ff.locator" placeholder="pdf.p12 / xlsx.Sheet1!r12" /></label>
        <label class="f"><span>来源纪要资料 ID</span><input v-model="ff.sourceMaterialId" /></label>
        <div class="muted small">没有出处（原文与定位符都空）会落成「待澄清」——系统不会替你编造出处。</div>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">提交</button><button type="button" @click="showFollow = false">取消</button></div>
      </form>
    </div>

    <!-- 新建命题 -->
    <div v-if="showThesis" class="modal-bg" @click.self="showThesis = false">
      <form class="modal col" @submit.prevent="createThesis"><h3 style="margin:0">新建命题</h3>
        <label class="f"><span>命题陈述（团队要验证的判断）</span><input v-model="tf.statement" required /></label>
        <label class="f"><span>领域</span><input v-model="tf.domain" placeholder="客户 / 竞争 / 财务" /></label>
        <label class="f"><span>重要性</span><select v-model="tf.importance"><option value="normal">一般</option><option value="important">重要（结论需团队长签发）</option><option value="critical">关键（结论需团队长签发）</option></select></label>
        <label class="f"><span>复核期限</span><input v-model="tf.dueAt" type="date" /></label>
        <label class="f"><span>待验证问题（每行一条）</span><textarea v-model="tf.openQuestions" rows="3"></textarea></label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">创建</button><button type="button" @click="showThesis = false">取消</button></div>
      </form>
    </div>

    <!-- 加入证据 -->
    <div v-if="showEvidence" class="modal-bg" @click.self="showEvidence = false">
      <form class="modal col" @submit.prevent="addEvidence"><h3 style="margin:0">加入证据</h3>
        <label class="f"><span>方向</span><select v-model="ef.direction"><option value="support">支持</option><option value="refute">反驳</option></select></label>
        <label class="f"><span>关联命题（可选）</span><select v-model="ef.thesisId"><option value="">不关联</option>
          <option v-for="t in theses" :key="t.id" :value="t.id">{{ t.statement }}</option></select></label>
        <label class="f"><span>资料 ID</span><input v-model="ef.materialId" placeholder="资料 ID" /></label>
        <label class="f"><span>资料版本</span><input v-model.number="ef.materialVersion" type="number" min="1" /></label>
        <label class="f"><span>定位符</span><input v-model="ef.locator" placeholder="pdf.p12 / xlsx.Sheet1!r12" /></label>
        <label class="f"><span>引用原文</span><textarea v-model="ef.quote" rows="3" required></textarea></label>
        <label class="f"><span>数据期间（可选）</span><input v-model="ef.dataPeriod" placeholder="2024Q3" /></label>
        <label class="f"><span>网页来源 URL（资料 ID 留空时填这里）</span><input v-model="ef.url" /></label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">加入</button><button type="button" @click="showEvidence = false">取消</button></div>
      </form>
    </div>

    <!-- 提交提案 -->
    <div v-if="showProposal" class="modal-bg" @click.self="showProposal = false">
      <form class="modal col" @submit.prevent="submitProposal"><h3 style="margin:0">提交提案待审</h3>
        <label class="f"><span>类型</span><select v-model="pf.kind"><option value="thesis">命题结论</option><option value="evidence">证据</option><option value="screening">正式初筛结论</option></select></label>
        <template v-if="pf.kind === 'thesis'">
          <label class="f"><span>命题</span><select v-model="pf.thesisId" required><option value="" disabled>选择命题</option>
            <option v-for="t in theses" :key="t.id" :value="t.id">{{ t.statement }}</option></select></label>
          <label class="f"><span>结论</span><textarea v-model="pf.currentJudgment" rows="2" required></textarea></label>
        </template>
        <template v-else-if="pf.kind === 'evidence'">
          <label class="f"><span>方向</span><select v-model="pf.direction"><option value="support">支持</option><option value="refute">反驳</option></select></label>
          <label class="f"><span>资料 ID</span><input v-model="pf.materialId" /></label>
          <label class="f"><span>定位符</span><input v-model="pf.locator" placeholder="pdf.p12" /></label>
          <label class="f"><span>引用原文</span><textarea v-model="pf.quote" rows="2" required></textarea></label>
        </template>
        <template v-else>
          <label class="f"><span>结论</span><input v-model="pf.conclusion" placeholder="推进 / 观察 / 拒绝" /></label>
          <label class="f"><span>建议</span><input v-model="pf.recommendation" /></label>
          <label class="f"><span>理由</span><textarea v-model="pf.rationale" rows="3"></textarea></label>
        </template>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">提交待审</button><button type="button" @click="showProposal = false">取消</button></div>
      </form>
    </div>
  </div>
</template>

<style scoped>
.review-changed { border-color:var(--warn) }
.review-evidence { padding:8px 10px;border-radius:8px;background:var(--panel2) }
.review-evidence>div { margin-top:4px;line-height:1.65 }
</style>
