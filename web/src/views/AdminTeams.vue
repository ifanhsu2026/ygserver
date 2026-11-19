<script setup>
import { ref, reactive, onMounted } from 'vue'
import { get, post, patch, del } from '../api'
import { useAuth } from '../store'

const auth = useAuth()
const teams = ref([]); const open = ref(''); const roster = ref([]); const err = ref('')
const showNew = ref(false); const f = reactive({ name: '' })
const adding = ref(false); const users = ref([]); const picked = ref({}); const pickRole = ref('member')
const ROLE = { owner: '团队负责人', lead: '团队长', member: '成员' }

async function load() {
  err.value = ''
  try { teams.value = await get('/admin/teams') } catch (e) { err.value = e.message }
}
async function toggle(t) {
  open.value = open.value === t.id ? '' : t.id
  roster.value = open.value ? await get(`/admin/teams/${t.id}/roster`) : []
}
async function createTeam() {
  err.value = ''
  try { await post('/admin/teams', { name: f.name }); showNew.value = false; f.name = ''; load() } catch (e) { err.value = e.message }
}
async function rename(t) {
  const name = prompt('团队名称', t.name); if (!name) return
  try { await patch(`/admin/teams/${t.id}`, { name }); load() } catch (e) { auth.notify(e.message) }
}
async function archive(t) {
  if (!confirm(`归档团队「${t.name}」？归档后该团队不能再建新项目，已有项目不受影响。`)) return
  try { await patch(`/admin/teams/${t.id}`, { archived: t.status !== 'archived' }); load() } catch (e) { auth.notify(e.message) }
}
async function removeTeam(t) {
  if (!confirm(`确定删除团队「${t.name}」吗？\n名册将一并清除；有进行中的共享项目时会被拒绝（先归档全部项目）。`)) return
  try { await del(`/admin/teams/${t.id}`); auth.notify('团队已删除'); if (open.value === t.id) { open.value = ''; roster.value = [] } load() } catch (e) { auth.notify(e.message) }
}
async function openAdding() {
  err.value = ''
  try {
    users.value = await get('/admin/users')
    picked.value = {}
    adding.value = true
  } catch (e) { auth.notify(e.message) }
}
function inTeam(uid) { return roster.value.some(m => m.userId === uid && m.status === 'active') }
async function addMembers() {
  err.value = ''
  const ids = Object.keys(picked.value).filter(k => picked.value[k])
  if (!ids.length) { err.value = '请至少勾选一个账号'; return }
  try {
    for (const uid of ids) await post(`/admin/teams/${open.value}/roster`, { userId: uid, role: pickRole.value })
    adding.value = false
    roster.value = await get(`/admin/teams/${open.value}/roster`)
    load()
  } catch (e) { err.value = e.message }
}
async function removeMember(m) {
  if (!confirm(`把「${m.displayName || m.login}」移出团队名册？`)) return
  try { await del(`/admin/teams/${open.value}/roster/${m.userId}`); roster.value = await get(`/admin/teams/${open.value}/roster`) } catch (e) { auth.notify(e.message) }
}
onMounted(load)
</script>

<template>
  <div style="padding:16px;max-width:1100px;margin:0 auto" class="col">
    <div class="row">
      <h2 style="margin:0">团队名册</h2>
      <span class="muted small">名册是「谁有资格被选进这个团队」；真正决定能否访问项目的是项目成员关系。同一账号可加入多个团队。</span>
      <button class="primary right" @click="showNew = true">+ 新建团队</button>
    </div>
    <div v-if="err" class="err">{{ err }}</div>

    <div v-for="t in teams" :key="t.id" class="card">
      <div class="row">
        <b>{{ t.name }}</b>
        <span class="tag" :class="t.status === 'active' ? 'ok' : 'bad'">{{ t.status === 'active' ? '正常' : '已归档' }}</span>
        <span class="muted small">名册 {{ t.memberCount }} 人</span>
        <span style="flex:1"></span>
        <button class="link" @click="toggle(t)">{{ open === t.id ? '收起' : '名册' }}</button>
        <button class="link" @click="rename(t)">改名</button>
        <button class="link" @click="archive(t)">{{ t.status === 'archived' ? '恢复' : '归档' }}</button>
        <button class="link danger" @click="removeTeam(t)">删除</button>
      </div>

      <div v-if="open === t.id" style="margin-top:10px">
        <table>
          <thead><tr><th>账号</th><th>资格</th><th>状态</th><th>变更人</th><th></th></tr></thead>
          <tbody>
            <tr v-for="m in roster" :key="m.id">
              <td>{{ m.displayName || m.login }}<span class="muted small"> {{ m.login }}</span></td>
              <td>{{ ROLE[m.role] || m.role }}</td>
              <td><span class="tag" :class="m.status === 'active' ? 'ok' : 'bad'">{{ m.status === 'active' ? '在册' : '已移出' }}</span></td>
              <td class="muted small">{{ m.changedBy || '—' }}</td>
              <td><button v-if="m.status === 'active'" class="link danger" @click="removeMember(m)">移出</button></td>
            </tr>
            <tr v-if="!roster.length"><td colspan="5" class="muted small">名册还是空的</td></tr>
          </tbody>
        </table>
        <div class="row" style="margin-top:8px">
          <button class="primary" @click="openAdding">+ 加入名册</button>
          <span class="muted small">可勾选多个账号一次加入；同一账号也可加入其他团队。</span>
        </div>
      </div>
    </div>
    <div v-if="!teams.length" class="card muted">还没有团队</div>

    <div v-if="showNew" class="modal-bg" @click.self="showNew = false">
      <form class="modal col" @submit.prevent="createTeam"><h3 style="margin:0">新建团队</h3>
        <label class="f"><span>团队名称</span><input v-model="f.name" required /></label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">创建</button><button type="button" @click="showNew = false">取消</button></div>
      </form>
    </div>

    <div v-if="adding" class="modal-bg" @click.self="adding = false">
      <form class="modal col" @submit.prevent="addMembers"><h3 style="margin:0">加入名册</h3>
        <div class="muted small">勾选要加入的账号（可多选）；已在本团队的账号重新加入会更新其资格。</div>
        <div class="col" style="max-height:260px;overflow:auto;border:1px solid var(--line,#ddd);border-radius:6px;padding:6px">
          <label v-for="u in users" :key="u.id" class="row" style="gap:8px;padding:3px 4px;cursor:pointer">
            <input type="checkbox" v-model="picked[u.id]" />
            <span>{{ u.displayName || u.login }}</span>
            <span class="muted small">{{ u.login }} · uid {{ u.uid }}</span>
            <span v-if="u.status !== 'active'" class="tag bad">已停用</span>
            <span v-else-if="inTeam(u.id)" class="tag ok">已在册</span>
          </label>
          <div v-if="!users.length" class="muted small" style="padding:6px">没有可选账号</div>
        </div>
        <label class="f"><span>资格（对本次勾选的全部账号生效）</span>
          <select v-model="pickRole"><option value="member">成员</option><option value="lead">团队长</option><option value="owner">团队负责人</option></select>
        </label>
        <div v-if="err" class="err">{{ err }}</div>
        <div class="row"><button class="primary">加入</button><button type="button" @click="adding = false">取消</button></div>
      </form>
    </div>
  </div>
</template>
