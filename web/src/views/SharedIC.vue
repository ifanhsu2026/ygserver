<script setup>
import { ref, reactive, computed, onMounted } from 'vue'
import { useRoute } from 'vue-router'
import { get, post, patch } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const route = useRoute()
// 项目 ID 从路由参数取：不能用 pathname.split('/').pop()，那是最后一段（路由尾段不是项目 ID）
const pid = computed(() => String(route.params.id || ''))
const proj = ref(null)
const list = ref([]); const cur = ref(null); const err = ref('')
const showNew = ref(false); const nf = reactive({ title: '', meetingDate: '' })
const editing = ref(null); const cf = reactive({ title: '', body: '', fromAgent: false })
const voteForm = reactive({ vote: 'approve', condition: '', reason: '' })
const opinionForm = reactive({ attitude: 'neutral', opinion: '', questions: '' })
const showParticipants = ref(false); const pf = reactive({ userIds: [] })

const VOTE = { approve: '同意', reject: '反对', abstain: '弃权', conditional: '条件批准' }
const ATT = { supportive: '支持', opposed: '反对', neutral: '中立', conditional: '条件支持' }
const frozen = computed(() => cur.value?.status === 'frozen')
const myVote = computed(() => (cur.value?.votes || []).find(v => v.userId === auth.me?.id))
const participants = computed(() => (cur.value?.participants || []).map(id => ({ id, name: id === auth.me?.id ? (auth.me?.displayName || '我') : id.slice(0, 8) })))

