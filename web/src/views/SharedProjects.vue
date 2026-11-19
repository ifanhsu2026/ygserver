<script setup>
import { ref, reactive, onMounted } from 'vue'
import { get, post, patch, del } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const list = ref([]); const myTeams = ref([]); const err = ref('')
const showNew = ref(false); const f = reactive({ teamId: '', name: '', company: '', track: '', goal: '' })
const cur = ref(null); const members = ref([]); const candidates = ref([])
const kpi = ref(null)
const adding = ref(false); const pick = reactive({ userId: '', role: 'member' })

const ROLE = { lead: '团队长', member: '研究成员' }

async function load() {
  err.value = ''
  try {
    list.value = await get('/shared-projects')
    myTeams.value = await get('/my-teams')
  } catch (e) { err.value = e.message }
}
async function create() {
  err.value = ''
  try {
    const r = await post('/shared-projects', { teamId: f.teamId, name: f.name, company: f.company, track: f.track, goal: f.goal })
    showNew.value = false; Object.assign(f, { teamId: '', name: '', company: '', track: '', goal: '' })
    await load(); open(r.projectId)
  } catch (e) { err.value = e.message }
}
async function open(id) {
  cur.value = null; members.value = []; candidates.value = []; kpi.value = null
  try {
    cur.value = (await get(`/shared-projects/${id}`))
    members.value = await get(`/shared-projects/${id}/members`)
    // 候选账号：只有团队长需要，普通成员不必取
    if (cur.value?.isLead && cur.value?.teamId) candidates.value = await get(`/teams/${cur.value.teamId}/eligible-members`)
    // KPI 只是概览，取不到不阻塞成员管理
    try { kpi.value = await get(`/shared-projects/${id}/kpi`) } catch { kpi.value = null }
  } catch (e) { auth.notify(e.message) }
}
async function addMember() {
  try {
    await patch(`/shared-projects/${cur.value.projectId}/members`, { add: [pick.userId] })
    pick.userId = ''; adding.value = false
    members.value = await get(`/shared-projects/${cur.value.projectId}/members`)
  } catch (e) { auth.notify(e.message) }
}
async function removeMember(m) {
  if (!confirm(`把「${m.displayName || m.login}」移出项目？其运行中的任务会立即被取消。`)) return
  try {
    await patch(`/shared-projects/${cur.value.projectId}/members`, { remove: [m.userId] })
    members.value = await get(`/shared-projects/${cur.value.projectId}/members`)
  } catch (e) { auth.notify(e.message) }
}
async function transfer(m) {
  if (!confirm(`把负责人转交给「${m.displayName || m.login}」？`)) return
  try { await post(`/shared-projects/${cur.value.projectId}/transfer`, { newOwnerUserId: m.userId }); await load(); open(cur.value.projectId) } catch (e) { auth.notify(e.message) }
}
async function setArchived(v) {
  try { await post(`/shared-projects/${cur.value.projectId}/archive`, { archived: v }); await load(); open(cur.value.projectId) } catch (e) { auth.notify(e.message) }
}
async function removeProject(p) {
  if (!confirm(`删除共享项目「${p.name}」？\n项目资料与成员关系将被彻底清除，不可恢复。`)) return
  try { await del(`/shared-projects/${p.projectId}`); auth.notify('项目已删除'); if (cur.value?.projectId === p.projectId) cur.value = null; await load() } catch (e) { auth.notify(e.message) }
}
onMounted(load)
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row">
      <h2 style="margin:0">共享项目</h2>
      <span class="muted small">团队项目共享同一套资料、任务与阶段门槛；对话与草稿仍是个人可见。</span>
      <button class="primary right" :disabled="!myTeams.filter(t => t.isTeamLead).length" @click="showNew = true">+ 新建共享项目</button>
    </div>
    <div v-if="err" class="err">{{ err }}</div>
    <div v-if="!myTeams.filter(t => t.isTeamLead).length" class="muted small">
      你目前不是任何团队的团队长，无法新建共享项目（可请管理员在「团队名册」里把你设为团队长）。
    </div>

    <div class="card" style="overflow:auto"><table><thead><tr><th>项目</th><th>公司</th><th>团队</th><th>我的角色</th><th>成员</th><th>状态</th><th></th></tr></thead><tbody>
      <tr v-for="p in list" :key="p.projectId">
        <td>{{ p.name }}</td>
        <td>{{ p.company || '—' }}</td>
        <td>{{ p.teamName || '—' }}</td>
        <td><span class="tag" :class="p.isLead ? 'ok' : ''">{{ ROLE[p.myRole] || p.myRole }}</span></td>
        <td>{{ p.memberCount }}</td>
        <td><span class="tag" :class="p.archived ? 'bad' : 'ok'">{{ p.archived ? '已归档' : '进行中' }}</span></td>
        <td style="white-space:nowrap"><button class="link" @click="open(p.projectId)">成员</button><router-link class="link" :to="`/shared-projects/${p.projectId}/research`">研究与证据</router-link><router-link class="link" :to="`/shared-projects/${p.projectId}/ic`">投委会</router-link><router-link class="link" :to="`/shared-projects/${p.projectId}/review`">复盘</router-link><router-link class="link" :to="`/shared-projects/${p.projectId}/import`">导入台账</router-link><button v-if="p.isLead" class="link danger" @click="removeProject(p)">删除</button></td>
      </tr>
      <tr v-if="!list.length"><td colspan="7" class="muted small">还没有参与的共享项目</td></tr>
    </tbody></table></div>

    <div v-if="cur" class="card">
      <div class="row">
        <b>{{ cur.name }}</b>
        <span class="muted small">{{ cur.teamName }}｜我的角色：{{ ROLE[cur.myRole] || cur.myRole }}</span>
        <span style="flex:1"></span>
        <button class="link" @click="cur = null">收起</button>
      </div>
      <table style="margin-top:8px">
        <thead><tr><th>成员</th><th>角色</th><th>状态</th><th></th></tr></thead>
        <tbody>
          <tr v-for="m in members" :key="m.id">
            <td>{{ m.displayName || m.login }}<span class="muted small"> {{ m.login }}</span></td>
            <td>{{ ROLE[m.role] || m.role }}</td>
            <td><span class="tag" :class="m.status === 'active' ? 'ok' : 'bad'">{{ m.status === 'active' ? '在项目' : '已移出' }}</span></td>
            <td style="white-space:nowrap">
              <button v-if="cur.isLead && m.status === 'active' && m.role !== 'lead'" class="link danger" @click="removeMember(m)">移出</button>
              <button v-if="cur.isLead && m.status === 'active' && m.role !== 'lead'" class="link" @click="transfer(m)">转为负责人</button>
            </td>
          </tr>
        </tbody>
      </table>
      <div v-if="kpi" class="row" style="margin-top:8px;flex-wrap:wrap;gap:8px">
        <span class="tag">{{ kpi.stageLabel || '未进入阶段' }}</span>
        <span class="tag">证据 {{ kpi.evidenceCount ?? 0 }}</span>
        <span class="tag">命题 {{ kpi.thesisCount ?? 0 }}（未收口 {{ kpi.thesisOpen ?? 0 }}）</span>
        <span class="tag" :class="(kpi.taskOverdue ?? 0) > 0 ? 'bad' : ''">待办 {{ kpi.taskOpen ?? 0 }}（逾期 {{ kpi.taskOverdue ?? 0 }}）</span>
        <span class="tag" :class="(kpi.openBlockingRisks ?? 0) > 0 ? 'bad' : ''">阻断红旗 {{ kpi.openBlockingRisks ?? 0 }}</span>
        <span class="tag">投委会 {{ kpi.icDecisionCount ?? 0 }}（已冻结 {{ kpi.icFrozen ?? 0 }}）</span>
        <router-link class="link" :to="`/shared-projects/${cur.projectId}/review`">看复盘 →</router-link>
      </div>
      <div class="row" style="margin-top:8px">
        <button v-if="cur.isLead" class="primary" @click="adding = true">+ 加入成员</button>
        <button v-if="cur.isLead" class="link" @click="setArchived(!cur.archived)">{{ cur.archived ? '解除归档' : '归档项目' }}</button>
        <button v-if="cur.isLead" class="link danger" @click="removeProject(cur)">删除项目</button>
        <span v-if="!cur.isLead" class="muted small">只有团队长可以调整成员、交接负责人、归档与删除。</span>
      </div>
    </div>

    <div v-if="showNew" class="modal-bg" @click.self="showNew = false">
      <form class="modal col" @submit.prevent="create"><h3 style="margin:0">新建共享项目</h3>
        <label class="f"><span>所属团队</span><select v-model="f.teamId" required><option value="" disabled>选择你担任团队长的团队</option>
          <option v-for="t in myTeams.filter(t => t.isTeamLead)" :key="t.teamId" :value="t.teamId">{{ t.teamName }}</option></select></label>
        <label class="f"><span>项目名称</span><input v-model="f.name" required /></label>
        <label class="f"><span>公司</span><input v-model="f.company" /></label>
        <label class="f"><span>赛道</span><input v-model="f.track" /></label>
        <label class="f"><span>研究目标</span><input v-model="f.goal" /></label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">创建</button><button type="button" @click="showNew = false">取消</button></div>
      </form>
    </div>

    <div v-if="adding" class="modal-bg" @click.self="adding = false">
      <form class="modal col" @submit.prevent="addMember"><h3 style="margin:0">加入项目成员</h3>
        <label class="f"><span>账号</span><select v-model="pick.userId" required><option value="" disabled>选择团队名册里的账号</option>
          <option v-for="c in candidates" :key="c.userId" :value="c.userId">{{ c.displayName || c.login }}（{{ c.login }}）</option></select></label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">加入</button><button type="button" @click="adding = false">取消</button></div>
      </form>
    </div>
  </div>
</template>