async function load() {
  err.value = ''
  try {
    proj.value = await get(`/shared-projects/${pid.value}`)
    list.value = await get(`/shared-projects/${pid.value}/ic-decisions`)
  } catch (e) { err.value = e.message }
}
async function open(d) {
  cur.value = null
  try { cur.value = await get(`/shared-projects/${pid.value}/ic-decisions/${d.id}`); editing.value = null } catch (e) { auth.notify(e.message) }
}
async function create() {
  err.value = ''
  try {
    const d = await post(`/shared-projects/${pid.value}/ic-decisions`, { title: nf.title, meetingDate: nf.meetingDate || null })
    showNew.value = false; nf.title = ''; nf.meetingDate = ''; await load(); open(d)
  } catch (e) { err.value = e.message }
}
async function saveSection() {
  try {
    cur.value = await patch(`/shared-projects/${pid.value}/ic-decisions/${cur.value.id}/sections`,
      { op: 'upsert', sectionId: editing.value?.id ?? null, title: cf.title, body: cf.body, fromAgent: cf.fromAgent })
    editing.value = null
  } catch (e) { auth.notify(e.message) }
}
async function removeSection(s) {
  if (!confirm('删除这一段？')) return
  try { cur.value = await patch(`/shared-projects/${pid.value}/ic-decisions/${cur.value.id}/sections`, { op: 'remove', sectionId: s.id }) } catch (e) { auth.notify(e.message) }
}
async function addSection() { editing.value = { id: null }; cf.title = ''; cf.body = ''; cf.fromAgent = false }
async function editSection(s) { editing.value = { id: s.id }; cf.title = s.title; cf.body = s.body; cf.fromAgent = s.fromAgent }
async function saveParticipants() {
  try {
    cur.value = await patch(`/shared-projects/${pid.value}/ic-decisions/${cur.value.id}/participants`, { userIds: pf.userIds })
    showParticipants.value = false
  } catch (e) { auth.notify(e.message) }
}
async function vote() {
  try {
    cur.value = await post(`/shared-projects/${pid.value}/ic-decisions/${cur.value.id}/vote`, voteForm)
    auth.notify('已投票')
  } catch (e) { auth.notify(e.message) }
}
async function opinion() {
  try {
    cur.value = await post(`/shared-projects/${pid.value}/ic-decisions/${cur.value.id}/opinions`, opinionForm)
    auth.notify('已提交意见')
  } catch (e) { auth.notify(e.message) }
}
async function freeze() {
  const outcome = prompt('结论（通过 / 条件通过 / 否决 / 暂缓）', '条件通过')
  if (!outcome) return
  const minutes = prompt('会议纪要（可留空）', '') ?? ''
  try {
    cur.value = await post(`/shared-projects/${pid.value}/ic-decisions/${cur.value.id}/freeze`, { outcome, minutes })
    auth.notify('已冻结，内容不可再改')
  } catch (e) { auth.notify(e.message) }
}
onMounted(() => { load() })
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row">
      <h2 style="margin:0">投委会</h2>
      <span class="muted small">{{ proj?.name || '' }}｜Memo 结构化、投票与意见留痕、冻结后不可更改</span>
      <span style="flex:1"></span>
      <router-link class="link" :to="`/shared-projects/${pid}/review`">项目复盘</router-link>
      <router-link class="link" to="/shared-projects">← 返回共享项目</router-link>
    </div>
    <div v-if="err" class="err">{{ err }}</div>

    <div class="row">
      <h3 style="margin:0">决议</h3>
      <span style="flex:1"></span>
      <button class="primary" @click="showNew = true">+ 新建决议</button>
    </div>
    <div class="card" style="overflow:auto"><table><thead><tr><th>标题</th><th>会议日期</th><th>状态</th><th>投票</th><th>意见</th><th></th></tr></thead><tbody>
      <tr v-for="d in list" :key="d.id">
        <td>{{ d.title }}</td>
        <td class="small">{{ d.meetingDate ? new Date(d.meetingDate).toLocaleDateString('zh-CN') : '—' }}</td>
        <td><span class="tag" :class="d.status === 'frozen' ? 'ok' : 'warn'">{{ d.status === 'frozen' ? '已冻结' : '草稿' }}</span></td>
        <td class="small">{{ d.votes?.length || 0 }} 票</td>
        <td class="small">{{ d.opinions?.length || 0 }} 条</td>
        <td><button class="link" @click="open(d)">打开</button></td>
      </tr>
      <tr v-if="!list.length"><td colspan="6" class="muted small">还没有投委会决议</td></tr>
    </tbody></table></div>

    <div v-if="cur" class="card col">
      <div class="row">
        <b>{{ cur.title }}</b>
        <span class="tag" :class="frozen ? 'ok' : 'warn'">{{ frozen ? cur.freezeBadge : '草稿' }}</span>
        <span v-if="cur.outcome" class="muted small">结论：{{ cur.outcome }}</span>
        <span style="flex:1"></span>
        <button v-if="!frozen" class="link" @click="addSection">+ 加 Memo 段</button>
        <button v-if="!frozen" class="link" @click="showParticipants = true">参与人</button>
        <button v-if="!frozen && proj?.isLead" class="link" @click="freeze">冻结</button>
        <a v-if="frozen" class="link" :href="`/api/v1/shared-projects/${pid}/ic-decisions/${cur.id}/export`" target="_blank">导出</a>
        <button class="link" @click="cur = null">收起</button>
      </div>

      <div style="margin-top:8px">
        <div v-for="s in cur.sections" :key="s.id" style="border-left:2px solid var(--line);padding:4px 10px;margin-bottom:8px">
          <div class="row"><b>{{ s.title }}</b><span v-if="s.fromAgent" class="tag warn">Agent 草稿</span><span style="flex:1"></span>
            <template v-if="!frozen && proj?.isLead"><button class="link" @click="editSection(s)">编辑</button><button class="link danger" @click="removeSection(s)">删除</button></template>
          </div>
          <div class="small" style="white-space:pre-wrap">{{ s.body }}</div>
        </div>
        <div v-if="!cur.sections?.length" class="muted small">Memo 还是空的</div>
      </div>

      <div v-if="editing" class="card col" style="margin-top:8px">
        <label class="f"><span>分段标题</span><input v-model="cf.title" /></label>
        <label class="f"><span>正文</span><textarea v-model="cf.body" rows="4"></textarea></label>
        <div class="row"><button class="primary" @click="saveSection">保存</button><button @click="editing = null">取消</button></div>
      </div>

      <div v-if="!frozen" class="row" style="margin-top:12px">
        <div class="card col" style="flex:1">
          <strong>我的投票</strong>
          <div class="row"><select v-model="voteForm.vote"><option v-for="(l, v) in VOTE" :key="v" :value="v">{{ l }}</option></select></div>
          <input v-model="voteForm.condition" placeholder="条件批准时的条件（可选）" />
          <input v-model="voteForm.reason" placeholder="异议 / 理由（可选）" />
          <button class="primary" @click="vote">{{ myVote ? '改票' : '投票' }}</button>
        </div>
        <div class="card col" style="flex:1">
          <strong>我的意见</strong>
          <div class="row"><select v-model="opinionForm.attitude"><option v-for="(l, a) in ATT" :key="a" :value="a">{{ l }}</option></select></div>
          <textarea v-model="opinionForm.opinion" rows="2" placeholder="主要意见"></textarea>
          <input v-model="opinionForm.questions" placeholder="关注问题（可选）" />
          <button class="primary" @click="opinion">提交意见</button>
        </div>
      </div>

      <div v-if="cur.votes?.length" style="margin-top:10px">
        <strong>投票</strong>
        <div v-for="v in cur.votes" :key="v.id" class="small">- {{ v.userName }}：{{ VOTE[v.vote] }}<span v-if="v.condition">（条件：{{ v.condition }}）</span><span v-if="v.reason">（理由：{{ v.reason }}）</span></div>
      </div>
      <div v-if="cur.opinions?.length" style="margin-top:10px">
        <strong>成员意见</strong>
        <div v-for="o in cur.opinions" :key="o.id" class="small">- {{ o.memberName }}（{{ ATT[o.attitude] }}）：{{ o.opinion }}<span v-if="o.questions">｜关注：{{ o.questions }}</span></div>
      </div>
    </div>

    <div v-if="showNew" class="modal-bg" @click.self="showNew = false">
      <form class="modal col" @submit.prevent="create"><h3 style="margin:0">新建投委会决议</h3>
        <label class="f"><span>标题</span><input v-model="nf.title" required /></label>
        <label class="f"><span>会议日期</span><input v-model="nf.meetingDate" type="date" /></label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">创建</button><button type="button" @click="showNew = false">取消</button></div>
      </form>
    </div>

    <div v-if="showParticipants" class="modal-bg" @click.self="showParticipants = false">
      <form class="modal col" @submit.prevent="saveParticipants"><h3 style="margin:0">参与人</h3>
        <div class="muted small">参与人才能投票。填账号 ID（多行）。</div>
        <textarea :value="pf.userIds.join('\n')" @input="pf.userIds = $event.target.value.split('\n').map(x => x.trim()).filter(Boolean)" rows="4"></textarea>
        <div class="row"><button class="primary">保存</button><button type="button" @click="showParticipants = false">取消</button></div>
      </form>
    </div>
  </div>
</template>
